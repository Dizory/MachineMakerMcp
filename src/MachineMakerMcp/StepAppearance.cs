using System.Numerics;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record StepMaterial(ulong BodyId, string? Name, double? DensityGcm3, int FirstTriangle, int TriangleCount);
internal sealed record StepAppearance(int ColoredTriangles, int DistinctColors, StepMaterial[] Materials)
{
    internal void Validate()
    {
        if (ColoredTriangles is < 0 or > 300000 || DistinctColors < 0 || DistinctColors > ColoredTriangles ||
            (ColoredTriangles == 0) != (DistinctColors == 0) || Materials is not { Length: <= 4096 })
            throw new McpException("STEP_APPEARANCE");
        int end = 0;
        foreach (var m in Materials)
        {
            if (m == null || m.BodyId == 0 || m.Name is { Length: > 1024 } ||
                m.Name == null && m.DensityGcm3 == null || m.DensityGcm3 is <= 0 ||
                m.FirstTriangle < end || m.TriangleCount is < 1 or > 300000 ||
                m.FirstTriangle > 300000 - m.TriangleCount)
                throw new McpException("STEP_APPEARANCE");
            end = m.FirstTriangle + m.TriangleCount;
        }
    }
}

// Source entity numbers are local to one exchange. A mapped instance may
// share the BREP but have a different product-level material.
internal sealed class StepStyles
{
    private sealed record SourceMaterial(ulong Definition, ulong[] Items, string? Name, double? DensityGcm3);
    private sealed record Palette(Dictionary<ulong, float[]> Colors, SourceMaterial[] Materials);
    private readonly Dictionary<ulong, Vector3> colors = [];
    private readonly Dictionary<(ulong Definition, ulong Body), SourceMaterial> materials = [];

    internal static StepStyles Read(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length is < 2 or > 16 * 1024 * 1024) throw new InvalidDataException();
        var palette = JsonSerializer.Deserialize<Palette>(reader.ReadBytes(length), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();
        var styles = new StepStyles();
        foreach (var (id, value) in palette.Colors)
        {
            if (value is not { Length: 3 } || value.Any(c => !float.IsFinite(c) || c is < 0 or > 1))
                throw new InvalidDataException();
            styles.colors.Add(id, new Vector3(value[0],value[1],value[2]));
        }
        foreach (var material in palette.Materials)
        {
            if (material.Name == null && material.DensityGcm3 == null) continue;
            if (material.Items.Length == 0 && material.Definition != 0)
                styles.materials.TryAdd((material.Definition, 0), material);
            foreach (ulong item in material.Items)
                styles.materials.TryAdd((material.Definition, item), material);
        }
        return styles;
    }

    internal sealed class Model(StepStyles styles, int size)
    {
        private readonly HashSet<Vector3> palette = [];
        private readonly List<StepMaterial> assigned = [];
        private int painted;
        private ulong lastBody;
        internal Vector3[]? Colors { get; private set; }

        internal void Add(int index, ulong face, ulong body, ulong definition)
        {
            if (styles.colors.TryGetValue(face, out var color) || styles.colors.TryGetValue(body, out color))
            {
                if (Colors == null)
                {
                    Colors = new Vector3[size];
                    Array.Fill(Colors, Vector3.One);
                }
                Colors[index] = color;
                palette.Add(color);
                painted++;
            }
            if (body == lastBody) return;
            CloseBody(index);
            lastBody = body;
            if (styles.materials.TryGetValue((definition,body), out var m) ||
                styles.materials.TryGetValue((0,body), out m) ||
                definition != 0 && styles.materials.TryGetValue((definition,0), out m))
            {
                if (assigned.Count >= 4096) throw new McpException("STEP_APPEARANCE");
                assigned.Add(new(body, m.Name, m.DensityGcm3, index, 0));
            }
        }

        internal void CloseBody(int end)
        {
            if (assigned.Count == 0 || assigned[^1].BodyId != lastBody) return;
            var m = assigned[^1];
            assigned[^1] = m with { TriangleCount = end - m.FirstTriangle };
        }

        internal StepAppearance? Finish()
        {
            CloseBody(size);
            if (painted == 0 && assigned.Count == 0) return null;
            var result = new StepAppearance(painted, palette.Count, assigned.ToArray());
            result.Validate();
            return result;
        }
    }
}
