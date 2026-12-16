using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicLeads
{
    private static McpException Error(string key) => new("KINEMATIC_LEADS: " + key);

    internal static void Apply(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        var fields = KinematicTree.Fields(input, "leads", "approach", "retract", "heavyAxes", "generateDefaults", "robotAxes", "externalAxes");
        if (fields.Values.All(v => v.ValueKind == JsonValueKind.Undefined)) throw Error("empty settings");
        bool edited = fields["approach"].ValueKind != JsonValueKind.Undefined ||
            fields["retract"].ValueKind != JsonValueKind.Undefined;
        if (fields["generateDefaults"].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw Error("generateDefaults");
        if (fields["generateDefaults"].ValueKind == JsonValueKind.True)
        {
            if (edited) throw Error("default generation conflicts with manual rules");
            if (!IsManual(machine) && Defaults(machine, fields) is { } rules)
            {
                fields["approach"] = List(rules.Name, rules.Approach);
                fields["retract"] = List("Return by default", rules.Return);
            }
        }
        var leads = Find(machine, "Leads");
        Replace("approach", "ApproachCommands");
        Replace("retract", "ReturnCommands");
        if (fields["heavyAxes"] is { ValueKind: not JsonValueKind.Undefined } axes)
        {
            if ((string?)machine.Element("Group")?.Attribute("DefaultValue") != "Robot" &&
                (string?)machine.Attribute("Type") is not "AbstractArticulatedRobot" &&
                !KinematicStandard.IsRobotLayout((string?)machine.Attribute("Type") ?? ""))
                throw Error("heavyAxes requires a robot");
            string value = axes.ValueKind == JsonValueKind.String ? axes.GetString()!.Trim() : throw Error("heavyAxes");
            if (value.Length > 256 || value.Length > 0 &&
                !Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_]*(?:[ ]*;[ ]*[A-Za-z][A-Za-z0-9_]*)*\z"))
                throw Error("heavyAxes");
            var planner = Find(leads, "MotionPlannerOptions");
            var heavy = Find(planner, "HeavyAxes");
            if (value.Length == 0)
            {
                heavy.Remove();
                if (!planner.HasElements && !planner.HasAttributes) planner.Remove();
            }
            else heavy.SetAttributeValue("DefaultValue", value);
        }
        if (!leads.HasElements && !leads.HasAttributes) leads.Remove();
        if (edited && machine.Parent is { Name.LocalName: "SCCollection" } collection)
        {
            var settings = FindSetting(collection, "MachineMakerSettings");
            var flag = FindSetting(settings, "LeadsEditedManually");
            flag.SetAttributeValue("DefaultValue", "True");
        }

        // Replace one list at a time. Preserve existing rule identities when editing by name.
        void Replace(string key, string section)
        {
            var list = fields[key];
            if (list.ValueKind == JsonValueKind.Undefined) return;
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 256) throw Error(key);
            var container = Find(leads, section);
            var array = Find(container, "SCArray");
            if (array.Elements().Any(n => n.Name != "Rule")) throw Error(section);
            var old = array.Elements("Rule").ToLookup(e => (string?)e.Element("Name") ?? "", StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ids = new HashSet<Guid>();
            var replacement = new List<XElement>();
            foreach (var item in list.EnumerateArray())
            {
                var rule = KinematicTree.Fields(item, key, "name", "command", "avoidCollisions", "id");
                string name = KinematicTree.ReadText(rule["name"], key + ".name");
                if (!names.Add(name) || name.Length > 128) throw Error(key + ".name");
                bool auto = rule["avoidCollisions"].ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False or JsonValueKind.Undefined => false,
                    _ => throw Error(key + ".avoidCollisions")
                };
                if (auto && rule["command"].ValueKind != JsonValueKind.Undefined) throw Error(key + ".command");
                string command = auto ? "Auto" : KinematicTree.ReadText(rule["command"], key + ".command");
                if (!commands.Add(command) || command.Length > 512) throw Error(key + ".command");
                if (old[name].Skip(1).Any()) throw Error(key + ".ambiguous");
                string? previous = (string?)old[name].SingleOrDefault()?.Element("RuleID");
                string? id = rule["id"].ValueKind == JsonValueKind.Undefined ? previous :
                    KinematicTree.ReadText(rule["id"], key + ".id");
                // The isolated save rebuilds the same definition. Derive a stable per-machine rule ID.
                string scope = (string?)machine.Element("GUID")?.Attribute("DefaultValue") ?? KinematicCollisions.Id(machine);
                id ??= new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}/{section}/{name}")).AsSpan(0, 16)).ToString("B");
                if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty || !ids.Add(guid)) throw Error(key + ".id");
                replacement.Add(new XElement("Rule", new XElement("RuleID", guid.ToString("B")),
                    new XElement("Command", command), new XElement("Name", name)));
            }
            array.ReplaceNodes(replacement);
        }

        static XElement Find(XElement parent, string name)
        {
            var matches = parent.Elements().Where(e => KinematicCollisions.Id(e) == name).ToArray();
            if (matches.Length > 1 || matches.Length == 1 && matches[0].Name != name) throw Error(name);
            if (matches.Length == 1) return matches[0];
            var node = new XElement(name);
            parent.Add(node);
            return node;
        }
    }

    private static JsonElement List(string name, string command) =>
        JsonSerializer.SerializeToElement(new[] { new { name, command } });

    private static XElement FindSetting(XElement parent, string id)
    {
        var existing = parent.Elements().SingleOrDefault(e => KinematicCollisions.Id(e) == id);
        if (existing != null) return existing;
        var setting = new XElement("SCType", new XAttribute("ID", id), new XAttribute("Type", "String"));
        parent.Add(setting);
        return setting;
    }

    private static bool IsManual(XElement machine) => bool.TryParse((string?)machine.Parent?.Elements()
        .SingleOrDefault(e => KinematicCollisions.Id(e) == "MachineMakerSettings")?.Elements()
        .SingleOrDefault(e => KinematicCollisions.Id(e) == "LeadsEditedManually")?.Attribute("DefaultValue"),
        out bool manual) && manual;

    private static (string Name, string Approach, string Return)? Defaults(XElement machine,
        Dictionary<string, JsonElement> fields)
    {
        var state = machine.Element("MachineStateParameters")?.Elements().ToArray() ?? [];
        static string? Address(XElement e) => (string?)e.Element("Address")?.Attribute("DefaultValue");
        switch ((string?)machine.Element("Group")?.Attribute("DefaultValue"))
        {
            case "Milling":
                var rotary = state.Where(e => (string?)e.Element("Group")?.Attribute("DefaultValue") == "RotaryAxis")
                    .Select(Address).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                string addresses = Join(rotary);
                return rotary.Length == 0 ? ("Approach by default", "XY;Z", "Z;XY") :
                    ("Approach by default", addresses + "; SLCS(X Y; Z)", "SLCS(Z; X Y); " + addresses);
            case "LatheMilling" when (string?)machine.Attribute("Type") != "SwissLathe2ChannelTemplate":
                return ("Main Spindle", "Z10; X; Z", "Z-10; X; Z");
            case "Robot":
                var robot = ReadAddresses("robotAxes");
                var external = ReadAddresses("externalAxes");
                if (robot.Intersect(external, StringComparer.OrdinalIgnoreCase).Any()) throw Error("robot axis groups overlap");
                if (robot.Length == 0 || external.Length == 0) return null;
                string robotMove = "G53 " + Join(robot);
                string externalMove = "G53 " + Join(external);
                return ("Approach by default", externalMove + "; " + robotMove, robotMove + "; " + externalMove);
            default:
                return null;
        }

        string[] ReadAddresses(string key)
        {
            var value = fields[key];
            if (value.ValueKind == JsonValueKind.Undefined) return [];
            if (value.ValueKind != JsonValueKind.Array) throw Error(key);
            var addresses = value.EnumerateArray().Select(e => KinematicTree.ReadText(e, key)).ToArray();
            if (addresses.Except(state.Select(Address).OfType<string>(), StringComparer.OrdinalIgnoreCase).Any())
                throw Error(key);
            return addresses;
        }

        static string Join(string[] addresses)
        {
            if (addresses.Length > 32 || addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length ||
                addresses.Any(address => !Regex.IsMatch(address, @"\A[A-Za-z][A-Za-z0-9_]{0,11}\z")))
                throw Error("invalid default lead addresses");
            return string.Join(" ", addresses);
        }
    }

    internal static object? Describe(XElement machine)
    {
        var leads = machine.Element("Leads");
        if (leads == null) return null;
        object[] Rules(string key) => leads.Elements(key).Elements("SCArray").Elements("Rule")
            .Select(e => (object)new { id = (string?)e.Element("RuleID"), name = (string?)e.Element("Name"),
                command = (string?)e.Element("Command") }).ToArray();
        return new { editedManually = IsManual(machine), approach = Rules("ApproachCommands"), retract = Rules("ReturnCommands"),
            heavyAxes = (string?)leads.Element("MotionPlannerOptions")?.Element("HeavyAxes")?.Attribute("DefaultValue") };
    }
}
