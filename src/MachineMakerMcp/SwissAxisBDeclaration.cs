using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace MachineMakerMcp;

// HeadFrame relies on the inherited SwissTemplate joint, including its rotation sign.
internal static class SwissAxisBDeclaration
{
    // Missing DesignTimeValue denotes zero only if there is no competing declaration by ID or namespace.
    internal static bool UnambiguousAngles(XmlElement joint) =>
        UnambiguousAngles(joint.ChildNodes.OfType<XmlElement>().Select(p =>
            (p.LocalName, p.NamespaceURI, p.GetAttributeNode("ID")?.Value)));

    internal static bool UnambiguousAngles(XElement joint) =>
        UnambiguousAngles(joint.Elements().Select(p =>
            (p.Name.LocalName, p.Name.NamespaceName, (string?)p.Attribute("ID"))));

    private static bool UnambiguousAngles(IEnumerable<(string Name, string Namespace, string? Id)> fields)
    {
        static bool Angle(string? name) => name is "InitialValue" or "DesignTimeValue";
        foreach (var (name, ns, id) in fields)
            if ((Angle(name) || Angle(id)) && (ns.Length != 0 || id != null && id != name))
                return false;
        // The readers check uniqueness and numeric values of the direct elements.
        return true;
    }

    internal static bool Matches(XmlElement x1, XmlElement b) =>
        Matches(x1.GetAttributeNode("ID")?.Value, b.GetAttributeNode("ID")?.Value,
            b.ChildNodes.OfType<XmlElement>().Select(p =>
                (p.LocalName, p.GetAttributeNode("ID")?.Value, p.GetAttributeNode("DefaultValue")?.Value)));

    internal static bool Matches(XElement x1, XElement b) =>
        Matches((string?)x1.Attribute("ID"), (string?)b.Attribute("ID"),
            b.Elements().Select(p =>
                (p.Name.LocalName, (string?)p.Attribute("ID"), (string?)p.Attribute("DefaultValue"))));

    private static bool Matches(string? x1Id, string? bId,
        IEnumerable<(string Name, string? Id, string? Value)> properties)
    {
        if (x1Id is not (null or "AxisX1") || bId is not (null or "AxisB"))
            return false;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool Accept(string? key, string? value) => key switch
        {
            "Matrix" or "Direction" or "Point" or "DesignTimeAxisValue" => false,
            "AxisType" => seen.Add(key) && value == "Rotary",
            "ParameterName" => seen.Add(key) && value == "AxisBPos",
            "Scale" => seen.Add(key) && double.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var factor) && factor == 1,
            _ => true
        };

        // One element can name a property twice. Two elements cannot declare it twice.
        foreach (var (name, id, value) in properties)
            if (!Accept(name, value) || (id != name && !Accept(id, value)))
                return false;
        return true;
    }
}
