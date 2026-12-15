using ModelContextProtocol;
using static MachineMakerMcp.KinematicPoses;

namespace MachineMakerMcp;

// t is a fraction of the programmed joint-space segment, never elapsed machine time.
// The common parent chain cancels, including any shared translation or rotation.
internal static class KinematicSweep
{
    internal sealed record Segment(int FromSample, int ToSample, string Method, string Status,
        double? WitnessFraction, int? FirstHull, int? SecondHull, int Evaluations, string? Reason);

    internal sealed record Report(string Model, bool SeparationProven, int? FirstOverlapSegment,
        int? FirstUnresolvedSegment, Segment[] Segments);

    private sealed record Chain(KinematicNode[] Joints, double[] Attachment, double Radius, bool NativeSwiss)
    {
        internal double[] At(Dictionary<string, double> start, Dictionary<string, double> end, double t)
        {
            // Joints run from the body back up to (but excluding) the shared parent.
            var pose = Attachment;
            foreach (var node in Joints)
            {
                double offset = 0;
                if (node.IsMotion)
                {
                    string driveId = node.Drive?.RootId ?? node.Id;
                    double from = start[driveId], to = end[driveId];
                    double value = t == 0 ? from : t == 1 ? to :
                        Math.Clamp(double.Lerp(from, to, t), Math.Min(from, to), Math.Max(from, to));
                    offset = node.Displacement(value);
                }
                pose = Multiply(JointMatrix(node, offset, NativeSwiss), pose);
            }
            if (!AssemblyTools.IsRigid(pose)) throw new McpException("POSE_MATRIX");
            return pose;
        }

        internal (bool Rotates, double Speed, double Error) Bound(Dictionary<string, double> start,
            Dictionary<string, double> end)
        {
            double radius = Radius, speed = 0, magnitude = radius, expressionError = 0;
            bool rotates = false;
            foreach (var node in Joints)
            {
                if (node.IsMotion)
                {
                    string driveId = node.Drive?.RootId ?? node.Id;
                    double from = start[driveId], to = end[driveId];
                    var law = node.Drive is { Nonlinear: true } d ? d : null;
                    double distance = Math.Abs(to - from) * (law?.SpeedFactor ?? Math.Abs(node.XmlScale));
                    double design = node.Drive?.RootDesign ?? node.Design;
                    double range = (Math.Max(Math.Abs(from), Math.Abs(to)) + Math.Abs(design)) * Math.Abs(node.XmlScale);
                    if (law != null)
                        range = Math.Max(Math.Abs(law.Minimum), Math.Abs(law.Maximum)) + Math.Abs(node.Design);
                    double evaluationError = law?.ExpressionRounding is { } rounding
                        ? 2 * rounding + law.SpeedFactor *
                            Math.ScaleB(Math.Max(Math.Abs(from), Math.Abs(to)), -45)
                        : 0;
                    if (node.Kind == "rotary")
                    {
                        // Each descendant point is at most radius away from this axis.
                        // For nonlinear descendants the largest offset can occur inside the interval.
                        rotates |= from != to;
                        speed += radius * (distance * (Math.PI / 180));
                        magnitude += radius * (range * (Math.PI / 180));
                        expressionError += radius * (evaluationError * (Math.PI / 180));
                    }
                    else
                    {
                        speed += distance;
                        radius += law != null ? range :
                            Math.Max(Math.Abs(node.Displacement(from)), Math.Abs(node.Displacement(to)));
                        magnitude += range;
                        expressionError += evaluationError;
                    }
                }
                double length = Norm(node.Origin);
                radius += length;
                magnitude += length;
            }
            // Do not certify clearances on the scale of transform accumulation error.
            return (rotates, speed * (1 + 1e-11),
                (1 + magnitude) * (Joints.Length + 1) * 1e-13 + expressionError * (1 + 1e-11));
        }
    }

    private static double Norm(double[] p) => double.Hypot(p[0], double.Hypot(p[1], p[2]));

    internal static Report Check(KinematicTree tree, KinematicNode first, KinematicNode second,
        double[] firstAttachment, double[] secondAttachment, HullContact.Hull[] a, HullContact.Hull[] b,
        List<Dictionary<string, double>> waypoints, List<SwissTools.ContactPose> endpoints, double tolerance,
        long preparationCost, long remainingWork, CancellationToken token)
    {
        long remainingPreparation = 30_000_000 - preparationCost * endpoints.Count;
        return Check(tree, first, second, firstAttachment, secondAttachment, a, b, waypoints, endpoints,
            tolerance, preparationCost, ref remainingPreparation, ref remainingWork, token);
    }

    internal static Report Check(KinematicTree tree, KinematicNode first, KinematicNode second,
        double[] firstAttachment, double[] secondAttachment, HullContact.Hull[] a, HullContact.Hull[] b,
        List<Dictionary<string, double>> waypoints, List<SwissTools.ContactPose> endpoints, double tolerance,
        long preparationCost, ref long remainingPreparation, ref long remainingWork, CancellationToken token)
    {
        var nodes = tree.Nodes.ToDictionary(n => n.Id);
        List<KinematicNode> Parents(KinematicNode leaf)
        {
            var path = new List<KinematicNode>();
            for (var n = leaf; n != null; n = n.Parent == null ? null : nodes[n.Parent]) path.Add(n);
            return path;
        }
        var left = Parents(first);
        var right = Parents(second);
        while (left.Count > 0 && right.Count > 0 && left[^1].Id == right[^1].Id)
        {
            left.RemoveAt(left.Count - 1);
            right.RemoveAt(right.Count - 1);
        }
        Chain Body(List<KinematicNode> path, double[] attachment, HullContact.Hull[] hulls)
        {
            double r = hulls.Max(h => h.Vertices.Max(Norm)) + Norm([attachment[3], attachment[7], attachment[11]]);
            return new(path.ToArray(), attachment, r, tree.NativeSwiss);
        }
        var bodyA = Body(left, firstAttachment, a);
        var bodyB = Body(right, secondAttachment, b);
        bool nonlinear = left.Concat(right).Any(n => n.Drive?.Nonlinear == true);
        var segments = new Segment[waypoints.Count - 1];
        int evaluationsLeft = 4096;
        for (int i = 0; i < segments.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var start = waypoints[i];
            var end = waypoints[i + 1];
            var boundA = bodyA.Bound(start, end);
            var boundB = bodyB.Bound(start, end);
            double speed = boundA.Speed + boundB.Speed;
            double error = boundA.Error + boundB.Error;
            bool rotates = boundA.Rotates || boundB.Rotates;
            string method = nonlinear ? "boundedNonlinear" : rotates ? "boundedRotation" : "sweptSAT";
            int evaluations = 0;
            Segment Result(string status, double? t = null, int? h1 = null, int? h2 = null, string? reason = null) =>
                new(i, i + 1, method, status, t, h1, h2, evaluations, reason);
            SwissTools.ContactFrame At(double t) => new(bodyA.At(start, end, t), bodyB.At(start, end, t));

            Segment? near = null;
            foreach (int k in new[] { i, i + 1 })
            {
                var point = endpoints[k];
                if (point.Status == "overlap")
                {
                    segments[i] = Result("overlap", k - i, point.FirstHull, point.SecondHull);
                    break;
                }
                if (point.Status == "within_tolerance")
                    near ??= Result("within_tolerance", k - i, point.FirstHull, point.SecondHull);
            }
            if (segments[i] != null) continue;
            if (!double.IsFinite(speed + error) || error >= tolerance)
            {
                segments[i] = near ?? Result("unresolved", reason: "numeric_precision");
                continue;
            }
            string? unresolved = null;
            try
            {
                if (!rotates && !nonlinear)
                {
                    if (evaluationsLeft <= 0 || remainingPreparation < preparationCost || remainingWork <= 0)
                        unresolved = "work_limit";
                    else
                    {
                        evaluationsLeft--;
                        remainingPreparation -= preparationCost;
                        evaluations++;
                        var from = At(0);
                        var to = At(1);
                        var (partsA, partsB) = SwissTools.PlaceContactPair(a, b, from, token);
                        double Travel(int k) => (to.Second[k] - to.First[k]) - (from.Second[k] - from.First[k]);
                        var travel = new HullContact.Vector(Travel(3), Travel(7), Travel(11));
                        for (int x = 0; x < partsA.Length && segments[i] == null; x++)
                        for (int y = 0; y < partsB.Length; y++)
                        {
                            token.ThrowIfCancellationRequested();
                            var partA = partsA[x];
                            var partB = partsB[y];
                            if (SweptBoxesApart(partA, partB, travel, tolerance + error)) continue;
                            var result = HullContact.Sweep(partA.Prepared, partB.Prepared, travel,
                                tolerance, token, ref remainingWork, error);
                            if (result.Status == "overlap")
                            {
                                segments[i] = Result("overlap", result.Fraction, x, y);
                                break;
                            }
                            if (result.Status == "within_tolerance")
                                near ??= Result("within_tolerance", result.Fraction, x, y);
                            else if (result.Status != "separated") unresolved = "numeric_precision";
                        }
                    }
                }
                else
                {
                    // A separating direction at the midpoint stays separating throughout
                    // this interval if even the largest possible relative travel cannot close its gap.
                    var pending = new Queue<(double Mid, double Half, int Depth)>();
                    pending.Enqueue((0.5, 0.5, 0));
                    while (pending.TryDequeue(out var interval))
                    {
                        token.ThrowIfCancellationRequested();
                        if (evaluationsLeft <= 0 || evaluations >= 512 ||
                            remainingPreparation < preparationCost || remainingWork <= 0)
                        {
                            unresolved = "work_limit";
                            break;
                        }
                        evaluationsLeft--;
                        remainingPreparation -= preparationCost;
                        evaluations++;
                        var (mid, half, depth) = interval;
                        var point = SwissTools.MeasureContactFrame(a, b, At(mid), tolerance, token, ref remainingWork);
                        if (point.Status == "overlap")
                        {
                            segments[i] = Result("overlap", mid, point.FirstHull, point.SecondHull);
                            break;
                        }
                        if (point.Status == "within_tolerance")
                            near ??= Result("within_tolerance", mid, point.FirstHull, point.SecondHull);
                        double travel = speed * half + error;
                        if (point.ProjectionMm > tolerance + travel) continue;
                        if (near != null && travel < tolerance / 2) continue;
                        if (depth >= 24)
                        {
                            unresolved = "depth_limit";
                            continue;
                        }
                        pending.Enqueue((mid - half / 2, half / 2, depth + 1));
                        pending.Enqueue((mid + half / 2, half / 2, depth + 1));
                    }
                }
            }
            catch (McpException ex) when (ex.Message == "CH_CONTACT_LIMIT")
            {
                unresolved = "work_limit";
            }
            catch (McpException ex) when (ex.Message is "CH_CONTACT_GEOMETRY" or "POSE_MATRIX")
            {
                unresolved = "contact_geometry";
            }
            catch (InvalidDataException) { unresolved = "numeric_precision"; }
            segments[i] ??= near != null ? near with { Evaluations = evaluations, Reason = unresolved } :
                unresolved != null ? Result("unresolved", reason: unresolved) : Result("separated");
        }
        return new(nonlinear ? "linearSourceCoordinates" : "linearJointCoordinates", segments.All(s => s.Status == "separated"),
            segments.FirstOrDefault(s => s.Status == "overlap")?.FromSample,
            segments.FirstOrDefault(s => s.Status == "unresolved")?.FromSample, segments);
    }

    private static bool SweptBoxesApart(SwissTools.ContactPart a, SwissTools.ContactPart b,
        HullContact.Vector travel, double margin)
    {
        for (int k = 0; k < 3; k++)
        {
            double delta = k == 0 ? travel.X : k == 1 ? travel.Y : travel.Z;
            if (b.Min[k] + Math.Min(0, delta) - a.Max[k] > margin ||
                a.Min[k] - (b.Max[k] + Math.Max(0, delta)) > margin) return true;
        }
        return false;
    }
}
