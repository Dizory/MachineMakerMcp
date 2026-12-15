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
        var fields = KinematicTree.Fields(input, "leads", "approach", "retract", "heavyAxes");
        if (fields.Values.All(v => v.ValueKind == JsonValueKind.Undefined)) throw Error("empty settings");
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

    internal static object? Describe(XElement machine)
    {
        var leads = machine.Element("Leads");
        if (leads == null) return null;
        object[] Rules(string key) => leads.Elements(key).Elements("SCArray").Elements("Rule")
            .Select(e => (object)new { id = (string?)e.Element("RuleID"), name = (string?)e.Element("Name"),
                command = (string?)e.Element("Command") }).ToArray();
        return new { approach = Rules("ApproachCommands"), retract = Rules("ReturnCommands"),
            heavyAxes = (string?)leads.Element("MotionPlannerOptions")?.Element("HeavyAxes")?.Attribute("DefaultValue") };
    }
}
