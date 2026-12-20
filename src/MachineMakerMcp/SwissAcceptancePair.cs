using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using IOPath = System.IO.Path;

namespace MachineMakerMcp;

// Two static parent poses recorded for the split Type A acceptance example only.
// This is an input to check_ch_pair. No contact test or movement is performed here.
internal sealed record SwissAcceptancePair(string Path, string SourceSha256, ChPairBody FirstBody,
    ChPairBody SecondBody, double ToleranceMm)
{
    // MachineMaker19-Research/tools/verify_swiss_split_ch.py, IMAGE_SET.
    private const string ImageSet = "5d953d4b668cbfeaa4cf3982bfd95efad829f357de8de8d3e3a45309fe1ffaa5";

    // Full 10 OSD + 10 CH inventory of the built-in Type A control generator.
    private const string StandaloneImageSet = "07062c804d8b393c0ddb6687d7cc3b56fd7acec5ef1270b90df97af0de562a3e";

    internal static void AddToResponse(JsonObject response, string xmlPath, MillingInventory inventory,
        JsonElement request)
    {
        // A custom machine has no reference X1/Y2 poses. Leave its response unchanged.
        if (!MatchesRequest(request)) return;
        if (response["axisComparison"] is not JsonObject comparison ||
            comparison["matches"] is not JsonValue status || !status.TryGetValue<bool>(out var matches))
            response["controlChPairUnavailable"] = "axis_comparison_missing";
        else if (!matches)
            response["controlChPairUnavailable"] = "axis_mismatch";
        else if ((FromInventory(xmlPath, inventory, StandaloneImageSet) ??
                  FromInventory(xmlPath, inventory, ImageSet)) is { } pair)
            response["controlChPairArguments"] = JsonSerializer.SerializeToNode(pair, JsonSerializerOptions.Web);
        else
            response["controlChPairUnavailable"] = "image_set_mismatch";
    }

    internal static bool MatchesRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("path", out var path) ||
            path.ValueKind != JsonValueKind.String || IOPath.GetDirectoryName(path.GetString()) is not { Length: > 0 } dir)
            return false;
        try
        {
            var expected = SwissControlPreset.Split(SwissControlPreset.Assembly());
            SwissControlPreset.ApplyAcceptance(expected);
            expected["path"] = IOPath.Combine(dir, "assembly.mm.json");
            foreach (var (key, field) in new[] { ("spindleImages", "axis"), ("nodeImages", "role") })
                foreach (var image in expected[key]!.AsArray())
                    image!["path"] = IOPath.Combine(dir, image[field]!.GetValue<string>() + ".osd");
            return JsonElement.DeepEquals(request, JsonSerializer.SerializeToElement(expected));
        }
        catch (McpException)
        {
            // Unavailable control resources must not invalidate an ordinary assembly.
            return false;
        }
    }

    internal static SwissAcceptancePair? FromInventory(string xmlPath, MillingInventory inventory, string expectedImageSet)
    {
        if (inventory.Schema != SwissOutput.Version || inventory.Files.Length != 21) return null;
        var pins = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string? xmlHash = null;
        foreach (var entry in inventory.Files)
        {
            if (entry.Size <= 0 || entry.Sha256 is not { Length: 64 } ||
                !entry.Sha256.All(char.IsAsciiHexDigitLower)) return null;
            if (entry.Path == IOPath.GetFileName(xmlPath))
            {
                if (xmlHash != null) return null;
                xmlHash = entry.Sha256;
            }
            else if (!entry.Path.StartsWith("Images/", StringComparison.Ordinal) ||
                     !pins.TryAdd(entry.Path[7..], entry.Sha256)) return null;
        }
        if (xmlHash == null || pins.Count != 20) return null;
        var records = string.Concat(pins.Select(row => $"{row.Key} {row.Value}\n"));
        if (OsdTools.Hash(Encoding.UTF8.GetBytes(records)) != expectedImageSet) return null;

        static double[] Translation(double x, double y) => [1,0,0,x, 0,1,0,y, 0,0,1,0, 0,0,0,1];
        var x1 = new ChPairBody("AxisX1", pins["AxisX1.osd"], pins["AxisX1.ch"],
            Translation(-17.75, 10.8886606370768), Translation(-17.75, 10.8886606370768));
        var y2 = new ChPairBody("AxisY2", pins["AxisY2.osd"], pins["AxisY2.ch"],
            Translation(7, 0), Translation(10, 0));
        return new(xmlPath, xmlHash, x1, y2, 0.001);
    }
}
