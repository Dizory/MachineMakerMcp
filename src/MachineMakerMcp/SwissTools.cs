using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static partial class SwissTools
{
    private sealed record Setup(double InitialDeg, double DesignDeg, double[] CenterInX1Mm, double ThicknessMm,
        JsonElement HolderPositionsMm = default);
    internal sealed record HolderPositions(double[] Lathe7, double[] Axial11)
    {
        internal static HolderPositions Default => new([1, 2, 3], [1, 2, 3]);
    }

    internal sealed record ManualB(double EffectiveDeg, double[] AxisB, double[] Lathe7, double[] Axial11,
        double[] PredictedCounter11, double[] FixedTransform, double[] RotatingTransform, HolderPositions Holders);
    private sealed record NeutralPoses(string Frame, string Units, Placement[] Placements);
    private sealed record Placement(string NodeId, string Branch, double[] MatrixRowMajor);
    private sealed record AssemblyPose(string Frame, string Units, double[] MatrixRowMajor);
    private sealed record StepBinding(string NodeId, string Branch);
    internal sealed record StepPart(string NodeId, string Model, string Sha256, double[][] Points);
    internal sealed record StepLocalPlan(ManualB Setup, StepLocalPart[] Placements)
    {
        internal double EffectiveDeg => Setup.EffectiveDeg;
    }
    internal sealed record StepLocalPart(string NodeId, string Model, string Sha256, string Branch,
        string ParentId, double[] ParentToX1RowMajor, double[] LocalMatrixRowMajor)
    {
        // Keep the original placed pose for OSD point selection, before conversion to branch-local coordinates.
        internal double[]? OsdToX1 { get; init; }
    }
    internal static readonly JsonSerializerOptions Input = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    [McpServerTool(Name = "preview_swiss_manual_b", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статический расчёт для контрольной схемы Swiss Type A (X2 - Y). №7 закреплён на X1, " +
        "№11 поворачивается вместе с ручной B. Возвращает матрицы 4 × 4 по строкам в X1, в том числе " +
        "прогноз встречного гнезда. Если при записи XML потеряется точность, xmlPrecisionErrors " +
        "перечислит причины. Расчёт поз сохраняет исходные значения. Не создаёт станок и не проверяет движение в CAM.")]
    public static string PreviewSwissManualB(
        [Description("Обязательны initialDeg и designDeg от 0 до 90 градусов, centerInX1Mm — три координаты " +
            "центра B в X1, thicknessMm — положительная толщина осевого блока в мм. " +
            "Необязательный объект holderPositionsMm содержит lathe7 и axial11, по три координаты в мм " +
            "в локальной системе соответствующего блока. Если объект опущен, обе позиции равны [1, 2, 3].")]
        JsonElement setup,
        [Description(BasePoseDescription)]
        JsonElement? basePose = null)
    {
        var result = CalculateManualB(setup);
        var preview = new
        {
            schema = "mm.swiss-manual-b/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            effectiveDeg = result.EffectiveDeg, axisB = result.AxisB, lathe7 = result.Lathe7,
            axial11 = result.Axial11, predictedCounter11 = result.PredictedCounter11,
            fixedTransform = result.FixedTransform, rotatingTransform = result.RotatingTransform,
            camVerified = false, motionChecked = false, chChecked = false
        };
        var precisionErrors = new SwissOsdDraft.XmlParameters(setup).PrecisionErrors(result.Holders).ToArray();
        if (basePose is null && precisionErrors.Length == 0) return JsonSerializer.Serialize(preview);
        var response = JsonSerializer.SerializeToNode(preview)!.AsObject();
        if (precisionErrors.Length != 0)
            response["xmlPrecisionErrors"] = JsonSerializer.SerializeToNode(precisionErrors);
        if (basePose is { } input)
            response["basePose"] = JsonSerializer.SerializeToNode(HeadInBase(result, input), JsonSerializerOptions.Web);
        return response.ToJsonString();
    }

    [McpServerTool(Name = "preview_swiss_placements", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статический расчёт размещений в X1 для Swiss Type A (X2 - Y) с ручной B.")]
    public static string PreviewSwissPlacements(
        [Description("Как в preview_swiss_manual_b. Укажите initialDeg и designDeg от 0 до 90°, " +
            "centerInX1Mm (три координаты) и положительную толщину thicknessMm.")] JsonElement setup,
        [Description("Объект с frame=X1, units=mm и массивом placements из 1–256 поз при равных углах. " +
            "Каждая поза содержит уникальный nodeId, branch (fixed или rotating) и жёсткую матрицу " +
            "matrixRowMajor (16 чисел по строкам). Для каждого угла передавайте исходные позы.")]
        JsonElement neutralPoses)
    {
        var result = CalculateManualB(setup);
        if (neutralPoses.ValueKind != JsonValueKind.Object) throw new McpException("POSE_FORMAT");
        NeutralPoses poses;
        try { poses = neutralPoses.Deserialize<NeutralPoses>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("POSE_FORMAT"); }
        if (poses.Placements.Length is < 1 or > 256 || poses.Placements.Any(pose => pose is null))
            throw new McpException("POSE_FORMAT");
        if (poses.Frame != "X1") throw new McpException("POSE_FRAME");
        if (poses.Units != "mm") throw new McpException("POSE_UNITS");

        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        var placements = new Placement[poses.Placements.Length];
        for (int i = 0; i < placements.Length; i++)
        {
            var pose = poses.Placements[i];
            if (string.IsNullOrWhiteSpace(pose.NodeId) || pose.NodeId.Length > 128 ||
                pose.NodeId.Trim() != pose.NodeId || pose.NodeId.Any(char.IsControl))
                throw new McpException("POSE_SOURCE");
            if (!nodeIds.Add(pose.NodeId)) throw new McpException("POSE_DUPLICATE");
            if (pose.Branch is not ("fixed" or "rotating")) throw new McpException("SWISS_B_BRANCH");
            if (!AssemblyTools.IsRigid(pose.MatrixRowMajor)) throw new McpException("POSE_MATRIX");

            placements[i] = pose.Branch == "rotating"
                ? pose with { MatrixRowMajor = ApplyRotation(result.RotatingTransform, pose.MatrixRowMajor) }
                : pose;
        }

        return JsonSerializer.Serialize(new
        {
            schema = "mm.swiss-placements/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            effectiveDeg = result.EffectiveDeg,
            placements = placements.Select(pose => new
            {
                nodeId = pose.NodeId, branch = pose.Branch, matrixRowMajor = pose.MatrixRowMajor
            }),
            camVerified = false, motionChecked = false, chChecked = false
        });
    }

    internal static string PreviewStep(JsonElement setup, JsonElement assemblyToX1, JsonElement bindings,
        string sourceSha256, string manifestSha256, StepPart[] parts)
    {
        var result = CalculateManualB(setup);
        var (matrix, branches) = ReadStepPlacements(assemblyToX1, bindings, parts);
        double[] rotatingMatrix = branches.ContainsValue("rotating")
            ? ApplyRotation(result.RotatingTransform, matrix)
            : matrix;
        var placements = parts.Select(part =>
        {
            string branch = branches[part.NodeId];
            double[] placedMatrix = branch == "rotating" ? rotatingMatrix : matrix;
            return new
            {
                nodeId = part.NodeId, model = part.Model, sha256 = part.Sha256, branch,
                matrixRowMajor = placedMatrix,
                points = part.Points.Select(point => TransformPoint(placedMatrix, point)).ToArray()
            };
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            schema = "mm.swiss-step-placements/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            sourceSha256, manifestSha256, effectiveDeg = result.EffectiveDeg, placements,
            camVerified = false, motionChecked = false, chChecked = false
        });
    }

    internal static string PreviewFacets(JsonElement setup, JsonElement assemblyToX1, JsonElement bindings,
        string sourceSha256, string manifestSha256, StepPart[] parts, int[][] paths, int triangleCount,
        CancellationToken token)
    {
        var plan = BuildStepLocalPlan(setup, assemblyToX1, bindings, parts);
        var placements = plan.Placements.Select((item, index) =>
        {
            token.ThrowIfCancellationRequested();
            var matrix = ApplyRotation(item.ParentToX1RowMajor, item.LocalMatrixRowMajor);
            return new
            {
                path = paths[index], item.NodeId, item.Model, item.Sha256, item.Branch, item.ParentId,
                item.ParentToX1RowMajor, item.LocalMatrixRowMajor, matrixRowMajor = matrix,
                points = parts[index].Points.Select(point => TransformPoint(matrix, point)).ToArray()
            };
        }).ToArray();

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "mm.swiss-facet-placements/1", template = "Type A (X2 - Y)", frame = "X1", units = "mm",
            sourceSha256, manifestSha256, plan.EffectiveDeg, triangleCount, placements,
            converterRun = false, topologyChecked = false, camVerified = false, motionChecked = false, chChecked = false
        }, JsonSerializerOptions.Web);
        token.ThrowIfCancellationRequested();
        if (bytes.Length > 1024 * 1024) throw new McpException("STEP_RESULT_SIZE");
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    internal static string LocalizeStep(JsonElement setup, JsonElement assemblyToX1, JsonElement bindings,
        string sourceSha256, string manifestSha256, StepPart[] parts)
    {
        var plan = BuildStepLocalPlan(setup, assemblyToX1, bindings, parts);
        return JsonSerializer.Serialize(new
        {
            schema = "mm.swiss-step-local/1", template = "Type A (X2 - Y)", units = "mm",
            sourceSha256, manifestSha256, effectiveDeg = plan.EffectiveDeg,
            placements = plan.Placements.Select(part => new
            {
                nodeId = part.NodeId, model = part.Model, sha256 = part.Sha256, branch = part.Branch,
                parentId = part.ParentId,
                parentToX1RowMajor = part.ParentToX1RowMajor,
                localMatrixRowMajor = part.LocalMatrixRowMajor
            }).ToArray(),
            camVerified = false, motionChecked = false, chChecked = false
        });
    }

    internal static StepLocalPlan BuildStepLocalPlan(JsonElement setup, JsonElement assemblyToX1,
        JsonElement bindings, StepPart[] parts)
    {
        var result = CalculateManualB(setup);
        var (matrix, branches) = ReadStepPlacements(assemblyToX1, bindings, parts);
        double[] rotatingLocal = matrix;
        if (branches.ContainsValue("rotating"))
        {
            rotatingLocal = ToZeroAngleAxisB(result.AxisB, matrix);
            _ = ApplyRotation(result.AxisB, rotatingLocal);
        }

        var placements = parts.Select(part =>
        {
            string branch = branches[part.NodeId];
            bool rotating = branch == "rotating";
            return new StepLocalPart(part.NodeId, part.Model, part.Sha256, branch,
                rotating ? "AxisB" : "AxisX1",
                rotating ? result.AxisB : result.FixedTransform,
                rotating ? rotatingLocal : matrix);
        }).ToArray();

        return new StepLocalPlan(result, placements);
    }

    internal static StepLocalPlan BuildOsdLocalPlan(JsonElement setup, JsonElement assemblyToX1,
        JsonElement bindings, StepPart[] parts, double[][] matrices)
    {
        if (parts.Length != matrices.Length) throw new McpException("POSE_INCOMPLETE");
        var result = CalculateManualB(setup);
        var bindPose = BindOsdPoses(result, assemblyToX1, bindings, parts.Select(part => part.NodeId).ToArray());
        var placements = parts.Select((part, index) =>
        {
            var (branch, neutral, placed) = bindPose(part.NodeId, matrices[index]);
            bool rotating = branch == "rotating";
            var parent = rotating ? result.AxisB : result.FixedTransform;
            var local = rotating ? ToZeroAngleAxisB(parent, neutral) : neutral;
            var reconstructed = ApplyRotation(parent, local);
            if (!AssemblyTools.IsRigid(parent) || !AssemblyTools.IsRigid(local) ||
                !AssemblyTools.IsRigid(reconstructed) ||
                !reconstructed.Zip(placed).All(pair => Math.Abs(pair.First - pair.Second) <=
                    1e-8 + 1e-12 * Math.Max(Math.Abs(pair.First), Math.Abs(pair.Second))))
                throw new McpException("POSE_MATRIX");

            return new StepLocalPart(part.NodeId, part.Model, part.Sha256, branch,
                rotating ? "AxisB" : "AxisX1", parent, local) { OsdToX1 = placed };
        }).ToArray();

        return new StepLocalPlan(result, placements);
    }

    private static double[] ToZeroAngleAxisB(double[] axisB, double[] matrix)
    {
        // The inverse of the zero-angle AxisB maps X1 coordinates to (-Z, Y, X)
        // after subtracting the B center. The center is the same at every angle.
        double[] local =
        [
            -matrix[8], -matrix[9], -matrix[10], axisB[11] - matrix[11],
             matrix[4],  matrix[5],  matrix[6],  matrix[7] - axisB[7],
             matrix[0],  matrix[1],  matrix[2],  matrix[3] - axisB[3],
             0,          0,          0,          1
        ];
        if (!local.All(double.IsFinite)) throw new McpException("POSE_MATRIX");
        return local;
    }

    private static (double[] Matrix, Dictionary<string, string> Branches) ReadStepPlacements(
        JsonElement assemblyToX1, JsonElement bindings, StepPart[] parts) =>
        ReadBindings(assemblyToX1, bindings, parts.Select(part => part.NodeId).ToArray());

    private static (double[] Matrix, Dictionary<string, string> Branches) ReadBindings(
        JsonElement assemblyToX1, JsonElement bindings, string[] ids)
    {
        if (assemblyToX1.ValueKind != JsonValueKind.Object || bindings.ValueKind != JsonValueKind.Array)
            throw new McpException("POSE_FORMAT");

        AssemblyPose pose;
        StepBinding[] stepBindings;
        try
        {
            pose = assemblyToX1.Deserialize<AssemblyPose>(Input) ?? throw new JsonException();
            stepBindings = bindings.Deserialize<StepBinding[]>(Input) ?? throw new JsonException();
        }
        catch (JsonException) { throw new McpException("POSE_FORMAT"); }
        if (stepBindings.Any(binding => binding is null)) throw new McpException("POSE_FORMAT");
        if (pose.Frame != "X1") throw new McpException("POSE_FRAME");
        if (pose.Units != "mm") throw new McpException("POSE_UNITS");
        if (!AssemblyTools.IsRigid(pose.MatrixRowMajor)) throw new McpException("POSE_MATRIX");

        var nodeIds = ids.ToHashSet(StringComparer.Ordinal);
        var branches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in stepBindings)
        {
            if (!nodeIds.Contains(binding.NodeId)) throw new McpException("POSE_SOURCE");
            if (!branches.TryAdd(binding.NodeId, binding.Branch)) throw new McpException("POSE_DUPLICATE");
            if (binding.Branch is not ("fixed" or "rotating")) throw new McpException("SWISS_B_BRANCH");
        }
        if (branches.Count == 0 || branches.Count != ids.Length) throw new McpException("POSE_INCOMPLETE");
        return (pose.MatrixRowMajor, branches);
    }

    internal static Func<string, double[], (string Branch, double[] Neutral, double[] Placed)> BindOsdPoses(
        ManualB setup, JsonElement assemblyToX1, JsonElement bindings, string[] ids)
    {
        var (toX1, branches) = ReadBindings(assemblyToX1, bindings, ids);
        return (nodeId, matrix) =>
        {
            if (!AssemblyTools.IsRigid(matrix)) throw new McpException("OSD_SOURCE_MATRIX");
            string branch = branches[nodeId];
            var neutral = ApplyRotation(toX1, matrix);
            var placed = branch == "fixed" ? neutral : ApplyRotation(setup.RotatingTransform, neutral);
            if (!AssemblyTools.IsRigid(neutral) || !AssemblyTools.IsRigid(placed))
                throw new McpException("POSE_MATRIX");
            return (branch, neutral, placed);
        };
    }

    private static double[] TransformPoint(double[] matrix, double[] point)
    {
        var transformed = new double[3];
        for (int i = 0; i < transformed.Length; i++)
        {
            int row = i * 4;
            transformed[i] = matrix[row] * point[0] + matrix[row + 1] * point[1] +
                matrix[row + 2] * point[2] + matrix[row + 3];
        }
        if (!transformed.All(double.IsFinite)) throw new McpException("POSE_MATRIX");
        return transformed;
    }

    private static double[] ApplyRotation(double[] transform, double[] pose)
    {
        var matrix = new double[16];
        for (int row = 0; row < 12; row += 4)
        {
            for (int column = 0; column < 4; column++)
                matrix[row + column] = transform[row] * pose[column] +
                    transform[row + 1] * pose[4 + column] + transform[row + 2] * pose[8 + column];
            matrix[row + 3] += transform[row + 3];
        }
        matrix[15] = 1;
        if (!matrix.All(double.IsFinite)) throw new McpException("POSE_MATRIX");
        return matrix;
    }

    private static Setup ReadSetup(JsonElement setup)
    {
        if (setup.ValueKind != JsonValueKind.Object) throw new McpException("SWISS_B_FORMAT");
        Setup p;
        try { p = setup.Deserialize<Setup>(Input) ?? throw new JsonException(); }
        catch (JsonException) { throw new McpException("SWISS_B_FORMAT"); }
        // Leave out-of-range inputs to the usual range check. Validate both original
        // numbers before subtraction, even if they round to the same angle.
        if (p.InitialDeg is >= 0 and <= 90 && p.DesignDeg is >= 0 and <= 90 &&
            (!SwissAxisComparison.ExactScalar(setup, "initialDeg", p.InitialDeg) ||
             !SwissAxisComparison.ExactScalar(setup, "designDeg", p.DesignDeg)))
            throw new McpException(SwissWorker.PrecisionError);
        // Check the JSON before localization as well as preview. XML precision is a separate constraint.
        if (p.CenterInX1Mm.Length == 3 && p.CenterInX1Mm.All(double.IsFinite) &&
            p.ThicknessMm > 0 && double.IsFinite(p.ThicknessMm) &&
            (!SwissAxisComparison.ExactScalar(setup, "thicknessMm", p.ThicknessMm) ||
             !JsonElement.DeepEquals(setup.GetProperty("centerInX1Mm"), JsonSerializer.SerializeToElement(p.CenterInX1Mm))))
            throw new McpException(SwissWorker.DimensionPrecisionError);
        return p;
    }

    internal static ManualB CalculateManualB(JsonElement setup)
    {
        var p = ReadSetup(setup);
        HolderPositions holders;
        try
        {
            holders = p.HolderPositionsMm.ValueKind == JsonValueKind.Undefined
                ? HolderPositions.Default
                : p.HolderPositionsMm.Deserialize<HolderPositions>(Input) ?? throw new JsonException();
        }
        catch (JsonException) { throw new McpException("SWISS_B_FORMAT"); }
        if (p.HolderPositionsMm.ValueKind != JsonValueKind.Undefined &&
            holders.Lathe7.Length == 3 && holders.Axial11.Length == 3 &&
            holders.Lathe7.All(double.IsFinite) && holders.Axial11.All(double.IsFinite) &&
            !JsonElement.DeepEquals(p.HolderPositionsMm, JsonSerializer.SerializeToElement(holders, Input)))
            throw new McpException(SwissWorker.HolderPrecisionError);
        return CalculateManualB(p, holders);
    }

    private static ManualB CalculateManualB(Setup p, HolderPositions holders)
    {
        if (p.CenterInX1Mm.Length != 3 || holders.Lathe7.Length != 3 || holders.Axial11.Length != 3)
            throw new McpException("SWISS_B_FORMAT");
        if (!(p.InitialDeg is >= 0 and <= 90 && p.DesignDeg is >= 0 and <= 90)
            || !p.CenterInX1Mm.All(double.IsFinite) || !double.IsFinite(p.ThicknessMm) || p.ThicknessMm <= 0
            || !holders.Lathe7.All(double.IsFinite) || !holders.Axial11.All(double.IsFinite))
            throw new McpException("SWISS_B_RANGE");

        double x = p.CenterInX1Mm[0], y = p.CenterInX1Mm[1], z = p.CenterInX1Mm[2];
        double effectiveDeg = p.InitialDeg - p.DesignDeg;
        var (s, c) = double.SinCosPi(effectiveDeg / 180);
        // Positions of existing geometry already expressed in X1 at zero effective angle.
        // T(center) * Rx(initial - design) * T(-center), with 1 - cos stable near zero.
        double half = double.SinPi(effectiveDeg / 360);
        double oneMinusCos = c > 0.5 ? 2 * half * half : 1 - c;
        double[] fixedTransform = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        double[] rotatingTransform =
        [
            1, 0,  0, 0,
            0, c, -s, oneMinusCos * y + s * z,
            0, s,  c, oneMinusCos * z - s * y,
            0, 0,  0, 1
        ];

        // MM-05 local node frames, not transforms to apply again to already placed geometry.
        double[] axisB = [0,0,1,x, s,c,0,y, -c,s,0,z, 0,0,0,1];
        var lathe = holders.Lathe7;
        var axial = holders.Axial11;
        double[] lathe7 = [0,0,1,lathe[2], -1,0,0,-lathe[0], 0,-1,0,-lathe[1], 0,0,0,1];
        double[] axial11 =
        [
             0,-1, 0, x - axial[1],
            -c, 0, s, y - axial[0] * c + axial[2] * s,
            -s, 0,-c, z - axial[0] * s - axial[2] * c,
             0, 0, 0, 1
        ];

        // MM-08 prediction only. The opposite socket is offset along the main socket's +Z.
        double[] predictedCounter11 = new double[16];
        for (int i = 0; i < 12; i += 4)
        {
            predictedCounter11[i] = axial11[i + 1];
            predictedCounter11[i + 1] = axial11[i];
            predictedCounter11[i + 2] = -axial11[i + 2];
            predictedCounter11[i + 3] = axial11[i + 3] + p.ThicknessMm * axial11[i + 2];
        }
        predictedCounter11[15] = 1;
        if (!rotatingTransform.All(double.IsFinite) || !axial11.All(double.IsFinite)
            || !predictedCounter11.All(double.IsFinite))
            throw new McpException("SWISS_B_RANGE");

        return new ManualB(effectiveDeg, axisB, lathe7, axial11, predictedCounter11, fixedTransform, rotatingTransform,
            holders);
    }
}
