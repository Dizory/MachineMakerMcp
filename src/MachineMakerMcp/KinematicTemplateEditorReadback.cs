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

        var names = new Dictionary<string, object>(StringComparer.Ordinal);
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (dynamic node in mechanism.Nodes)
        {
            count++;
            string? address = node.AxisParameters?.Address;
            if (address != null) addresses.Add(address);
            if (swiss || ReferenceEquals(node, baseNode)) continue;
            string name = node.Name;
            if (!names.TryAdd(name, (object)node)) throw new InvalidDataException(unsupported);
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
        static bool IsNode(XElement e) => Type(e) == "TMachineAxis" ||
            Type(e) == "TMachineNode" && (string?)e.Attribute("IsFloor") != "True" &&
            (!e.Elements().Any(c => Type(c) == "TWorkpieceHolderNode") ||
                e.Elements().Any(c => Type(c) is "TMachineNode" or "TMachineAxis"));
        object Resolve(XElement e) => e == schema ? baseNode : names.TryGetValue(Id(e), out var node)
            ? node : throw new InvalidDataException(unsupported);
        XElement Owner(XElement e) => e.Ancestors().First(a => a == schema || IsNode(a));
        foreach (var expected in schema.Descendants().Where(IsNode))
        {
            dynamic loaded = Resolve(expected);
            if (!ReferenceEquals((object?)loaded.GetParent(), Resolve(Owner(expected))))
                throw new InvalidDataException(unsupported);
            if (Value(expected, "ParameterName") is { Length: > 0 } parameter)
            {
                var field = state.Elements().SingleOrDefault(e => Id(e) == parameter);
                if (field != null && Value(field, "Address") is { Length: > 0 } address &&
                    address != (string?)loaded.AxisParameters?.Address)
                    throw new InvalidDataException(unsupported);
            }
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
