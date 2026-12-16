using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record StepMaterial(ulong BodyId, string? Name, double? DensityGcm3, int FirstTriangle, int TriangleCount);
internal sealed record StepTransparency(double Transparency, int FirstTriangle, int TriangleCount);
internal sealed record StepAppearance(int ColoredTriangles, int DistinctColors, StepMaterial[] Materials,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StepTransparency[]? Transparency = null)
{
    internal void Validate()
    {
        if (ColoredTriangles is < 0 or > StepWorker.TriangleLimit || DistinctColors < 0 || DistinctColors > ColoredTriangles ||
            (ColoredTriangles == 0) != (DistinctColors == 0) || Materials is not { Length: <= 4096 })
            throw new McpException("STEP_APPEARANCE");
        int end = 0;
        if (Transparency is { Length: > StepWorker.TriangleLimit }) throw new McpException("STEP_APPEARANCE");
        foreach (var run in Transparency ?? [])
        {
            if (run == null || !double.IsFinite(run.Transparency) || run.Transparency is < 0 or > 1 ||
                run.FirstTriangle < end || run.TriangleCount is < 1 or > StepWorker.TriangleLimit ||
                run.FirstTriangle > StepWorker.TriangleLimit - run.TriangleCount)
                throw new McpException("STEP_APPEARANCE");
            end = run.FirstTriangle + run.TriangleCount;
        }
        end = 0;
        foreach (var m in Materials)
        {
            if (m == null || m.BodyId == 0 || m.Name is { Length: > 1024 } ||
                m.Name == null && m.DensityGcm3 == null || m.DensityGcm3 is { } density && (!double.IsFinite(density) || density <= 0) ||
                m.FirstTriangle < end || m.TriangleCount is < 1 or > StepWorker.TriangleLimit ||
                m.FirstTriangle > StepWorker.TriangleLimit - m.TriangleCount)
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
    private sealed record Surface(float[]? Color, double? Transparency);
    private sealed record Palette(Dictionary<ulong, float[]> Colors, SourceMaterial[] Materials,
        Dictionary<ulong, double>? Transparencies, Dictionary<ulong, Dictionary<ulong, Surface>>? Occurrences);
    private readonly Dictionary<ulong, Vector3> colors = [];
    private readonly Dictionary<(ulong Definition, ulong Body), SourceMaterial> materials = [];
    private readonly Dictionary<ulong, double> transparencies = [];
    private readonly Dictionary<ulong, Dictionary<ulong, (Vector3? Color, double? Transparency)>> occurrences = [];

    private static Vector3 Rgb(float[] value)
    {
        if (value is not { Length: 3 } || value.Any(c => !float.IsFinite(c) || c is < 0 or > 1))
            throw new InvalidDataException();
        return new Vector3(value[0], value[1], value[2]);
    }

    private static double TransparencyValue(double value) =>
        double.IsFinite(value) && value is >= 0 and <= 1 ? value : throw new InvalidDataException();

    internal static StepStyles Read(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length is < 2 or > 16 * 1024 * 1024) throw new InvalidDataException();
        var palette = JsonSerializer.Deserialize<Palette>(reader.ReadBytes(length), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();
        var styles = new StepStyles();
        foreach (var (id, value) in palette.Colors)
            styles.colors.Add(id, Rgb(value));
        foreach (var (id, value) in palette.Transparencies ?? [])
            styles.transparencies.Add(id, TransparencyValue(value));
        foreach (var (scope, surfaces) in palette.Occurrences ?? [])
            styles.occurrences.Add(scope, surfaces.ToDictionary(entry => entry.Key, entry =>
                ((Vector3?)(entry.Value.Color is { } color ? Rgb(color) : null),
                 (double?)(entry.Value.Transparency is { } transparency ? TransparencyValue(transparency) : null))));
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

    internal sealed class Model(StepStyles styles, int size, ulong[]? scopes = null)
    {
        private readonly HashSet<Vector3> palette = [];
        private readonly List<StepMaterial> assigned = [];
        private int painted;
        private (ulong Body, ulong Definition) last;
        private int activeMaterial = -1;
        private readonly List<StepTransparency> transparencyRuns = [];
        private readonly ulong[] orderedScopes = scopes?.Reverse().ToArray() ?? [];
        internal Vector3[]? Colors { get; private set; }

        internal void Add(int index, ulong face, ulong body, ulong definition)
        {
            Vector3? color = null;
            double? transparency = null;
            foreach (ulong scope in orderedScopes)
                if (styles.occurrences.TryGetValue(scope, out var overrides) && overrides.TryGetValue(face, out var surface))
                {
                    color ??= surface.Color;
                    transparency ??= surface.Transparency;
                }
            ApplyGlobal(face);
            foreach (ulong scope in orderedScopes)
            {
                if (styles.occurrences.TryGetValue(scope, out var overrides))
                {
                    ApplyScoped(overrides, body);
                    ApplyScoped(overrides, scope);
                }
                ApplyGlobal(scope);

                void ApplyScoped(Dictionary<ulong, (Vector3? Color, double? Transparency)> entries, ulong item)
                {
                    if (!entries.TryGetValue(item, out var surface)) return;
                    color ??= surface.Color;
                    transparency ??= surface.Transparency;
                }
            }
            ApplyGlobal(body);
            ApplyGlobal(definition);

            if (color is { } rgb)
            {
                if (Colors == null)
                {
                    Colors = new Vector3[size];
                    Array.Fill(Colors, Vector3.One);
                }
                Colors[index] = rgb;
                palette.Add(rgb);
                painted++;
            }
            if (transparency is { } value)
            {
                if (transparencyRuns.Count != 0 && transparencyRuns[^1] is var prior &&
                    prior.FirstTriangle + prior.TriangleCount == index && prior.Transparency == value)
                    transparencyRuns[^1] = prior with { TriangleCount = prior.TriangleCount + 1 };
                else transparencyRuns.Add(new(value, index, 1));
            }

            if (last == (body, definition)) return;
            CloseBody(index);
            last = (body, definition);
            SourceMaterial? m = null;
            foreach (ulong scope in orderedScopes)
                if (styles.materials.TryGetValue((definition, scope), out m) ||
                    styles.materials.TryGetValue((0, scope), out m))
                    break;
            if (m == null && !styles.materials.TryGetValue((definition, body), out m) &&
                !styles.materials.TryGetValue((0, body), out m) && definition != 0)
                styles.materials.TryGetValue((definition, 0), out m);
            if (m != null)
            {
                if (assigned.Count >= 4096) throw new McpException("STEP_APPEARANCE");
                activeMaterial = assigned.Count;
                assigned.Add(new(body, m.Name, m.DensityGcm3, index, 0));
            }

            void ApplyGlobal(ulong id)
            {
                if (color == null && styles.colors.TryGetValue(id, out var rgb)) color = rgb;
                if (transparency == null && styles.transparencies.TryGetValue(id, out var value)) transparency = value;
            }
        }

        private void CloseBody(int end)
        {
            if (activeMaterial < 0) return;
            var m = assigned[activeMaterial];
            assigned[activeMaterial] = m with { TriangleCount = end - m.FirstTriangle };
            activeMaterial = -1;
        }

        internal StepAppearance? Finish()
        {
            CloseBody(size);
            if (painted == 0 && assigned.Count == 0 && transparencyRuns.Count == 0) return null;
            var result = new StepAppearance(painted, palette.Count, assigned.ToArray(),
                transparencyRuns.Count == 0 ? null : transparencyRuns.ToArray());
            result.Validate();
            return result;
        }
    }
}
