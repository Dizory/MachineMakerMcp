using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicChuckSettings
{
    internal static readonly string[] Planes = ["PlaneXZ", "PlaneXY"];
    private const string Parameters = "MechanismParameters";
    private const string Plane = "LathePlane";

    internal sealed record Setting(string Mechanism, string LathePlane);

    internal static void Apply(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is < 1 or > 64)
            throw Invalid("chucks");
        var mounts = Mounts(machine);
        var edited = new HashSet<XElement>();
        foreach (var item in input.EnumerateArray())
        {
            var fields = KinematicTree.Fields(item, "machineSettings.chucks", "mechanism", "lathePlane");
            var mechanism = KinematicTree.ReadText(fields["mechanism"], "machineSettings.chucks.mechanism");
            var plane = KinematicTree.ReadText(fields["lathePlane"], "machineSettings.chucks.lathePlane");
            if (!Planes.Contains(plane) || mounts.Where(e => string.Equals(
                mechanism.Contains('/') ? Path(e) : KinematicCollisions.Id(e), mechanism,
                StringComparison.OrdinalIgnoreCase)).ToArray() is not [var mount] ||
                mechanism != (mechanism.Contains('/') ? Path(mount) : KinematicCollisions.Id(mount)) ||
                !edited.Add(mount))
                throw Invalid(mechanism);
            var parameters = Resolve(mount, Parameters, true)!;
            var property = Resolve(parameters, Plane, true)!;
            if (property.HasElements || property.Attribute("DefaultValue") is { } current && !Planes.Contains(current.Value))
                throw Invalid(mechanism);
            property.SetAttributeValue("DefaultValue", plane);
        }
    }

    internal static Setting[] Describe(XElement machine) => Mounts(machine)
        .Select(mount => (Mount: mount, Plane: ReadPlane(mount)))
        .Where(entry => entry.Plane != null)
        .Select(entry => new Setting(Path(entry.Mount), entry.Plane!))
        .ToArray();

    internal static string? ForBranch(XElement machine, IEnumerable<string> branch)
    {
        var mounts = Mounts(machine);
        foreach (string id in branch)
            if (mounts.SingleOrDefault(e => KinematicCollisions.Id(e) == id) is { } mount)
                return ReadPlane(mount);
        return null;
    }

    internal static bool IsEquipmentMount(XElement element) =>
        element.Name == "SCType" && KinematicTemplateEditor.Type(element) == "TMachineEquipmentBaseNode" &&
        element.Ancestors().Any(e => e.Name == "Schema");

    private static XElement[] Mounts(XElement machine) =>
        machine.Elements("Schema").Descendants("SCType").Where(e => IsEquipmentMount(e) &&
            (string?)e.Parent?.Parent?.Attribute("IsChuckConnectorNode") == "True" &&
            KinematicTemplateEditor.Type(e.Parent!) == "TCaseNode" &&
            Child(e, "MechanismType") is { } type && (string?)type.Attribute("DefaultValue") == "MachineEquipment")
            .ToArray();

    private static bool IsChuckConnector(XElement? connector) =>
        bool.TryParse((string?)connector?.Attribute("IsChuckConnectorNode"), out bool active) && active;

    private static string Path(XElement element) => "Schema/" + string.Join('/',
        element.AncestorsAndSelf().TakeWhile(e => e.Name != "Schema").Reverse().Select(KinematicCollisions.Id));

    private static string? ReadPlane(XElement mount)
    {
        var parameters = Resolve(mount, Parameters, false);
        var property = parameters == null ? null : Resolve(parameters, Plane, false);
        return property is { HasElements: false } && property.Attribute("DefaultValue") is { } value &&
            Planes.Contains(value.Value) ? value.Value : null;
    }

    private static XElement? Child(XElement root, string id) =>
        root.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), id, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray() is [var value] && KinematicCollisions.Id(value) == id ? value : null;

    private static XElement? Resolve(XElement root, string id, bool write)
    {
        var matches = root.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), id,
            StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length == 0)
        {
            if (!write) return null;
            var field = new XElement("SCType", new XAttribute("ID", id), new XAttribute("Type", "String"));
            root.Add(field);
            return field;
        }
        if (matches is [var existing] && KinematicCollisions.Id(existing) == id &&
            (existing.Name == "SCType" || existing.Name == id) &&
            KinematicTemplateEditor.Type(existing) is null or "String" &&
            !existing.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) &&
            !existing.Attributes().Any(a => a.Name.LocalName == "DefaultValueExpression" ||
                write && a.Name.LocalName is "ReadOnly" or "ViewOnly" or "Obsolete" &&
                !string.Equals(a.Value, "false", StringComparison.OrdinalIgnoreCase)))
            return existing;
        if (write) throw Invalid(id);
        return null;
    }

    private static McpException Invalid(string name) => new("KINEMATIC_MACHINE_SETTINGS: chucks/" + name);
}
