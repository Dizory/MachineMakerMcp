using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissEditorImages
{
    private const byte Normal = 2, Vertex = 3, Color = 4, ShadeWireMode = 5, Box = 6, Matrix = 7;
    private const int HeaderSize = 105, BoxSize = 65, MatrixSize = 129, VectorSize = 13;
    private static readonly double[] Identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];

    private sealed record Image(byte[] Bytes, int MatrixOffset, OsdExchange.Summary Summary, double[] Placement);

    internal static async Task<JsonObject> Bind(KinematicTree source, KinematicTree page, string address,
        StepImageDirectory folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var original = KinematicPoses.Solve(source, null).ToDictionary(p => p.Node.Id);
        var target = KinematicPoses.Solve(page, null).ToDictionary(p => p.Node.Id);
        var selected = source.Nodes.SingleOrDefault(n => n.Address == address);
        if (selected == null || !target.ContainsKey("AxisB") || !target.ContainsKey("AxisX1"))
            throw new McpException("SWISS_EDITOR_IMAGE_AXES: " + address);
        var normalization = KinematicPoses.ImageTransforms(source);
        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        var groups = new Dictionary<string, List<KinematicPoses.Pose>>(StringComparer.Ordinal);
        foreach (var node in source.Nodes)
        {
            string owner = node.Id switch
            {
                "Base" => "Schema",
                _ when node.Id == selected.Id => "AxisB",
                _ when target.ContainsKey(node.Id) => node.Id,
                _ => assignments[node.Parent!]
            };
            assignments.Add(node.Id, owner);
            if (node.Image is null) continue;
            if (!groups.TryGetValue(owner, out var group)) groups.Add(owner, group = []);
            group.Add(original[node.Id]);
        }
        groups.TryAdd("AxisX1", []);

        var bindings = new JsonObject();
        foreach (var (owner, group) in groups)
        {
            var inverse = MillingGeometryKinematics.Inverse(target[owner].World);
            var geometry = new List<Image>();
            Image? metadata = null;
            int combinedSize = HeaderSize + BoxSize + MatrixSize;
            foreach (var pose in group)
            {
                var node = pose.Node;
                var image = node.Image!;
                var bytes = await OsdTools.Snapshot(image.Path, image.Sha256, token);
                bytes = EnsureMatrix(bytes, token);
                var summary = OsdExchange.Read(bytes, token, out int offset);
                if (summary.metadataOnly && !image.AllowEmptyAxis)
                    throw new McpException("OSD_NO_PRIMITIVES: " + node.Id);
                var frame = pose.World;
                if (normalization.TryGetValue(node.Id, out var normalized))
                    frame = KinematicPoses.Multiply(frame, KinematicPoses.Multiply(KinematicXml.Basis(node), normalized));
                var placement = KinematicPoses.Multiply(inverse, frame);
                var member = new Image(bytes, offset, summary, placement);
                if (summary.metadataOnly)
                {
                    metadata ??= member;
                    continue;
                }

                combinedSize += bytes.Length - offset - MatrixSize + 2 * VectorSize;
                if (geometry.Count > 0 && combinedSize > MillingInventory.ImageLimit)
                    throw new McpException("SWISS_EDITOR_IMAGE_SIZE");
                geometry.Add(member);
            }

            byte[] placed = geometry.Count switch
            {
                0 when metadata != null => Place(metadata, token),
                0 => Empty(),
                1 => Place(geometry[0], token),
                _ => Combine(geometry, combinedSize, token)
            };
            string file = address + "-" + owner + ".osd";
            string sha256 = OsdTools.Hash(placed);
            folder.Write(file, placed, sha256);
            bindings.Add(owner, JsonSerializer.SerializeToNode(new
            {
                path = Path.Combine(folder.Path, file), sha256, allowEmptyAxis = geometry.Count == 0
            }));
        }
        return bindings;
    }

    private static byte[] Place(Image image, CancellationToken token) =>
        OsdRigid.Apply(image.Bytes, image.Placement, token);

    private static byte[] EnsureMatrix(byte[] bytes, CancellationToken token)
    {
        _ = MachineTools.IsMetadataOnly(bytes, token: token);
        int start = bytes[HeaderSize] == Box ? MachineTools.NextRecord(bytes, HeaderSize) : HeaderSize;
        if (start < bytes.Length && bytes[start] == Matrix) return bytes;

        using var buffer = new MemoryStream(bytes.Length + MatrixSize);
        using var writer = new BinaryWriter(buffer);
        writer.Write(bytes.AsSpan(0, start));
        WriteIdentity(writer);
        writer.Write(bytes.AsSpan(start));
        return buffer.ToArray();
    }

    private static byte[] Empty()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        WriteHeaderAndBox(writer);
        WriteIdentity(writer);
        writer.Write(new byte[] { ShadeWireMode, 1, ShadeWireMode, 0 });
        return buffer.ToArray();
    }

    private static byte[] Combine(List<Image> images, int size, CancellationToken token)
    {
        using var buffer = new MemoryStream(size);
        using var writer = new BinaryWriter(buffer);
        WriteHeaderAndBox(writer);
        WriteIdentity(writer);
        double[] min = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity];
        double[] max = [double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        Span<double> snap = stackalloc double[13];
        foreach (var image in images)
        {
            var matrix = KinematicPoses.Multiply(image.Placement, image.Summary.matrixRowMajor);
            if (!AssemblyTools.IsRigid(matrix)) throw new McpException("SWISS_EDITOR_IMAGE_MATRIX");

            // A stream starts with the default GL color and normal. Re-establish them
            // before appending each independent command sequence.
            writer.Write(Color);
            for (int i = 0; i < 3; i++) writer.Write(1f);
            writer.Write(Normal);
            for (int i = 0; i < 3; i++) writer.Write(FiniteFloat(matrix[4 * i + 2], position: false));

            var bytes = image.Bytes;
            for (int start = MachineTools.NextRecord(bytes, image.MatrixOffset); start < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                int end = MachineTools.NextRecord(bytes, start);
                byte opcode = bytes[start];
                var payload = bytes.AsSpan(start + 1, end - start - 1);
                writer.Write(opcode);
                if (opcode is Vertex or Normal)
                {
                    bool position = opcode == Vertex;
                    double x = BinaryPrimitives.ReadSingleLittleEndian(payload);
                    double y = BinaryPrimitives.ReadSingleLittleEndian(payload[4..]);
                    double z = BinaryPrimitives.ReadSingleLittleEndian(payload[8..]);
                    for (int i = 0; i < 3; i++)
                    {
                        int row = 4 * i;
                        float value = FiniteFloat(matrix[row] * x + matrix[row + 1] * y + matrix[row + 2] * z +
                            (position ? matrix[row + 3] : 0), position);
                        writer.Write(value);
                        if (!position) continue;
                        min[i] = Math.Min(min[i], value);
                        max[i] = Math.Max(max[i], value);
                    }
                }
                else if (opcode is 8 or 9 or 10)
                {
                    OsdSnapRecord.Project(opcode, payload, matrix, snap);
                    for (int i = 0; i < payload.Length / sizeof(double); i++) writer.Write(snap[i]);
                }
                else writer.Write(payload);
                start = end;
            }
        }

        buffer.Position = HeaderSize + 1;
        foreach (double value in min.Concat(max)) writer.Write(double.IsFinite(value) ? value : 0);
        var result = buffer.ToArray();
        _ = OsdExchange.Read(result, token, out _);
        return result;
    }

    private static float FiniteFloat(double value, bool position)
    {
        float result = (float)value;
        if (!float.IsFinite(result) || position && Math.Abs(result - value) > 0.001)
            throw new McpException("SWISS_EDITOR_IMAGE_PRECISION");
        return result;
    }

    private static void WriteHeaderAndBox(BinaryWriter writer)
    {
        ReadOnlySpan<byte> title = "+ The CAM: OpenGL stream file (version 2.00)"u8;
        writer.Write(title);
        writer.Write(new byte[101 - title.Length]);
        writer.Write(2);
        writer.Write(Box);
        writer.Write(new byte[64]);
    }

    private static void WriteIdentity(BinaryWriter writer)
    {
        writer.Write(Matrix);
        foreach (double value in Identity) writer.Write(value);
    }
}
