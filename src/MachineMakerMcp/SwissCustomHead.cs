using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class SwissTools
{
    private sealed record CustomHead(string Path, string ManifestSha256, JsonElement Setup,
        JsonElement AssemblyToX1, JsonElement Bindings);

    // Prepare references only. The package readers verify paths, manifest bytes and models on use.
    internal static JsonObject CustomHeadAssembly(JsonElement input, JsonObject template)
    {
        CustomHead head;
        try { head = input.Deserialize<CustomHead>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("SWISS_CUSTOM_HEAD_FORMAT"); }
        if (!head.Path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase))
            throw new McpException("ASSEMBLY_PATH");
        LocalSnapshot.PathParts(head.Path, "ASSEMBLY_PATH");
        if (head.ManifestSha256.Length != 64 || !head.ManifestSha256.All(char.IsAsciiHexDigitLower))
            throw new McpException("LAYOUT_FORMAT");

        var manual = CalculateManualB(head.Setup);
        var parameters = new SwissOsdDraft.XmlParameters(head.Setup);
        if (parameters.PrecisionErrors(manual.Holders).FirstOrDefault() is { } error)
            throw new McpException(error);
        var (_, branches) = ReadBindings(head.AssemblyToX1, head.Bindings, ["/Items/0", "/Items/1"]);
        if (branches["/Items/0"] == branches["/Items/1"])
            throw new McpException("SWISS_OSD_PAIR_REQUIRED");

        // Start from the five validated fields, never from the control head's geometry or holder positions.
        var assembly = JsonSerializer.SerializeToNode(input)!.AsObject();
        foreach (var key in new[] { "expectedAxes", "spindleImages", "nodeImages" })
            assembly[key] = template[key]!.DeepClone();
        var b = assembly["expectedAxes"]!.AsArray().Single(row => row!["role"]!.GetValue<string>() == "B")!;
        b["home"] = parameters.Initial;
        b["design"] = parameters.Design;
        return assembly;
    }
}
