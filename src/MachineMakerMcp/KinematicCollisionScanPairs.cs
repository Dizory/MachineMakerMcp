using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed record CollisionResult(string Status, bool Incomplete = false, string? Reason = null,
        int? Sample = null, int? Segment = null, int? FirstHull = null, int? SecondHull = null,
        double? WitnessFraction = null);

    private static CollisionResult ScanCollisionPair(KinematicTree tree, CollisionBody a, CollisionBody b,
        int sampleCount, List<Dictionary<string, double>> waypoints, double toleranceMm, bool continuous,
        ref long samplePreparation, ref long sampleWork, ref long sweepPreparation, ref long sweepWork,
        CancellationToken token)
    {
        long cost = a.Cost + b.Cost + (long)a.Hulls.Length * b.Hulls.Length;
        long pairSampleWork = Math.Min(8_000_000, sampleWork);
        long pairSamplePreparation = Math.Min(5_000_000, samplePreparation);
        if (pairSamplePreparation < cost || pairSampleWork <= 0)
            return new("unresolved", true, "work_limit");
        var endpoints = new List<SwissTools.ContactPose>(continuous ? sampleCount : 0);
        CollisionResult? overlap = null, near = null;
        string? incomplete = null;
        long initialSampleWork = pairSampleWork;
        try
        {
            for (int i = 0; i < sampleCount; i++)
            {
                if (pairSamplePreparation < cost || pairSampleWork <= 0)
                {
                    incomplete = "work_limit";
                    break;
                }
                samplePreparation -= cost;
                pairSamplePreparation -= cost;
                var point = SwissTools.MeasureContactFrame(a.Hulls, b.Hulls, new(a.Poses[i], b.Poses[i]),
                    toleranceMm, token, ref pairSampleWork);
                if (continuous) endpoints.Add(point);
                if (point.Status == "overlap")
                    overlap ??= new("overlap", Sample: i, FirstHull: point.FirstHull, SecondHull: point.SecondHull);
                else if (point.Status == "within_tolerance")
                    near ??= new("within_tolerance", Sample: i, FirstHull: point.FirstHull, SecondHull: point.SecondHull);
                else if (point.Status != "separated")
                    incomplete ??= "numeric_precision";
            }
        }
        catch (McpException error) when (error.Message is "CH_CONTACT_LIMIT" or "CH_CONTACT_GEOMETRY")
        { incomplete = error.Message == "CH_CONTACT_LIMIT" ? "work_limit" : "contact_geometry"; }
        finally { sampleWork -= initialSampleWork - Math.Max(0, pairSampleWork); }

        if (continuous && incomplete == null)
        {
            long pairPreparation = Math.Min(3_000_000, sweepPreparation);
            long pairWork = Math.Min(8_000_000, sweepWork);
            long initialPreparation = pairPreparation, initialWork = pairWork;
            try
            {
                var sweep = KinematicSweep.Check(tree, a.Node, b.Node, a.Attachment, b.Attachment, a.Hulls, b.Hulls,
                    waypoints, endpoints, toleranceMm, cost, ref pairPreparation, ref pairWork, token);
                foreach (var segment in sweep.Segments)
                {
                    if (segment.Status == "unresolved" || segment.Reason != null)
                        incomplete ??= segment.Reason ?? "unresolved_segment";
                    if (segment.Status == "overlap")
                        overlap ??= Witness(segment);
                    else if (segment.Status == "within_tolerance")
                        near ??= Witness(segment);
                }
            }
            catch (McpException error) when (error.Message is "CH_CONTACT_LIMIT" or "CH_CONTACT_GEOMETRY" or "POSE_MATRIX")
            { incomplete = error.Message == "CH_CONTACT_LIMIT" ? "work_limit" : "contact_geometry"; }
            finally
            {
                sweepPreparation -= initialPreparation - pairPreparation;
                sweepWork -= initialWork - Math.Max(0, pairWork);
            }
        }
        var result = overlap ?? near ?? new(incomplete == null ? "separated" : "unresolved");
        return result with { Incomplete = incomplete != null, Reason = incomplete };

        static CollisionResult Witness(KinematicSweep.Segment s) => new(s.Status, Segment: s.FromSample,
            FirstHull: s.FirstHull, SecondHull: s.SecondHull, WitnessFraction: s.WitnessFraction);
    }

    private static (ulong[][] First, ulong[][] Second) CollisionExclusionMasks(JsonElement definition,
        string[] ids, System.Xml.Linq.XDocument xml)
    {
        var pairs = definition.TryGetProperty("collisionPairs", out var value) ? value.EnumerateArray().ToArray() : [];
        int words = (pairs.Length + 63) / 64;
        var first = new ulong[ids.Length][];
        var second = new ulong[ids.Length][];
        // Use the serialized parents, including generated workpiece wrappers and origin frames.
        var images = xml.Descendants("ImageFile").Where(i => !string.IsNullOrEmpty((string?)i.Attribute("DefaultValue")))
            .ToDictionary(i => (string)i.Attribute("DefaultValue")!, i => i.Parent!);
        for (int i = 0; i < ids.Length; i++)
        {
            first[i] = new ulong[words];
            second[i] = new ulong[words];
            var owner = images[@"Images\" + ids[i] + ".osd"];
            var ancestors = owner.Ancestors().Select(KinematicCollisions.Id).ToHashSet(StringComparer.Ordinal);

            for (int j = 0; j < pairs.Length; j++)
            {
                bool Includes(string side)
                {
                    var pair = pairs[j];
                    string target = pair.GetProperty("node" + side).GetString()!;
                    if (target == "Base") target = "Schema";
                    return target == KinematicCollisions.Id(owner) || pair.TryGetProperty("withChildren" + side, out var children) &&
                        children.GetBoolean() && ancestors.Contains(target);
                }
                ulong bit = 1UL << (j % 64);
                if (Includes("1")) first[i][j / 64] |= bit;
                if (Includes("2")) second[i][j / 64] |= bit;
            }
        }
        return (first, second);
    }

    private static bool IsCollisionExcluded((ulong[][] First, ulong[][] Second) masks, int i, int j)
    {
        for (int k = 0; k < masks.First[i].Length; k++)
            if (((masks.First[i][k] & masks.Second[j][k]) | (masks.Second[i][k] & masks.First[j][k])) != 0)
                return true;
        return false;
    }
}
