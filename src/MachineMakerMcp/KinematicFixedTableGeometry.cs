using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicFixedTableGeometry(double PlateWidth, double PlateDepth, double PlateThickness,
    double PedestalWidth, double PedestalDepth, double PedestalHeight, string Support, string PlateShape,
    double LegWidth, double LegDepth, KinematicFixedTableGeometry.Slots? TSlots)
{
    internal sealed record Slots(int Count, double Pitch, double MouthWidth, double CavityWidth, double Lip, double Depth);

    internal static KinematicFixedTableGeometry Read(JsonElement input)
    {
        var fields = KinematicTree.Fields(input, "setup.geometry", "plateWidth", "plateDepth", "plateThickness",
            "pedestalWidth", "pedestalDepth", "pedestalHeight", "support", "plateShape", "legWidth", "legDepth", "tSlots");

        double width = Size(fields["plateWidth"], "plateWidth");
        double depth = Size(fields["plateDepth"], "plateDepth");
        double thickness = Size(fields["plateThickness"], "plateThickness");
        double pedestalWidth = Size(fields["pedestalWidth"], "pedestalWidth");
        double pedestalDepth = Size(fields["pedestalDepth"], "pedestalDepth");
        double height = Size(fields["pedestalHeight"], "pedestalHeight");
        string support = KinematicTree.ReadText(fields["support"], "support", "pedestal");
        string shape = KinematicTree.ReadText(fields["plateShape"], "plateShape", "rectangular");
        if (support is not ("pedestal" or "fourLegs") || shape is not ("rectangular" or "round"))
            throw Invalid("support expects pedestal or fourLegs; plateShape expects rectangular or round");
        if (pedestalWidth > width || pedestalDepth > depth || shape == "round" &&
            (width != depth || double.Hypot(pedestalWidth, pedestalDepth) > width * Math.Cos(Math.PI / 64)))
            throw Invalid("support footprint must fit beneath the plate (round plates use equal width and depth)");

        double legWidth = 0, legDepth = 0;
        if (support == "fourLegs")
        {
            legWidth = Size(fields["legWidth"], "legWidth");
            legDepth = Size(fields["legDepth"], "legDepth");
            if (2 * legWidth >= pedestalWidth || 2 * legDepth >= pedestalDepth)
                throw Invalid("reserve a positive opening between the four legs");
        }
        else if (fields["legWidth"].ValueKind != JsonValueKind.Undefined ||
            fields["legDepth"].ValueKind != JsonValueKind.Undefined)
            throw Invalid("legWidth and legDepth require fourLegs");

        Slots? slots = null;
        if (fields["tSlots"].ValueKind != JsonValueKind.Undefined)
        {
            if (shape != "rectangular") throw Invalid("tSlots require a rectangular plate");
            var spec = KinematicTree.Fields(fields["tSlots"], "tSlots", "count", "pitch", "mouthWidth",
                "cavityWidth", "lip", "depth");
            double count = Size(spec["count"], "tSlots.count");
            if (count != Math.Truncate(count) || count > 16) throw Invalid("tSlots.count must be an integer in [1, 16]");
            slots = new((int)count, Size(spec["pitch"], "tSlots.pitch"), Size(spec["mouthWidth"], "tSlots.mouthWidth"),
                Size(spec["cavityWidth"], "tSlots.cavityWidth"), Size(spec["lip"], "tSlots.lip"), Size(spec["depth"], "tSlots.depth"));
            double minimum = Math.Max(width, thickness) * 1e-6;
            if (slots.CavityWidth - slots.MouthWidth <= 2 * minimum || slots.Depth - slots.Lip <= minimum ||
                thickness - slots.Depth <= minimum || (count > 1 && slots.Pitch - slots.CavityWidth <= minimum) ||
                width - ((count - 1) * slots.Pitch + slots.CavityWidth) <= 2 * minimum)
                throw Invalid("T-slots must leave side walls, lip, base and clearance between grooves");
        }
        return new(width, depth, thickness, pedestalWidth, pedestalDepth, height, support, shape, legWidth, legDepth, slots);
    }

    private static double Size(JsonElement input, string key)
    {
        double value = KinematicSettings.Number(input, "setup.geometry." + key);
        return value is >= 0.001 and <= 100_000 ? value :
            throw Invalid($"{key} must be in [0.001, 100000] mm");
    }

    private static McpException Invalid(string message) => new("STATIC_EQUIPMENT: " + message);

    internal void Write(StepImageDirectory images, JsonObject body, JsonObject surface, CancellationToken token)
    {
        var origin = surface["origin"]?.Deserialize<double[]>() ?? [0, 0, 0];
        double top = PedestalHeight + PlateThickness;
        origin[2] += top;
        surface["origin"] = JsonSerializer.SerializeToNode(origin);

        var pedestal = new KinematicSolidMesh();
        if (Support == "fourLegs")
        {
            foreach (int side in new[] { -1, 1 })
            foreach (int end in new[] { -1, 1 })
                pedestal.Box([side * (PedestalWidth - LegWidth) / 2, end * (PedestalDepth - LegDepth) / 2,
                    PedestalHeight / 2], [LegWidth, LegDepth, PedestalHeight]);
        }
        else pedestal.Box([0, 0, PedestalHeight / 2], [PedestalWidth, PedestalDepth, PedestalHeight]);
        PutImage("Pedestal.osd", pedestal.Encode([0.35, 0.41, 0.46], token), body);

        // A separate node keeps the plate in the body frame even if the fixture surface is clocked or offset.
        var plate = new JsonObject
        {
            ["id"] = body["id"]!.GetValue<string>() + "Plate",
            ["parent"] = body["id"]!.GetValue<string>(),
            ["kind"] = "fixed"
        };
        double[] color = [0.55, 0.61, 0.66];
        if (TSlots is { } slots)
            PutImage("Plate.osd", GroovedPlate(top, slots, color, token), plate);
        else
        {
            var mesh = new KinematicSolidMesh();
            if (PlateShape == "round") mesh.Sleeve(PlateWidth / 2, PedestalHeight, top);
            else mesh.Box([0, 0, PedestalHeight + PlateThickness / 2], [PlateWidth, PlateDepth, PlateThickness]);
            PutImage("Plate.osd", mesh.Encode(color, token), plate);
        }
        ((JsonArray)body.Parent!).Add(plate);

        void PutImage(string file, byte[] bytes, JsonObject node)
        {
            string sha256 = OsdTools.Hash(bytes);
            images.Write(file, bytes, sha256);
            node["image"] = JsonSerializer.SerializeToNode(new { path = Path.Combine(images.Path, file), sha256 });
        }
    }

    private byte[] GroovedPlate(double top, Slots slots, double[] color, CancellationToken token)
    {
        double half = PlateWidth / 2, front = -PlateDepth / 2;
        var profile = new List<double[]>();
        void Add(double x, double z) => profile.Add([x, front, z]);
        Add(-half, PedestalHeight);
        Add(half, PedestalHeight);
        Add(half, top);
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            double x = (i - (slots.Count - 1) / 2.0) * slots.Pitch;
            double m = slots.MouthWidth / 2, c = slots.CavityWidth / 2;
            Add(x + m, top);
            Add(x + m, top - slots.Lip);
            Add(x + c, top - slots.Lip);
            Add(x + c, top - slots.Depth);
            Add(x - c, top - slots.Depth);
            Add(x - c, top - slots.Lip);
            Add(x - m, top - slots.Lip);
            Add(x - m, top);
        }
        Add(-half, top);
        int n = profile.Count;
        var frontVertices = profile.ToArray();
        var faces = new List<int[]>();
        foreach (var (a, b, c) in StepPolygon.Split(frontVertices, [0, -1, 0], [n], token))
        {
            faces.Add([a, b, c]);
            faces.Add([a + n, c + n, b + n]);
        }
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            faces.Add([next, i, i + n]);
            faces.Add([next, i + n, next + n]);
        }
        var vertices = frontVertices.Concat(frontVertices.Select(point => new[] { point[0], -front, point[2] })).ToArray();
        return OsdMeshWriter.Encode(new OsdMesh(vertices, faces.ToArray()),
            [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], "SprutCAM", color, token);
    }
}
