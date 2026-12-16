using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicFixedTableGeometry(double PlateWidth, double PlateDepth, double PlateThickness,
    double PedestalWidth, double PedestalDepth, double PedestalHeight)
{
    internal static KinematicFixedTableGeometry Read(JsonElement input)
    {
        var fields = KinematicTree.Fields(input, "setup.geometry", "plateWidth", "plateDepth", "plateThickness",
            "pedestalWidth", "pedestalDepth", "pedestalHeight");

        double ReadSize(string key)
        {
            double value = KinematicSettings.Number(fields[key], "setup.geometry." + key);
            return value is >= 0.001 and <= 100_000 ? value :
                throw new McpException($"STATIC_EQUIPMENT: {key} must be in [0.001, 100000] mm");
        }

        var geometry = new KinematicFixedTableGeometry(ReadSize("plateWidth"), ReadSize("plateDepth"),
            ReadSize("plateThickness"), ReadSize("pedestalWidth"), ReadSize("pedestalDepth"), ReadSize("pedestalHeight"));
        if (geometry.PedestalWidth > geometry.PlateWidth || geometry.PedestalDepth > geometry.PlateDepth)
            throw new McpException("STATIC_EQUIPMENT: pedestal footprint must fit beneath the plate");
        return geometry;
    }

    internal void Write(StepImageDirectory images, JsonObject body, JsonObject surface, CancellationToken token)
    {
        // The seating plane of the pedestal is Z=0 in the table body frame.
        // The surface frame is relative to the upper face of the plate.
        var origin = surface["origin"]?.Deserialize<double[]>() ?? [0, 0, 0];
        origin[2] += PedestalHeight + PlateThickness;
        surface["origin"] = JsonSerializer.SerializeToNode(origin);
        PutBox([0, 0, PedestalHeight / 2], [PedestalWidth, PedestalDepth, PedestalHeight], [0.35, 0.41, 0.46], body);

        // A separate node keeps the plate in the body frame even if the fixture surface is clocked or offset.
        var plate = new JsonObject
        {
            ["id"] = body["id"]!.GetValue<string>() + "Plate",
            ["parent"] = body["id"]!.GetValue<string>(),
            ["kind"] = "fixed"
        };
        PutBox([0, 0, PedestalHeight + PlateThickness / 2], [PlateWidth, PlateDepth, PlateThickness], [0.55, 0.61, 0.66], plate);
        ((JsonArray)body.Parent!).Add(plate);

        void PutBox(double[] center, double[] size, double[] color, JsonObject node)
        {
            token.ThrowIfCancellationRequested();
            var mesh = new KinematicSolidMesh();
            mesh.Box(center, size);
            byte[] bytes = mesh.Encode(color, token);
            string file = ReferenceEquals(node, body) ? "Pedestal.osd" : "Plate.osd";
            string sha256 = OsdTools.Hash(bytes);
            images.Write(file, bytes, sha256);
            node["image"] = JsonSerializer.SerializeToNode(new { path = Path.Combine(images.Path, file), sha256 });
        }
    }
}
