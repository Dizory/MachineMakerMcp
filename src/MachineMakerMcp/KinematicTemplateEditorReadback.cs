using System.Collections;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static partial class KinematicTemplateEditor
{
    internal static int CheckRestored(XElement template, dynamic mechanism, bool swiss)
    {
        const string unsupported = "KINEMATIC_EDITOR_MECHANISM_UNSUPPORTED";
        XElement schema = template.Element("Schema")!;
        XElement state = template.Element("MachineStateParameters")!;
        object? baseNode = mechanism.BaseNode;
        if (baseNode == null) throw new InvalidDataException(unsupported);

        var candidates = new List<(object Node, object? Parent, string Name, string? Address)>();
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (dynamic node in mechanism.Nodes)
        {
            count++;
            string? address = node.AxisParameters?.Address;
            if (address != null) addresses.Add(address);
            if (swiss || ReferenceEquals(node, baseNode)) continue;
            candidates.Add(((object)node, (object?)node.GetParent(), (string?)node.Name ?? "", address));
        }
        if (count < 1) throw new InvalidDataException(unsupported);
        if (swiss)
        {
            foreach (var axis in state.Elements())
            {
                string? address = Value(axis, "Address");
                if (address is { Length: > 0 } && !addresses.Contains(address))
                    throw new InvalidDataException(unsupported);
            }
            return count;
        }

        // MachineCore folds a holder's positioning frame into the connection place.
        // A frame containing other mechanism nodes must still be restored as a node.
        static bool IsNode(XElement e) => Type(e) is "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" ||
            Type(e) == "TMachineNode" && (string?)e.Attribute("IsFloor") != "True" &&
            (!e.Elements().Any(c => Type(c) == "TWorkpieceHolderNode") ||
                e.Elements().Any(c => Type(c) is "TMachineNode" or "TMachineAxis"));
        // MachineCore uses the caption for Name. Match by actual parent and
        // coordinate as well, so repeated captions cannot alias two branches.
        var matches = new Dictionary<XElement, object> { [schema] = baseNode };
        object Resolve(XElement e) => matches.TryGetValue(e, out var node)
            ? node : throw new InvalidDataException(unsupported);
        XElement Owner(XElement e) => e.Ancestors().First(a => a == schema || IsNode(a));
        foreach (var expected in schema.Descendants().Where(IsNode))
        {
            object parent = Resolve(Owner(expected));
            string caption = (string?)expected.Attribute("Caption") ?? "";
            string? parameter = Value(expected, "ParameterName");
            var field = parameter is { Length: > 0 } ? state.Elements().SingleOrDefault(e => Id(e) == parameter) : null;
            string? address = field == null ? null : Value(field, "Address");
            var found = candidates.Where(c => ReferenceEquals(c.Parent, parent) && c.Name == caption &&
                (string.IsNullOrEmpty(address) || c.Address == address)).Take(2).ToArray();
            if (found.Length != 1) throw new InvalidDataException(unsupported);
            matches.Add(expected, found[0].Node);
            candidates.RemoveAll(c => ReferenceEquals(c.Node, found[0].Node));
        }

        void CheckPlaces(IEnumerable places, Func<XElement, bool> matches)
        {
            var owners = schema.Descendants().Where(matches).Select(e => Resolve(Owner(e))).ToList();
            if (owners.Count == 0) return;
            foreach (dynamic place in places)
            {
                object owner = place.Owner;
                int index = owners.FindIndex(x => ReferenceEquals(x, owner));
                if (index < 0) throw new InvalidDataException(unsupported);
                owners.RemoveAt(index);
            }
            if (owners.Count != 0) throw new InvalidDataException(unsupported);
        }
        CheckPlaces((IEnumerable)mechanism.ToolConnectors,
            e => Type(e) is "TToolHolderNode" or "TLatheCutterHolder" or "TMillToolHolder" or "TCutter6DToolHolder");
        CheckPlaces((IEnumerable)mechanism.WorkpieceConnectors, e => Type(e) == "TWorkpieceHolderNode");
        return count;
    }

    private static string? Value(XElement element, string key) =>
        (string?)element.Elements().SingleOrDefault(e => Id(e) == key)?.Attribute("DefaultValue");
}
