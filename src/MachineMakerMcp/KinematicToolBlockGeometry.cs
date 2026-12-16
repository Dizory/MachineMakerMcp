using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static partial class KinematicToolBlock
{
    private static JsonElement PublishBody(JsonObject definition, JsonObject mount, string id, JsonElement body,
        CancellationToken token)
    {
        var fields = KinematicTree.Fields(body, "block.body", "size", "center", "color");
        var size = Vector(fields["size"], "block.body.size");
        var center = Vector(fields["center"], "block.body.center");
        var color = Vector(fields["color"], "block.body.color", [0.58, 0.62, 0.67]);
        for (int i = 0; i < 3; i++)
        {
            float min = (float)(center[i] - size[i] / 2);
            float max = (float)(center[i] + size[i] / 2);
            if (!float.IsFinite(min) || !float.IsFinite(max) || min >= max)
                throw Error("block.body.size", "expected positive dimensions resolvable at the given center in OSD precision");
        }
        if (color.Any(value => value is < 0 or > 1))
            throw Error("block.body.color", "expected three RGB components in [0,1]");

        var mesh = new KinematicSolidMesh();
        mesh.Box(center, size);
        byte[] bytes = mesh.Encode(color, token);
        string sha256 = OsdTools.Hash(bytes);
        token.ThrowIfCancellationRequested();
        var directory = StepImageDirectory.Create(facets: true);
        try
        {
            string file = id + ".osd";
            directory.Write(file, bytes, sha256);
            mount["image"] = new JsonObject { ["path"] = Path.Combine(directory.Path, file), ["sha256"] = sha256 };
            var result = JsonSerializer.SerializeToElement(definition);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }
}
