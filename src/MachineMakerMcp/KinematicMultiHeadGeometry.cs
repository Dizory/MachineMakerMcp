using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static partial class KinematicMultiHead
{
    private sealed record Body(JsonObject Carrier, KinematicSolidMesh Mesh, double[] Color);

    private static void ApplyFrame(JsonObject frame, Dictionary<string, JsonElement> input, string path,
        List<Body> bodies, JsonObject? carrier = null)
    {
        Copy(frame, input, "origin", "rotation");
        carrier ??= frame;
        if (Present(input["image"]))
        {
            if (Present(input["body"])) throw Error(path, "choose either image or body");
            var image = KinematicTree.ParseImage(input["image"], path + ".image");
            if (image.Frame != "local" || image.AllowEmptyAxis || !image.Path.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
                throw Error(path + ".image", "expected a local-frame OSD");
            Copy(carrier, input, "image");
        }
        if (!Present(input["body"])) return;

        string bodyPath = path + ".body";
        var fields = KinematicTree.Fields(input["body"], bodyPath, "size", "center", "color");
        var size = ReadVector(fields["size"], bodyPath + ".size");
        var center = ReadVector(fields["center"], bodyPath + ".center", [0, 0, 0]);
        var color = ReadVector(fields["color"], bodyPath + ".color", [0.58, 0.62, 0.67]);
        if (color.Any(value => value is < 0 or > 1))
            throw Error(bodyPath + ".color", "expected RGB components between 0 and 1");
        for (int i = 0; i < 3; i++)
        {
            float min = (float)(center[i] - size[i] / 2);
            float max = (float)(center[i] + size[i] / 2);
            if (!float.IsFinite(min) || !float.IsFinite(max) || min >= max)
                throw Error(bodyPath + ".size", "expected positive dimensions resolvable in OSD precision");
        }

        var mesh = new KinematicSolidMesh();
        mesh.Box(center, size);
        bodies.Add(new Body(carrier, mesh, color));
    }

    private static double[] ReadVector(JsonElement value, string path, double[]? fallback = null)
    {
        if (!Present(value) && fallback != null) return fallback;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error(path, "expected three finite coordinates");
        var result = new double[3];
        for (int i = 0; i < result.Length; i++)
            if (value[i].ValueKind != JsonValueKind.Number || !value[i].TryGetDouble(out result[i]) || !double.IsFinite(result[i]))
                throw Error(path, "expected three finite coordinates");
        return result;
    }

    private static JsonElement PublishBodies(JsonObject output, List<Body> bodies, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = StepImageDirectory.Create(facets: true);
        try
        {
            foreach (var body in bodies)
            {
                token.ThrowIfCancellationRequested();
                string file = (string)body.Carrier["id"]! + ".osd";
                byte[] bytes = body.Mesh.Encode(body.Color, token);
                string sha256 = OsdTools.Hash(bytes);
                directory.Write(file, bytes, sha256);
                body.Carrier["image"] = new JsonObject { ["path"] = Path.Combine(directory.Path, file), ["sha256"] = sha256 };
            }
            var definition = JsonSerializer.SerializeToElement(output);
            _ = KinematicTree.ForPreview(definition);
            token.ThrowIfCancellationRequested();
            return definition;
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }
}
