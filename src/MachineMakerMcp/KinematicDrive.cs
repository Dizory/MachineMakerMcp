using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed record KinematicDrive(string Source, double Ratio, double Offset)
{
    internal string RootId { get; init; } = "";
    internal double RootRatio { get; init; }
    internal double RootOffset { get; init; }
    internal double RootHome { get; init; }
    internal double RootDesign { get; init; }

    internal KinematicLaw? Law { get; init; }
    internal string? OutputAddress { get; init; }
    internal double? XmlTolerance { get; init; }
    private string? RatioUnit { get; init; }
    internal KinematicDrive? Previous { get; init; }
    internal bool Nonlinear => Law != null || Previous != null;
    internal double Minimum { get; init; }
    internal double Maximum { get; init; }
    internal double SpeedFactor { get; init; }
    internal double? ExpressionRounding { get; init; }
    private (double Min, double Max, KinematicExpression.Certificate Bounds)? CertifiedExpression { get; init; }
    private int Depth { get; init; }

    internal double Position(double command)
    {
        if (!Nonlinear) return Math.FusedMultiplyAdd(RootRatio, command, RootOffset);
        double input = Previous?.Position(command) ?? command;
        return Law?.Evaluate(input) ?? Math.FusedMultiplyAdd(Ratio, input, Offset);
    }

    internal (double Min, double Max, double Slope, double? Curvature, double Rounding)
        ApproximationBounds(double min, double max)
    {
        var source = Previous?.ApproximationBounds(min, max) ??
            (Min: min, Max: max, Slope: max - min, Curvature: (double?)0,
                Rounding: Math.ScaleB(Math.Max(Math.Abs(min), Math.Abs(max)), -45));
        double ratio = Nonlinear ? Ratio : RootRatio;
        double offset = Nonlinear ? Offset : RootOffset;
        var expression = CertifiedExpression is { } known && source.Min >= known.Min && source.Max <= known.Max
            ? known.Bounds : Law?.ExpressionBounds(source.Min, source.Max);
        var range = expression is { } certificate ? (Min: certificate.Min, Max: certificate.Max) :
            Law?.Range(source.Min, source.Max) ??
            (Min: Math.FusedMultiplyAdd(ratio, source.Min, offset),
                Max: Math.FusedMultiplyAdd(ratio, source.Max, offset));
        double slope = expression?.Slope ?? Law?.MaxSlope(source.Min, source.Max) ?? Math.Abs(ratio);
        double? curvature = null;
        if (source.Curvature is { } sourceCurvature && Law?.IsTable != true)
        {
            double outerCurvature = expression?.Curvature ?? Law?.CurvatureBound(source.Min, source.Max) ?? 0;
            curvature = (outerCurvature * source.Slope) * source.Slope + slope * sourceCurvature;
        }
        double rounding = expression?.Rounding ?? Law?.EvaluationRounding(source.Min, source.Max) ??
            (Math.ScaleB(Math.Max(Math.Abs(source.Min), Math.Abs(source.Max)), -45) * Math.Abs(ratio) +
                Math.ScaleB(Math.Abs(offset), -45));
        return (Math.Min(range.Min, range.Max), Math.Max(range.Min, range.Max), slope * source.Slope,
            curvature, rounding + slope * source.Rounding);
    }

    internal static KinematicDrive? Parse(JsonElement input, Dictionary<string, JsonElement> node, string context)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return null;
        string path = context + ".drive";
        var fields = KinematicTree.Fields(input, path, "source", "ratio", "offset", "law", "outputAddress", "xmlTolerance", "ratioUnit");
        foreach (var key in new[] { "address", "parameterId", "home", "design", "channel", "scale", "control",
                     "increment", "hasBrake", "stations", "priority", "order", "rapidFeed", "supportShortestPathRotation" })
            if (node[key].ValueKind != JsonValueKind.Undefined)
                throw Error(path, "omit " + key + " on a driven axis");

        var source = KinematicTree.ReadText(fields["source"], path + ".source");
        string? address = fields["outputAddress"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicTree.ReadText(fields["outputAddress"], path + ".outputAddress");
        double? tolerance = fields["xmlTolerance"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicSettings.Number(fields["xmlTolerance"], path + ".xmlTolerance");
        if (tolerance.HasValue && (address != null || tolerance <= 0))
            throw Error(path, "xmlTolerance requires a positive tolerance and no outputAddress");
        if (fields["law"].ValueKind != JsonValueKind.Undefined)
        {
            if (fields["ratioUnit"].ValueKind != JsonValueKind.Undefined || fields["ratio"].ValueKind != JsonValueKind.Undefined || fields["offset"].ValueKind != JsonValueKind.Undefined)
                throw Error(path, "use either law or ratio and offset");
            var law = KinematicLaw.Parse(fields["law"], path + ".law");
            return new(source, 1, 0) { Law = law,
                OutputAddress = address, XmlTolerance = tolerance };
        }
        var ratio = KinematicSettings.Number(fields["ratio"], path + ".ratio");
        if ((float)ratio == 0) throw Error(path, "expected a nonzero ratio within the MachineCore range");
        var offset = fields["offset"].ValueKind == JsonValueKind.Undefined ? 0
            : KinematicSettings.Number(fields["offset"], path + ".offset");
        string? unit = fields["ratioUnit"].ValueKind == JsonValueKind.Undefined ? null :
            KinematicTree.ReadText(fields["ratioUnit"], path + ".ratioUnit");
        return new(source, ratio, offset) { OutputAddress = address, XmlTolerance = tolerance, RatioUnit = unit };
    }

    internal static KinematicNode[] Resolve(KinematicNode[] ordered, Dictionary<string, KinematicNode> authored)
    {
        var resolved = ordered.Where(n => n.Drive == null).ToDictionary(n => n.Id);
        foreach (var node in ordered)
        {
            var pending = new Stack<KinematicNode>();
            var seen = new HashSet<string>();
            var current = node;
            while (!resolved.ContainsKey(current.Id))
            {
                if (!seen.Add(current.Id))
                    throw Error(current.Id, "cycle in axis drives");
                pending.Push(current);
                var sourceId = current.Drive!.Source;
                if (!authored.TryGetValue(sourceId, out var source) || source.Id != sourceId || !source.IsMotion ||
                    current.Drive.Law == null && current.Drive.RatioUnit != (source.Kind == current.Kind ? null :
                        source.Kind == "linear" ? "degPerMm" : "mmPerDeg"))
                    throw Error(current.Id, "source must be an axis, mixed axis kinds require a law or an explicit ratioUnit (degPerMm or mmPerDeg)");
                current = source;
            }
            while (pending.TryPop(out var follower))
            {
                var drive = follower.Drive!;
                var source = resolved[drive.Source];
                var upstream = source.Drive;
                var root = upstream == null ? source : resolved[upstream.RootId];
                if (root.Control == "Indexed" || root.ShortestPath == true)
                    throw Error(follower.Id, "source axis must support continuous coordinates without shortest-path wrapping");

                bool nonlinear = drive.Law != null || upstream?.Nonlinear == true;
                if (!nonlinear && drive.XmlTolerance != null)
                    throw Error(follower.Id, "xmlTolerance is only for nonlinear coordinates");
                if (!nonlinear && drive.OutputAddress != null)
                    throw Error(follower.Id, "outputAddress is only for nonlinear coordinates");
                if (nonlinear && root.Unlimited)
                    throw Error(follower.Id, "a nonlinear law requires finite source limits");
                drive = drive with
                {
                    Previous = nonlinear ? upstream : null,
                    Depth = nonlinear ? 1 + (upstream?.Depth ?? 0) : 0,
                    RootId = root.Id,
                    RootRatio = nonlinear ? 1 : drive.Ratio * (upstream?.RootRatio ?? 1),
                    RootOffset = nonlinear ? 0 : Math.FusedMultiplyAdd(drive.Ratio, upstream?.RootOffset ?? 0, drive.Offset),
                    RootHome = root.Home,
                    RootDesign = root.Design
                };
                if (!float.IsFinite((float)drive.RootRatio) || (float)drive.RootRatio == 0 ||
                    !double.IsFinite(drive.RootOffset))
                    throw Error(follower.Id, "composed drive exceeds the MachineCore range");

                if (drive.Depth > 64) throw Error(follower.Id, "nonlinear drive chain too deep");
                double lo = upstream?.Minimum ?? root.Min, hi = upstream?.Maximum ?? root.Max;
                var expression = drive.Law?.ExpressionBounds(lo, hi,
                    follower.Unlimited ? -float.MaxValue : follower.Min,
                    follower.Unlimited ? float.MaxValue : follower.Max);
                (double min, double max) = expression is { } certificate ? (certificate.Min, certificate.Max) :
                    drive.Law != null ? drive.Law.Range(lo, hi) :
                    nonlinear ? (Math.FusedMultiplyAdd(drive.Ratio, lo, drive.Offset),
                                 Math.FusedMultiplyAdd(drive.Ratio, hi, drive.Offset)) :
                        (drive.Position(root.Min), drive.Position(root.Max));
                double localSlope = expression?.Slope ?? drive.Law?.MaxSlope(lo, hi) ?? Math.Abs(drive.Ratio);
                double speed = nonlinear ? (upstream?.SpeedFactor ?? 1) * localSlope : Math.Abs(drive.RootRatio);
                double? rounding = null;
                if (expression != null || upstream?.ExpressionRounding != null)
                {
                    // Track law evaluation error independently of transform error for CH.
                    double sourceRounding = upstream?.ExpressionRounding ?? (upstream == null ? 0 :
                        upstream.ApproximationBounds(root.Min, root.Max).Rounding);
                    double lawRounding = expression?.Rounding ?? drive.Law?.EvaluationRounding(lo, hi) ??
                        Math.ScaleB(Math.Max(Math.Abs(min), Math.Abs(max)), -45);
                    rounding = Math.BitIncrement(lawRounding + localSlope * sourceRounding);
                    speed = Math.BitIncrement(speed);
                }
                drive = drive with
                {
                    Minimum = Math.Min(min, max), Maximum = Math.Max(min, max), SpeedFactor = speed,
                    ExpressionRounding = rounding,
                    CertifiedExpression = expression is { } bounds ? (lo, hi, bounds) : null
                };
                double home = drive.Position(root.Home), design = drive.Position(root.Design);
                if (!float.IsFinite((float)design) || !float.IsFinite((float)home) || !double.IsFinite(speed) ||
                    rounding is { } evaluationRounding && !double.IsFinite(evaluationRounding) ||
                    nonlinear && (!float.IsFinite((float)min) || !float.IsFinite((float)max)) ||
                    (!follower.Unlimited && (root.Unlimited || drive.Minimum < follower.Min ||
                                              drive.Maximum > follower.Max)))
                    throw Error(follower.Id, "the source travel or reference positions exceed the driven axis range");

                resolved.Add(follower.Id, follower with
                {
                    Drive = drive, ParameterId = root.ParameterId, Channel = root.Channel,
                    Control = root.Control, Design = design, Home = home
                });
            }
        }
        return ordered.Select(n => resolved[n.Id]).ToArray();
    }

    private static McpException Error(string path, string message) => new($"KINEMATIC_DRIVE: {path}: {message}");
}
