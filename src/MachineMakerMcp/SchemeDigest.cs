using System.Text;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

// An unkeyed content checksum. It cannot certify who created a file or that the
// editor accepts its mechanism. Only new output documents receive a checksum.
internal static class SchemeDigest
{
    internal const string Id = "SchemeContentHash";
    private const string Placeholder = "[xml_content_hash]";
    internal sealed record Report(string Status, string? Stored, string? Calculated);

    internal static byte[] SerializeNew(XDocument source)
    {
        var doc = Parse(KinematicEditor.Bytes(source));
        if (doc.DocumentElement?.Name != "SCCollection" || Entries(doc).Length != 0 ||
            doc.OuterXml.Contains(Placeholder, StringComparison.Ordinal))
            throw new McpException("KINEMATIC_CONTENT_HASH_AMBIGUOUS");
        var entry = doc.CreateElement("SCType");
        entry.SetAttribute("ID", Id);
        entry.SetAttribute("Type", "String");
        entry.SetAttribute("Enabled", "False");
        entry.SetAttribute("DefaultValue", Placeholder);
        doc.DocumentElement.AppendChild(entry);
        var hash = OsdTools.Hash(Serialize(doc));
        entry.SetAttribute("DefaultValue", hash);
        return Serialize(doc);
    }

    internal static Report Inspect(byte[] bytes)
    {
        var doc = Parse(bytes);
        var fields = Entries(doc);
        if (fields.Length == 0) return new("absent", null, null);
        if (fields is not [var field] || field.ParentNode != doc.DocumentElement ||
            field.GetAttribute("DefaultValue") is not { Length: 64 } stored || !stored.All(char.IsAsciiHexDigit))
            return new("invalid", null, null);
        field.SetAttribute("DefaultValue", Placeholder);
        var calculated = OsdTools.Hash(Serialize(doc));
        return new(stored.Equals(calculated, StringComparison.OrdinalIgnoreCase) ? "match" : "mismatch", stored, calculated);
    }

    private static XmlElement[] Entries(XmlDocument doc) =>
        doc.GetElementsByTagName("SCType").OfType<XmlElement>().Where(e => e.GetAttribute("ID") == Id).Take(2).ToArray();

    private static XmlDocument Parse(byte[] bytes)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = bytes.Length
        });
        var doc = new XmlDocument { XmlResolver = null, PreserveWhitespace = false };
        doc.Load(reader);
        return doc;
    }

    private static byte[] Serialize(XmlDocument doc)
    {
        using var buffer = new MemoryStream();
        doc.Save(buffer);
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return Encoding.UTF8.GetBytes(reader.ReadToEnd());
    }
}
