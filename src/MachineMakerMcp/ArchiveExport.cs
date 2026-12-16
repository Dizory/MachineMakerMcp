using System.Xml.Linq;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    // A definition can occur under another mechanism's connection and be referenced
    // from the list. Re-emit each reachable object at first use, cutting external joints.
    internal string Export(string sha, int index, CancellationToken token)
    {
        if (!digest.Equals(sha, StringComparison.OrdinalIgnoreCase)) throw Error("DIGEST_MISMATCH");
        var ids = Objects(xml.Root!);
        var list = Child(xml.Root, "Mechanisms")!.Elements().ToArray();
        if (index < 0 || index >= list.Length) throw Error("MECHANISM_INDEX");
        var selected = Resolve(list[index], ids);
        var owners = list.Select(v => Resolve(v, ids)).ToHashSet();
        if (Child(selected, "Nodes")?.HasElements != true) throw Error("MECHANISM_GRAPH");
        var seen = new HashSet<string>();
        bool External(XElement joint)
        {
            foreach (var end in new[] { "Parent", "Child" })
            {
                var place = Resolve(Child(joint, end), ids);
                var part = Resolve(Child(place, "Owner"), ids);
                if (Resolve(Child(part, "Owner"), ids) != selected) return true;
            }
            return false;
        }
        int count = 0;
        XElement Copy(XElement raw, XName key, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth >= 64 || ++count > 500000) throw Error("EXPORT_DEPTH");
            var value = Resolve(raw, ids);
            if (value != selected && owners.Contains(value)) throw Error("EXTERNAL_REFERENCE");
            if (key.LocalName == "Connection" && Child(value, "Parent") != null && External(value))
                return new XElement(key, new XAttribute(Instance + "nil", true));
            if (value.Attribute(References + "Id") is { } id && !seen.Add(id.Value))
                return new XElement(key, new XAttribute(References + "Ref", id.Value), new XAttribute(Instance + "nil", true));
            var item = new XElement(key, value.Attributes().Where(a => !a.IsNamespaceDeclaration));
            if (value.Attribute(Instance + "type") is { } type)
            {
                var chunks = type.Value.Split(':');
                XNamespace? ns = chunks.Length == 2 ? value.GetNamespaceOfPrefix(chunks[0]) : value.GetDefaultNamespace();
                if (ns == null || ns == XNamespace.None) throw Error("UNKNOWN_TYPE_NAMESPACE");
                item.SetAttributeValue(XNamespace.Xmlns + "t", ns);
                item.SetAttributeValue(Instance + "type", "t:" + chunks[^1]);
            }
            if (value.HasElements)
                foreach (var e in value.Elements()) item.Add(Copy(e, e.Name, depth + 1));
            else item.Add(value.Nodes());
            return item;
        }
        var result = Copy(selected, MechNs + "Mechanism", 0);
        result.SetAttributeValue(XNamespace.Xmlns + "i", Instance);
        result.SetAttributeValue(XNamespace.Xmlns + "z", References);
        var basePose = BaseFrame(result, Objects(result));
        basePose.ReplaceWith(Pose(basePose.Name, ArchiveGraph.Identity()));
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var snapshot = CopySource(index);
        RemapAssets(result, files, assets, "part-", snapshot);
        var output = new ArchiveGraph.Built(result, assets, snapshot?.SchemeOnly ?? []);
        if (snapshot != null) output.Sources[0] = snapshot;
        return WriteNew(output, true, token, version);
    }
}
