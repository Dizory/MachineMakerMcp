using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Check the XML structure and checksum without claiming editor provenance.
internal static class KinematicEditor
{
    internal static byte[] Bytes(XDocument doc)
    {
        using var buffer = new MemoryStream();
        doc.Save(buffer);
        return buffer.ToArray();
    }

    internal const string TargetVersion = "19.0.0.5";

    private static XElement VersionNode() => new("SCType", new XAttribute("ID", EditorBuild.Node),
        new XAttribute("Type", "String"), new XAttribute("Enabled", "False"),
        new XAttribute(EditorBuild.NightFlag, "False"), new XAttribute("DefaultValue", TargetVersion));

    internal static byte[] SerializeForEditor(XDocument source)
    {
        var copy = new XDocument(source);
        copy.Root!.Elements("SCType").Single(e => e.Element("Schema") != null).Add(VersionNode());
        return SchemeDigest.SerializeNew(copy);
    }

    internal static int Check(JsonElement definition, Guid guid, XDocument doc, byte[] bytes, bool editorReady = false)
    {
        // XmlReader retains indentation on load. Compare element-only content
        // without formatting whitespace, preserving leaf values and attributes.
        static XElement? Content(XElement? source)
        {
            if (source == null) return null;
            var copy = new XElement(source);
            foreach (var element in copy.DescendantsAndSelf().Where(e => e.HasElements))
            {
                var text = element.Nodes().OfType<XText>().ToArray();
                if (text.All(t => t is not XCData && string.IsNullOrWhiteSpace(t.Value))) text.Remove();
            }
            return copy;
        }
        if (SchemeDigest.Inspect(bytes).Status != "match") throw new McpException("KINEMATIC_CONTENT_HASH");
        var restored = OsdTools.LoadDraftXml(bytes);
        restored.Root!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == SchemeDigest.Id).Remove();
        var machine = restored.Root?.Elements("SCType").SingleOrDefault(e => e.Element("Schema") != null);
        if (editorReady)
        {
            var version = machine?.Elements("SCType").SingleOrDefault(e => (string?)e.Attribute("ID") == EditorBuild.Node);
            if (version == null || !XNode.DeepEquals(version, VersionNode())) throw new McpException(EditorBuild.Error);
            version.Remove();
        }
        if (machine == null || !Guid.TryParse((string?)machine.Element("GUID")?.Attribute("DefaultValue"), out var value) ||
            value != guid || !XNode.DeepEquals(Content(doc.Root), Content(restored.Root)))
            throw new McpException("KINEMATIC_EDITOR_DATA_LOSS");
        if (definition.TryGetProperty("template", out _))
            KinematicTemplateEditor.Validate(restored, "MM_" + guid.ToString("N"));
        var schema = machine.Element("Schema")!;
        if (KinematicTemplateEditor.Type(machine) == "AbstractMachine")
        {
            KinematicClones.ValidateMotionLinks(schema);
            KinematicApplications.ValidateLinks(schema);
        }
        foreach (var link in schema.Descendants("ImageFile"))
        {
            var name = (string?)link.Attribute("DefaultValue");
            if (string.IsNullOrEmpty(name)) continue;
            if (name != $@"Images\{KinematicCollisions.Id(link.Parent!)}.osd" &&
                !(link.Parent == schema && name == @"Images\Base.osd"))
                throw new McpException("KINEMATIC_EDITOR_IMAGE_LINK");
        }
        return 1 + schema.Descendants().Count(OsdTools.IsBranchElement);
    }
}
