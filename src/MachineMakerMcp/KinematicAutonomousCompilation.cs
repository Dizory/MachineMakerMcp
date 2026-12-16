using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "compile_template_declarations", ReadOnly = true, Idempotent = true),
     Description("Скомпилировать декларации в переносимый шаблон с унаследованными полями. Можно использовать автономную заводскую компоновку как исходную декларацию.")]
    public static Task<string> CompileTemplateDeclarations(
        JsonElement declarations,
        [Description("Необязательная основа {selection, id, setup?, properties?, parentProfile?}; selection начинается с Autonomous/. В декларациях используйте Type, равный id.")] JsonElement? autonomousBase = null,
        [Description("Типизированные правки развёрнутых свойств в формате create_kinematic_draft.")] JsonElement? properties = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (autonomousBase is { } source)
            declarations = KinematicStandard.AddAutonomousDeclaration(declarations, source);
        var sources = new List<string>();
        var doc = await KinematicStandard.ExpandDeclarations(declarations, cancellationToken, sources);
        var sourceManifest = KinematicStandard.InlineDeclarationManifest(declarations, sources);
        var machine = doc.Root!.Element("SCType")!;
        if (properties.HasValue)
            KinematicStandardProperties.Apply(machine, properties.Value, KinematicStandard.DeclarationProperties(machine));
        string xml = doc.ToString(SaveOptions.DisableFormatting);
        byte[] bytes = Encoding.UTF8.GetBytes(xml);
        if (bytes.Length > 4 * 1024 * 1024 ||
            ParseLinks(bytes, cancellationToken, includeSchemaPaths: true).Any(link =>
                !string.IsNullOrWhiteSpace(link.Reference) || !string.IsNullOrWhiteSpace(link.ChReference)) ||
            machine.Descendants().Any(ReferencesFile))
            throw new McpException("KINEMATIC_TEMPLATE_DECLARATIONS: portable output requires inline data without external assets and within the source size limit");

        string entry = KinematicCollisions.Id(machine);
        var frozen = JsonSerializer.SerializeToElement(new
        {
            schema = KinematicStandard.DeclarationSchema, entry, sources = new[] { new { xml } }
        });
        // Verify that the flattened manifest is itself a valid standalone declaration.
        _ = await KinematicStandard.ExpandDeclarations(frozen, cancellationToken);
        return new
        {
            schema = "mm.portable-template-declarations/1",
            template = new { declarations = frozen },
            sourceTemplate = new { declarations = sourceManifest },
            sourceProperties = properties,
            xml, sha256 = Hash(bytes),
            properties = KinematicStandard.DeclarationProperties(machine),
            propertyMetadata = KinematicStandard.DeclarationProperties(machine, metadata: true)
        };
    });

    private static bool ReferencesFile(XElement node)
    {
        string[] names = ["CHFileName", "SPPFile", "SNCIFile", "ImageFileName", "IconFileName"];
        if (names.Any(key => !string.IsNullOrWhiteSpace((string?)node.Attribute(key)))) return true;
        if (!string.Equals((string?)node.Attribute("Type"), "FileName", StringComparison.OrdinalIgnoreCase) && !names.Contains(KinematicCollisions.Id(node))) return false;
        return !string.IsNullOrWhiteSpace((string?)node.Attribute("DefaultValue")) ||
            !string.IsNullOrWhiteSpace((string?)node.Attribute("InchDefaultValue")) ||
            node.Attribute("DefaultValueExpression") != null || !string.IsNullOrWhiteSpace(node.Value);
    }
}

internal static partial class KinematicStandard
{
    internal static JsonElement InlineDeclarationManifest(JsonElement original, List<string> sources) =>
        JsonSerializer.SerializeToElement(new
        {
            schema = DeclarationSchema, entry = original.GetProperty("entry").GetString(),
            sources = sources.Select(xml => new { xml })
        });

    internal static JsonElement AddAutonomousDeclaration(JsonElement declarations, JsonElement source)
    {
        var fields = KinematicTree.Fields(source, "autonomousBase", "selection", "id", "setup", "properties", "parentProfile");
        string selection = KinematicTree.ReadText(fields["selection"], "autonomousBase.selection");
        string id = KinematicTree.ReadText(fields["id"], "autonomousBase.id");
        if (!IsAutonomous(selection) || !Identifier(id) || id.Equals("AbstractMachine", StringComparison.OrdinalIgnoreCase) || ExpandedTypes.Contains(id) ||
            id.Equals("FileName", StringComparison.OrdinalIgnoreCase) || id.Equals("TComplexTransformation3d", StringComparison.OrdinalIgnoreCase))
            throw DeclarationError("invalid autonomous base selection or declaration ID");

        JsonElement? Optional(string key) => fields[key].ValueKind == JsonValueKind.Undefined ? null : fields[key];
        var inspection = JsonSerializer.SerializeToElement(InspectAutonomous(selection, id, Optional("setup"),
            Optional("properties"), Optional("parentProfile"), null), AutonomousJson);
        var profile = inspection.GetProperty("templateProfile");
        if (profile.ValueKind != JsonValueKind.Object)
            throw DeclarationError("autonomous base requires a complete definition");
        var definition = profile.GetProperty("definition");
        var doc = KinematicXml.Build(KinematicTree.Parse(definition), definition, id, Guid.Empty);
        DescribeAutonomousSettings(doc.Root!.Element("SCType")!);
        var manifest = KinematicTree.Fields(declarations, "template.declarations", "schema", "root", "entry", "sources");
        if (manifest["sources"].ValueKind != JsonValueKind.Array)
            throw DeclarationError("expected sources array");
        var result = JsonNode.Parse(declarations.GetRawText())!.AsObject();
        result["sources"]!.AsArray().Insert(0, new JsonObject { ["xml"] = doc.ToString(SaveOptions.DisableFormatting) });
        return JsonSerializer.SerializeToElement(result);
    }

    // Add editable declarations only for values already authored by the standalone
    // generator. The choices come from the same validation catalog as machineSettings.
    private static void DescribeAutonomousSettings(XElement machine)
    {
        foreach (var field in KinematicMachineSettings.Groups.Values.SelectMany(group => group))
        {
            var path = field.XmlPath.Split('/');
            if (path[0] == "Schema") continue;
            XElement? current = machine;
            foreach (string part in path)
                current = current?.Element(part);
            if (current == null || current.Attribute("Type") != null) continue;
            current.SetAttributeValue("Type", field.Kind switch
            {
                "boolean" => "Boolean",
                "integer" => "Integer",
                "enum" => "Enumerated",
                "text" => "String",
                "reference" => "FileName",
                _ => "Double"
            });
            if (field.Choices is { } choices)
                current.Add(choices.Select(choice => new XElement("SCType", new XAttribute("ID", choice), new XAttribute("Type", "None"))));
            foreach (var container in current.Ancestors().TakeWhile(node => node != machine))
                if (container.Attribute("Type") == null)
                    container.SetAttributeValue("Type", "ComplexType");
        }
    }
}
