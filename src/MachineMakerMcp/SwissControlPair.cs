using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MachineMakerMcp;

internal static class SwissControlPair
{
    // Both sides derive the same pinned control images. No user model or file path is part of this request.
    internal sealed record SkeletonJob(JsonElement Setup, bool IncludeSpindles, string[] NodeRoles, bool ReadY2 = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? LinearLimitsMm = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ChStems = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? ToolChangeMm = null);

    internal static SwissWorker.Plan Prepare(SkeletonJob request, CancellationToken token)
    {
        SwissImageNodes.Validate(request.NodeRoles);
        var limits = request.LinearLimitsMm.HasValue ? SwissLinearLimits.Parse(request.LinearLimitsMm) : null;
        var fixture = Create(request.Setup, token);
        var plan = SwissOsdDraft.Prepare(fixture, token);
        if (request.IncludeSpindles)
        {
            plan.Images.Add("AxisC1", fixture.Images[0]);
            plan.Images.Add("AxisC2", fixture.Images[1]);
        }
        foreach (var role in request.NodeRoles)
            plan.Images.Add(SwissImageNodes.Stem(role), SwissImageNodes.ControlImage(role, fixture.Images[0], token));
        if (request.ChStems is { } stems && (stems.Length > plan.Images.Count ||
            stems.Distinct(StringComparer.Ordinal).Count() != stems.Length ||
            stems.Any(s => s == null || !plan.Images.ContainsKey(s))))
            throw new InvalidDataException("SWISS_CH_BINDING");
        return plan with
        {
            ChStems = request.ChStems,
            ToolChange = request.ToolChangeMm is { } input ? SwissToolChange.Parse(input) : null,
            IncludeSpindles = request.IncludeSpindles, NodeRoles = request.NodeRoles,
            LinearLimits = limits,
            ReadY2 = request.ReadY2 || limits?.IncludesY2 == true ||
                request.NodeRoles.Contains("Y2", StringComparer.Ordinal)
        };
    }

    internal static SwissOsdDraft.Job Create(JsonElement setup, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] fixedImage = CreateFixture();
        byte[] rotatingImage = OsdRigid.Apply(fixedImage,
        [
            1, 0, 0, 7,
            0, 0, -1, -11,
            0, 1, 0, 13,
            0, 0, 0, 1
        ], token);

        const string fixedNode = "/Items/0";
        const string rotatingNode = "/Items/1";
        const string fixedModel = "part-0001.osd";
        const string rotatingModel = "part-0002.osd";

        AssemblyTools.Node[] nodes =
        [
            new("", null, null, null),
            new(fixedNode, "", null, fixedModel),
            new(rotatingNode, "", null, rotatingModel)
        ];
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.assembly/1",
            units = "mm",
            nodes,
            models = new[]
            {
                new { path = fixedModel, sha256 = OsdTools.Hash(fixedImage), ch = "not_requested" },
                new { path = rotatingModel, sha256 = OsdTools.Hash(rotatingImage), ch = "not_requested" }
            },
            diagnostics = Array.Empty<object>()
        }, JsonSerializerOptions.Web);

        var assemblyToX1 = JsonSerializer.SerializeToElement(new
        {
            frame = "X1",
            units = "mm",
            matrixRowMajor = new double[]
            {
                0, -1, 0, 8.5,
                1, 0, 0, -17.25,
                0, 0, 1, 32.75,
                0, 0, 0, 1
            }
        });
        var bindings = JsonSerializer.SerializeToElement(new[]
        {
            new { nodeId = fixedNode, branch = "fixed" },
            new { nodeId = rotatingNode, branch = "rotating" }
        });
        return new(manifest, [fixedImage, rotatingImage], setup, assemblyToX1, bindings);
    }

    // Tetrahedron and three Snap records from osd_snap_fixture.py.
    private static byte[] CreateFixture()
    {
        const int signatureLength = 101;
        using var buffer = new MemoryStream(701);
        using var writer = new BinaryWriter(buffer);
        byte[] signature = Encoding.ASCII.GetBytes("+ The CAM: OpenGL stream file (version 2.00)");
        writer.Write(signature);
        writer.Write(new byte[signatureLength - signature.Length]);
        writer.Write(2);

        WriteDoubles(writer, 6, 1, 2, 3, 6, 9, 14); // Bounding box.
        writer.Write(new byte[16]);
        // Rz(+90°) and translation, stored by columns.
        WriteDoubles(writer, 7, 0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 20, -30, 50, 1);

        writer.Write((byte)4); // Color.
        writer.Write(0.25f);
        writer.Write(0.75f);
        writer.Write(0.5f);
        writer.Write((byte)0); // Begin triangles.
        writer.Write(4);
        (float X, float Y, float Z)[] points = [(1, 2, 3), (6, 2, 3), (1, 9, 3), (1, 2, 14)];
        int[] vertexIndices = [0, 2, 1, 0, 1, 3, 0, 3, 2, 1, 2, 3];
        foreach (int index in vertexIndices)
        {
            var point = points[index];
            writer.Write((byte)3);
            writer.Write(point.X);
            writer.Write(point.Y);
            writer.Write(point.Z);
        }
        writer.Write((byte)1); // End triangles.

        WriteDoubles(writer, 8, 1, 2, 3, 1, 0, 0); // Point.
        WriteDoubles(writer, 9, 1, 2, 3, 1, 2, 14, 0, 1, 0); // Line.
        WriteDoubles(writer, 10, 1, 2, 3, 0, 0, 1, 5, 6, 2, 3, 1, 7, 3); // Arc.
        return buffer.ToArray();
    }

    private static void WriteDoubles(BinaryWriter writer, byte opcode, params double[] values)
    {
        writer.Write(opcode);
        foreach (double value in values)
            writer.Write(value);
    }
}
