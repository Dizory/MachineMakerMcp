using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string MultiToolMillId = "MachineEquipment_multi_tool_head";
    private const string DefaultMultiToolMillLayout = "MillMachine_3d_XYZ_Tool";

    private static object MultiToolMillSetup() => new
    {
        sourceMenuLabel = "Multi Tool Template", defaultLayout = DefaultMultiToolMillLayout,
        layoutIds = MillingLayouts, headTool = "generate_multi_head", defaultParent = "ToolMount",
        required = new[] { "head.modules" }, parametric = false
    };

    private static JsonObject BuildMultiToolMill(string name, JsonElement setup, out JsonObject geometryArguments)
    {
        var fields = KinematicTree.Fields(setup, "setup", "layout", "head", "overlay");
        string layout = KinematicTree.ReadText(fields["layout"], "setup.layout", DefaultMultiToolMillLayout);
        if (!IsMillingLayout(layout)) throw new McpException("setup.layout must be a milling layout ID.");
        var headInput = fields["head"];
        if (headInput.ValueKind != JsonValueKind.Object)
            throw new McpException("setup.head must supply the measured modules of the multi-tool head.");

        var definition = MillingGeometryKinematics.Build(name, MillingGeometryProfile.Find(layout));
        var nodes = definition["nodes"]!.AsArray();
        // The compound head occupies the existing tool mount. The fixture and
        // the mount frame come from the selected milling calculation.
        nodes.Remove(nodes.Single(node => (string?)node!["id"] == "Tool"));
        if (fields["overlay"].ValueKind != JsonValueKind.Undefined) ApplyTemplateOverlay(definition, fields["overlay"]);

        // Validate the same fields as generate_multi_head before applying this
        // template's fixed defaults, including duplicate JSON member checks.
        var headFields = KinematicTree.Fields(headInput, "setup.head", "id", "parent", "origin", "rotation", "channel",
            "body", "image", "removable", "native", "modules");
        if (headFields["native"].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True))
            throw new McpException("setup.head.native must be true for the multi-tool milling template.");
        var head = JsonNode.Parse(headInput.GetRawText())!.AsObject();
        if (headFields["id"].ValueKind == JsonValueKind.Undefined) head["id"] = "MultiToolHead";
        if (headFields["parent"].ValueKind == JsonValueKind.Undefined) head["parent"] = "ToolMount";
        head["native"] = true;
        var generated = JsonSerializer.SerializeToNode(KinematicMultiHead.Generate(
            JsonSerializer.SerializeToElement(definition, AutonomousJson), JsonSerializer.SerializeToElement(head, AutonomousJson),
            default, generateBodies: false), AutonomousJson)!;
        geometryArguments = generated["recipe"]!.DeepClone().AsObject();
        return generated["definition"]!.DeepClone().AsObject();
    }
}
