using System.ComponentModel;
using System.Runtime.Serialization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_native_delta_robot", ReadOnly = true, Idempotent = true),
     Description("Построить нативный механизм Delta с 1–5 приводными рычагами и осью вращения платформы. " +
        "Передайте archiveArguments в create_mmm_mechanism или create_mma_project.")]
    public static string GenerateNativeDeltaRobot(string name, KinematicDeltaGeometry geometry,
        [Description("Межосевое расстояние между тягами каждой пары в мм.")] double rodSpacingMm,
        [Description("Локальные OSD в формате image: base, upperArm, lowerArm, rod1, rod2, traveler, rotaryPlatform.")] JsonElement? images = null,
        CancellationToken cancellationToken = default,
        [Description("Число рычагов в штатном редакторе. От 1 до 5, по умолчанию 3.")] int armCount = 3)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (geometry == null || geometry.BaseOriginMm?.Any(value => value != 0) == true ||
            geometry.BaseRotationDeg?.Any(value => value != 0) == true)
            throw new McpException("MMM_DELTA_STRUCTURE: place the mechanism in an MMA assembly using placement.");
        if (!float.IsFinite((float)rodSpacingMm) || rodSpacingMm < 0)
            throw new McpException("MMM_DELTA_STRUCTURE: rodSpacingMm must be nonnegative.");
        if (armCount is < 1 or > 5 || geometry.MinAnglesDeg?.Length != armCount || geometry.MaxAnglesDeg?.Length != armCount ||
            Enumerable.Range(0, armCount).Any(i => !float.IsFinite((float)geometry.MinAnglesDeg[i]) ||
                !float.IsFinite((float)geometry.MaxAnglesDeg[i]) || geometry.MinAnglesDeg[i] > 0 || geometry.MaxAnglesDeg[i] < 0) ||
            new[] { geometry.BaseRadiusMm, geometry.PlatformRadiusMm, geometry.UpperArmMm, geometry.RodMm }.Any(v => v <= 0 || !float.IsFinite((float)v)))
            throw new McpException("MMM_DELTA_STRUCTURE: expected one angle range containing zero per arm and positive finite dimensions.");
        double radialOffset = geometry.PlatformRadiusMm - geometry.BaseRadiusMm - geometry.UpperArmMm;
        double vertical = -Math.Sqrt((geometry.RodMm - Math.Abs(radialOffset)) * (geometry.RodMm + Math.Abs(radialOffset)));
        if (!(vertical < -1e-3) || geometry.RodMm <= .01)
            throw new McpException("MMM_DELTA_STRUCTURE: horizontal arms must give a closed negative design pose at zero.");
        double[] center = [0, 0, vertical];
        var design = new { status = "closed", centerMm = center, anglesDeg = new double[armCount] };
        var models = images.HasValue ? KinematicTree.Fields(images.Value, "images",
            "base", "upperArm", "lowerArm", "rod1", "rod2", "traveler", "rotaryPlatform") : null;
        var nodes = new List<Dictionary<string, object?>>();
        Add("Base", "base", null, [0, 0, 0], "base");
        for (int i = 1; i <= armCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (sin, cos) = Math.SinCos((i - 1) * 2 * Math.PI / armCount);
            double[] InArm(double radial, double tangential, double z = 0) => [radial * cos - tangential * sin, radial * sin + tangential * cos, z];
            string upper = $"J{i}_UpperArm", lower = $"J{i}_LowerArm";
            double[] tangent = InArm(0, 1);
            Add(upper, "rotary", "Base", InArm(geometry.BaseRadiusMm, 0), i == 1 ? "upperArm" : null,
                tangent, "A" + i, geometry.MinAnglesDeg[i - 1], geometry.MaxAnglesDeg[i - 1]);
            Add(lower, "rotary", upper, InArm(geometry.UpperArmMm, 0), i == 1 ? "lowerArm" : null,
                tangent, "Aux" + i, -180, 180);
            if (i == 1) Add("J1_AttachPoint", "fixed", lower, InArm(radialOffset, 0, center[2]));
            var rodRotation = new double[] { 0, Math.Atan2(-center[2], radialOffset) * 180 / Math.PI, (i - 1) * 360.0 / armCount };
            Add($"J{i}_LowerArm1", "fixed", upper, InArm(geometry.UpperArmMm, rodSpacingMm / 2), i == 1 ? "rod1" : null,
                rotation: rodRotation);
            Add($"J{i}_LowerArm2", "fixed", upper, InArm(geometry.UpperArmMm, -rodSpacingMm / 2), i == 1 ? "rod2" : null,
                rotation: rodRotation);
        }
        Add("Traveler", "fixed", "Base", center, "traveler");
        Add("R_Axis", "rotary", "Traveler", [0, 0, 0], "rotaryPlatform", [0, 0, 1], "A" + (armCount + 1), -180, 180);
        Add("TCP", "tool", "R_Axis", [0, 0, 0])["number"] = 1;

        var definition = JsonSerializer.SerializeToElement(new { name, group = "Robot", robotClass = "Delta",
            deltaRodSpacingMm = rodSpacingMm, deltaArmCount = armCount, nodes });
        _ = KinematicTree.ForPreview(ArchiveGraph.SchemeInput(definition, out _));
        return JsonSerializer.Serialize(new
        {
            schema = "mm.delta-robot-archive/1", mechanismType = "Delta", design,
            archiveArguments = new { definition, includeScheme = true }, editorVerified = false
        });

        Dictionary<string, object?> Add(string id, string kind, string? parent, double[] origin, string? model = null,
            double[]? direction = null, string? address = null, double min = 0, double max = 0, double[]? rotation = null)
        {
            var node = new Dictionary<string, object?> { ["id"] = id, ["kind"] = kind };
            if (parent != null) { node["parent"] = parent; node["origin"] = origin; }
            if (rotation != null) node["rotation"] = rotation;
            if (address != null)
            {
                node["direction"] = direction;
                node["address"] = address;
                node["min"] = min;
                node["max"] = max;
            }
            if (model != null && models != null && models[model].ValueKind != JsonValueKind.Undefined)
            {
                var image = models[model];
                if (image.ValueKind == JsonValueKind.Object && image.TryGetProperty("frame", out var frame) &&
                    (frame.ValueKind != JsonValueKind.String || frame.GetString() != "local"))
                    throw new McpException("MMM_DELTA_STRUCTURE: prototype images require frame=local.");
                node["image"] = image;
            }
            nodes.Add(node);
            return node;
        }
    }
}

internal static partial class ArchiveGraph
{
    internal static bool IsDeltaRobotArchiveDefinition(JsonElement definition) =>
        definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("robotClass", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() == "Delta";

    internal static bool HasDeltaNativeFrames(JsonElement definition) =>
        definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("deltaNativeFrames", out _);

    internal static KinematicDeltaGeometry DeltaArchiveGeometry(KinematicTree tree)
    {
        var first = tree.Nodes.Single(node => node.Id == "J1_UpperArm");
        var lower = tree.Nodes.Single(node => node.Id == "J1_LowerArm");
        var attach = tree.Nodes.Single(node => node.Id == "J1_AttachPoint");
        var arms = Enumerable.Range(1, 3).Select(i => tree.Nodes.Single(node => node.Id == $"J{i}_UpperArm")).ToArray();
        double Norm(double[] point) => double.Hypot(double.Hypot(point[0], point[1]), point[2]);
        return new(Norm(first.Origin), first.Origin[0] + lower.Origin[0] + attach.Origin[0], Norm(lower.Origin),
            Norm(attach.Origin), arms.Select(node => node.Min).ToArray(), arms.Select(node => node.Max).ToArray());
    }

    internal static object? DeltaArchiveSolverArguments(KinematicTree tree, JsonElement? definition = null) =>
        (!definition.HasValue || !HasDeltaNativeFrames(definition.Value)) &&
        tree.Nodes.Count(node => node.Id.EndsWith("_UpperArm", StringComparison.Ordinal)) == 3 &&
        tree.Nodes.Where(node => node.Id.EndsWith("_UpperArm", StringComparison.Ordinal)).All(node => node.Max - node.Min < 360)
            ? new { geometry = DeltaArchiveGeometry(tree), platformBranch = "negative" } : null;

    private static ArchivedDelta NewDeltaRobot(KinematicTree tree, KinematicNode[] parts, JsonElement definition)
    {
        int armCount = 3;
        if (definition.TryGetProperty("deltaArmCount", out var count) &&
            (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out armCount) || armCount is < 1 or > 5))
            throw new McpException("MMM_DELTA_STRUCTURE: deltaArmCount must be between 1 and 5.");
        if (!definition.TryGetProperty("deltaRodSpacingMm", out var spacing) || spacing.ValueKind != JsonValueKind.Number ||
            !spacing.TryGetDouble(out double width) || !float.IsFinite((float)width) || width < 0)
            throw new McpException("MMM_DELTA_STRUCTURE: deltaRodSpacingMm");
        var nodes = parts.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Dictionary<string, double[]>? nativeFrames = null;
        if (definition.TryGetProperty("deltaNativeFrames", out var frames))
        {
            var fields = KinematicTree.Fields(frames, "deltaNativeFrames", [..nodes.Keys, "Flange"]);
            nativeFrames = new(StringComparer.Ordinal);
            foreach (var (key, value) in fields)
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16 ||
                    value.EnumerateArray().Any(coefficient => coefficient.ValueKind != JsonValueKind.Number ||
                        !coefficient.TryGetDouble(out double component) || !float.IsFinite((float)component)))
                    throw new McpException("MMM_DELTA_STRUCTURE: deltaNativeFrames." + key);
                var matrix = value.Deserialize<double[]>()!;
                if (!AssemblyTools.IsRigid(matrix)) throw new McpException("MMM_DELTA_STRUCTURE: deltaNativeFrames." + key);
                nativeFrames.Add(key, matrix);
            }
        }
        int holders = tree.Nodes.Length - parts.Length;
        if (parts.Length != armCount * 4 + 4 || holders > 1 || holders == 0 && nativeFrames == null)
            throw new McpException("MMM_DELTA_STRUCTURE: use archiveArguments from generate_native_delta_robot.");
        Require("Base", null, "base");
        for (int i = 1; i <= armCount; i++)
        {
            string upper = $"J{i}_UpperArm", lower = $"J{i}_LowerArm";
            Require(upper, "Base", "rotary", "A" + i);
            Require(lower, upper, "rotary", "Aux" + i);
            Require($"J{i}_LowerArm1", upper, "fixed");
            Require($"J{i}_LowerArm2", upper, "fixed");
        }
        Require("J1_AttachPoint", "J1_LowerArm", "fixed");
        Require("Traveler", "Base", "fixed");
        Require("R_Axis", "Traveler", "rotary", "A" + (armCount + 1));
        if (holders == 1 && tree.Nodes.Single(node => node.Kind is "tool" or "workpiece") is not { Id: "TCP", Kind: "tool", Parent: "R_Axis" })
            throw new McpException("MMM_DELTA_STRUCTURE: TCP");
        return new() { Name = tree.Name, Brand = "Generic", LowerArmWidth = width, ArmsCount = armCount, ImportedFrames = nativeFrames };

        void Require(string id, string? parent, string kind, string? address = null)
        {
            if (!nodes.TryGetValue(id, out var node) || node.Parent != parent || node.Kind != kind || node.Address != address ||
                node.Drive != null || nativeFrames == null && (node.Design != 0 || node.Scale != 1 ||
                    id.StartsWith('J') && !id.StartsWith("J1_", StringComparison.Ordinal) && node.Image != null) ||
                nativeFrames != null && (node.IsMotion && !node.Direction.SequenceEqual(new double[] { 0, 0, 1 }) ||
                    node.Image is { Frame: not "local" }))
                throw new McpException("MMM_DELTA_STRUCTURE: " + id);
        }
    }

    private static void CompleteDeltaRobot(ArchivedDelta delta, KinematicTree tree, Dictionary<string, Part> nodes)
    {
        foreach (var node in tree.Nodes.Where(node => node.Parent != null && nodes.ContainsKey(node.Id)))
        {
            EmbedRobotParentFrame(nodes[node.Id]);
        }
        delta.UpperArm = nodes["J1_UpperArm"];
        delta.LowerArm = nodes["J1_LowerArm"];
        delta.AttachPoint = nodes["J1_AttachPoint"];
        delta.Rod1 = nodes["J1_LowerArm1"];
        delta.Rod2 = nodes["J1_LowerArm2"];
        delta.Traveler = nodes["Traveler"];
        delta.RAxis = nodes["R_Axis"];
        foreach (var prototype in new[] { delta.UpperArm, delta.LowerArm, delta.Rod1, delta.Rod2 })
            prototype.Parameters[PartKey.IsClonable] = new("True");
        delta.LowerArm.Parameters[PartKey.IsVisModelNotNecessary] = new("True");
        delta.AttachPoint.Parameters[PartKey.IsDeltaAttachPoint] = new("True");
        delta.AttachPoint.Parameters[PartKey.IsVisModelNotNecessary] = new("True");
        for (int i = 1; i <= delta.ArmsCount; i++)
        {
            var upper = nodes[$"J{i}_UpperArm"];
            var lower = nodes[$"J{i}_LowerArm"];
            upper.AxisParameters!.Id = i;
            lower.AxisParameters = upper.AxisParameters;
            if (delta.ImportedFrames != null)
                ((Movement)lower.ConnectionPlaces[0].Connection!).IsInverted = tree.Nodes.Single(node => node.Id == lower.Name).Scale < 0;
            delta.JointsDirections.Remove(lower);
            if (i == 1) continue;
            var azimuth = tree.Nodes.Single(node => node.Id == upper.Name).Origin;
            var phi = Math.Atan2(azimuth[1], azimuth[0]);
            var (sin, cos) = Math.SinCos(phi);
            double[] around = [cos, -sin, 0, 0, sin, cos, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            Clone(delta.UpperArm, upper, KinematicPoses.Multiply(around, delta.UpperArm.Location.Values));
            Clone(delta.LowerArm, lower, delta.LowerArm.Location.Values);
            Clone(delta.Rod1, nodes[$"J{i}_LowerArm1"], delta.Rod1.Location.Values);
            Clone(delta.Rod2, nodes[$"J{i}_LowerArm2"], delta.Rod2.Location.Values);
        }
        if (delta.ImportedFrames is { } nativeFrames)
            foreach (var (id, part) in nodes) part.Location = new(nativeFrames[id]);
        delta.RAxis.AxisParameters!.Id = delta.ArmsCount + 1;
        delta.RAxis.ConnectionPlaces.Insert(1, new(delta.RAxis, "Flange")
        {
            Location = new(delta.ImportedFrames?.GetValueOrDefault("Flange") ?? Identity())
        });

        void Clone(Part prototype, Part clone, double[] location)
        {
            clone.Location = new(location);
            clone.Parameters[PartKey.IsClonable] = new("True");
            if (delta.ImportedFrames == null)
            {
                var image = prototype.VisualModel;
                clone.VisualModel = new Image
                {
                    Location = new(image.Location.Values), FileName = image.FileName, CHFileName = image.CHFileName,
                    SkinColor = image.SkinColor, m_Visibility = image.m_Visibility, m_Transparence = image.m_Transparence, ClickThrough = image.ClickThrough
                };
            }
            if (!delta.m_ClonedNodes.TryGetValue(prototype, out var clones)) delta.m_ClonedNodes[prototype] = clones = [];
            clones.Add(clone);
            delta.Nodes.Remove(clone);
        }
    }

    [DataContract(Name = "ParallelRobot", Namespace = Mechanisms, IsReference = true)]
    private abstract class ArchivedParallelRobot : Robot;

    [DataContract(Name = "Delta", Namespace = Mechanisms, IsReference = true)]
    private sealed class ArchivedDelta : ArchivedParallelRobot
    {
        internal Dictionary<string, double[]>? ImportedFrames;
        [DataMember(Name = "_armPrototype_UpperArm")] public Part UpperArm = null!;
        [DataMember(Name = "_armPrototype_LowerArm")] public Part LowerArm = null!;
        [DataMember(Name = "_armPrototype_AttachPoint")] public Part AttachPoint = null!;
        [DataMember(Name = "_armPrototype_Rod1")] public Part Rod1 = null!;
        [DataMember(Name = "_armPrototype_Rod2")] public Part Rod2 = null!;
        [DataMember(Name = "_traveler")] public Part Traveler = null!;
        [DataMember(Name = "_rAxis")] public Part RAxis = null!;
        [DataMember(Name = "_armsCount")] public int ArmsCount = 3;
        [DataMember] public double LowerArmWidth;
    }
}
