using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    internal const string DeclarationSchema = "mm.template-declarations/1";
    private const int DeclarationBytes = 4 * 1024 * 1024;
    private const int DeclarationMembers = 20_000;
    private sealed record DeclarationOrigin(string Type);

    internal static async Task<XDocument> ExpandDeclarations(JsonElement input, CancellationToken token, List<string>? inlineSources = null)
    {
        var manifest = KinematicTree.Fields(input, "template.declarations", "schema", "root", "entry", "sources");
        if (KinematicTree.ReadText(manifest["schema"], "template.declarations.schema") != DeclarationSchema ||
            manifest["sources"].ValueKind != JsonValueKind.Array || manifest["sources"].GetArrayLength() is < 1 or > 32)
            throw DeclarationError("expected schema and 1 to 32 sources");
        string entry = KinematicTree.ReadText(manifest["entry"], "template.declarations.entry");
        string? root = manifest["root"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicTree.ReadText(manifest["root"], "template.declarations.root");
        var types = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = DeclarationBytes;
        int members = DeclarationMembers;
        foreach (var source in manifest["sources"].EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var fields = KinematicTree.Fields(source, "declaration source", "path", "sha256", "xml");
            byte[] data;
            if (fields["xml"].ValueKind == JsonValueKind.String &&
                fields["path"].ValueKind == JsonValueKind.Undefined && fields["sha256"].ValueKind == JsonValueKind.Undefined)
            {
                string xml = fields["xml"].GetString()!;
                if (Encoding.UTF8.GetByteCount(xml) > remaining) throw DeclarationError("source size limit");
                data = Encoding.UTF8.GetBytes(xml);
            }
            else if (root != null && fields["xml"].ValueKind == JsonValueKind.Undefined)
            {
                string relative = KinematicTree.ReadText(fields["path"], "declaration path").Replace('\\', '/');
                string digest = KinematicTree.ReadText(fields["sha256"], "declaration sha256");
                if (!relative.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || !paths.Add(relative) ||
                    relative.Split('/').Any(part => part.Length == 0 || part is "." or "..") ||
                    digest.Length != 64 || !digest.All(char.IsAsciiHexDigit))
                    throw DeclarationError("invalid or duplicate source path or SHA-256");
                string path = root.TrimEnd('/', '\\') + "/" + relative;
                string[] parts = LocalSnapshot.PathParts(path, "KINEMATIC_TEMPLATE_DECLARATIONS: invalid local path");
                string drive = path[..2] + "\\";
                if (new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable))
                    throw DeclarationError("expected a local drive");
                path = AssemblyTools.LocalFile(drive, string.Join('/', parts));
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length > remaining) throw DeclarationError("source size limit");
                data = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(data, token);
                if (stream.ReadByte() != -1 || !OsdTools.Hash(data).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw DeclarationError("source SHA-256 mismatch: " + relative);
            }
            else throw DeclarationError("expected inline xml or a pinned relative path under root");
            remaining -= data.Length;

            XDocument doc;
            try { doc = OsdTools.LoadDraftXml(data); }
            catch (XmlException ex) { throw DeclarationError(ex.Message); }
            if (doc.Root is not { } collection || collection.Name != "SCCollection" ||
                doc.DescendantNodes().OfType<XProcessingInstruction>().Any())
                throw DeclarationError("expected an SCCollection document");
            inlineSources?.Add(doc.ToString(SaveOptions.DisableFormatting));
            foreach (var node in collection.Descendants())
            {
                if (--members < 0 || node.Ancestors().Take(129).Count() > 128 ||
                    node.Name.Namespace != XNamespace.None || node.Attributes().Any(a => a.IsNamespaceDeclaration) ||
                    node.Name.LocalName is "SCInclude" or "Include" or "Import")
                    throw DeclarationError("unsupported declaration node: " + node.Name);
                _ = DeclaredType(node);
            }
            foreach (var declaration in collection.Elements())
            {
                if (declaration.Name != "SCType" || AttributeName(declaration, "ID") is not { } id ||
                    DeclaredType(declaration) == null || !types.TryAdd(id, declaration))
                    throw DeclarationError("invalid or duplicate declaration: " + KinematicCollisions.Id(declaration));
            }
        }

        if (!types.TryGetValue(entry, out var selected) || AttributeName(selected, "ID") != entry)
            throw DeclarationError("unknown entry: " + entry);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry };
        int budget = DeclarationMembers;
        int characterBudget = DeclarationBytes * 4;
        var machine = Expand(selected, 0, declarationInstance: true);
        if (machine.Descendants().Any(n => n.Ancestors().Take(129).Count() > 128))
            throw DeclarationError("expanded document depth limit");
        if (DeclaredType(machine) != "AbstractMachine")
            throw DeclarationError("entry must terminate in AbstractMachine");
        return new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));

        XElement Expand(XElement layer, int depth, bool declarationInstance = false)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 128 || --budget < 0) throw DeclarationError("expansion size limit");
            string? type = DeclaredType(layer);
            var result = new XElement(layer.Name);
            if (type != null && types.TryGetValue(type, out var parent))
            {
                if (AttributeName(parent, "ID") != type || !active.Add(type))
                    throw DeclarationError("cyclic or mismatched type: " + type);
                var expanded = Expand(parent, depth + 1, declarationInstance: true);
                active.Remove(type);
                foreach (var a in expanded.Attributes()) CopyAttribute(result, a);
                var children = expanded.Nodes().ToArray();
                expanded.RemoveNodes();
                result.Add(children);
                result.AddAnnotation(new DeclarationOrigin(type));
                type = DeclaredType(expanded);
            }
            else if (type != null && !ExpandedTypes.Contains(type) && type is not ("AbstractMachine" or "FileName" or "TComplexTransformation3d"))
                throw DeclarationError("missing declaration: " + type);

            foreach (var a in layer.Attributes())
                if (a.Name != "Type" && a.Name != "type" && (!declarationInstance || a.Name != "ID"))
                    CopyAttribute(result, a);
            if (declarationInstance && layer == selected) result.SetAttributeValue("ID", entry);
            if (type != null) result.SetAttributeValue("Type", type);
            Merge(result, layer, depth);
            return result;
        }

        void CopyAttribute(XElement target, XAttribute attribute)
        {
            Charge(attribute.Name.LocalName.Length + attribute.Value.Length);
            target.SetAttributeValue(attribute.Name, attribute.Value);
        }

        void Charge(int characters)
        {
            characterBudget -= characters;
            if (characterBudget < 0) throw DeclarationError("expanded text size limit");
        }

        void Merge(XElement result, XElement layer, int depth)
        {
            if (depth > 128) throw DeclarationError("expansion depth limit");
            if (layer.Name == "SCArray") result.RemoveNodes();
            var elements = layer.Elements().ToArray();
            if (elements.Length == 0)
            {
                if (layer.Nodes().OfType<XText>().Any())
                {
                    if (result.HasElements) throw DeclarationError("mixed content: " + layer.Name);
                    string text = layer.Value;
                    Charge(text.Length);
                    result.Value = text;
                }
                return;
            }
            if (layer.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) ||
                result.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)))
                throw DeclarationError("mixed content: " + layer.Name);
            var existing = result.Elements().ToDictionary(KinematicCollisions.Id, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in elements)
            {
                string key = KinematicCollisions.Id(field);
                if (layer.Name == "SCArray")
                {
                    result.Add(Expand(field, depth + 1));
                    continue;
                }
                if (!seen.Add(key)) throw DeclarationError("duplicate member: " + key);
                if (!existing.TryGetValue(key, out var old))
                {
                    result.Add(Expand(field, depth + 1));
                    continue;
                }
                if (KinematicCollisions.Id(old) != key || field.Name != old.Name && field.Name.LocalName != key)
                    throw DeclarationError("conflicting member: " + key);
                if (field.Name == "SCArray")
                {
                    old.ReplaceWith(Expand(field, depth + 1));
                    continue;
                }
                if (DeclaredType(field) is { } overrideType && old.Annotation<DeclarationOrigin>()?.Type != overrideType)
                {
                    var expanded = Expand(field, depth + 1);
                    if (DeclaredType(old) != DeclaredType(expanded)) throw DeclarationError("conflicting type: " + key);
                    // Merge only the explicitly written override. A distinct declared subtype is applied in full.
                    if (types.ContainsKey(overrideType))
                    {
                        MergeOverride(old, expanded);
                        old.RemoveAnnotations<DeclarationOrigin>();
                        old.AddAnnotation(new DeclarationOrigin(overrideType));
                    }
                    else MergeOverride(old, field);
                }
                else MergeOverride(old, field);
            }

            void MergeOverride(XElement old, XElement field)
            {
                foreach (var a in field.Attributes())
                    if (a.Name != "Type" && a.Name != "type") CopyAttribute(old, a);
                Merge(old, field, depth + 1);
            }
        }
    }

    internal static KinematicStandardProperties.Property[] DeclarationProperties(XElement machine, bool metadata = false)
    {
        var core = new XElement("SCCollection", new[] { "AbstractMachine", "TMachineNode" }
            .Select(type => new XElement("SCType", new XAttribute("ID", type), new XAttribute("Type", "ComplexType"))));
        return KinematicStandardProperties.Inspect(machine, [core], metadata);
    }

    private static string? DeclaredType(XElement node) =>
        TypeName(node) ?? (node.Attribute("Type") == null && node.Attribute("type") == null
            ? null : throw DeclarationError("invalid type: " + node.Name));

    private static McpException DeclarationError(string message) => new("KINEMATIC_TEMPLATE_DECLARATIONS: " + message);
}

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_template_declarations", ReadOnly = true, Idempotent = true),
     Description("Развернуть явные локальные XML-декларации по ID и показать унаследованные значения и доступные правки. Не требует библиотеки MM19.")]
    public static Task<string> InspectTemplateDeclarations(
        [Description("Объект mm.template-declarations/1 с entry, sources и необязательным локальным root. Источник задаётся как {xml} или {path,sha256}.")] JsonElement declarations,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var sources = new List<string>();
        var doc = await KinematicStandard.ExpandDeclarations(declarations, cancellationToken, sources);
        var portable = KinematicStandard.InlineDeclarationManifest(declarations, sources);
        var machine = doc.Root!.Element("SCType")!;
        var xml = doc.ToString(SaveOptions.DisableFormatting);
        return new
        {
            schema = "mm.template-declarations-result/1",
            template = new { declarations },
            sourceTemplate = new { declarations = portable },
            xml,
            sha256 = Hash(Encoding.UTF8.GetBytes(xml)),
            properties = KinematicStandard.DeclarationProperties(machine),
            propertyMetadata = KinematicStandard.DeclarationProperties(machine, metadata: true)
        };
    });
}