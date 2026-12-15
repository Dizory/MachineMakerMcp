using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class SwissTools
{
    internal sealed record ContactPose(double? AngleDeg, double? EffectiveDeg, double[] FirstToFrame,
        double[] SecondToFrame, string Status, double ProjectionMm, int FirstHull, int SecondHull,
        int PairsTested, int PairsSeparatedByBounds);
    internal sealed record HolderFrames(double[] Lathe7, double[] Axial11);
    internal sealed record ContactFrame(double[] First, double[] Second, double? Angle = null, double? Effective = null,
        HolderFrames? Holders = null);

    internal sealed record ContactPart(HullContact.PreparedHull Prepared, double[] Min, double[] Max)
    {
        internal static ContactPart Create(HullContact.Hull hull, CancellationToken token)
        {
            var prepared = HullContact.Prepare(hull, token);
            var start = hull.Vertices[hull.Triangles[0][0]];
            double[] min = [.. start], max = [.. start];
            foreach (var triangle in hull.Triangles)
            foreach (var index in triangle)
            for (int i = 0; i < 3; i++)
            {
                min[i] = Math.Min(min[i], hull.Vertices[index][i]);
                max[i] = Math.Max(max[i], hull.Vertices[index][i]);
            }
            return new(prepared, min, max);
        }

        internal double BoundsGap(ContactPart other)
        {
            double gap = double.NegativeInfinity;
            for (int i = 0; i < 3; i++)
                gap = Math.Max(gap, Math.Max(Min[i] - other.Max[i], other.Min[i] - Max[i]));
            return gap;
        }
    }

    internal static ContactFrame[] ImageHeadFrames(JsonElement setup, ManualB initialPose, double[]? angles,
        HolderPositions? explicitHolders)
    {
        var p = ReadSetup(setup);
        var geometry = new OsdTools.ContactSetup(p.InitialDeg, p.DesignDeg, p.CenterInX1Mm, p.ThicknessMm,
            explicitHolders);
        // The output OSDs are already node-local. Vary only the joint pose, never the file Matrix.
        return (angles ?? [p.InitialDeg]).Select(angle => angle == p.InitialDeg
            ? new ContactFrame(initialPose.FixedTransform, initialPose.AxisB, angle, initialPose.EffectiveDeg,
                explicitHolders is null ? null : new HolderFrames(initialPose.Lathe7, initialPose.Axial11))
            : HeadFrame(geometry, angle)).ToArray();
    }

    internal static ContactFrame HeadFrame(OsdTools.ContactSetup setup, double angle)
    {
        var input = new Setup(angle, setup.DesignDeg, setup.CenterInX1Mm, setup.ThicknessMm);
        if (setup.Holders is { } holders)
        {
            try
            {
                var placed = CalculateManualB(input, holders);
                return new(placed.FixedTransform, placed.AxisB, angle, placed.EffectiveDeg,
                    new(placed.Lathe7, placed.Axial11));
            }
            catch (McpException ex) when (ex.Message == "SWISS_B_RANGE")
            {
                // An overflowing tool offset must not prevent the original surface audit.
            }
        }
        var manual = CalculateManualB(input, HolderPositions.Default);
        return new(manual.FixedTransform, manual.AxisB, angle, manual.EffectiveDeg);
    }

    internal static double[]? PlaceHeadImage(double[] nodeToX1, double[]? local)
    {
        if (local is null) return null;
        // Some stock OSDs store a rotation computed in single precision as doubles.
        // Only the read-only preview can use this allowance. Keep the actual coefficients.
        bool strict = AssemblyTools.IsRigid(local);
        double floatTolerance = 4 * (MathF.BitIncrement(1f) - 1f);
        if (!strict)
        {
            if (!AssemblyTools.IsRigid(local, floatTolerance)) throw new McpException("OSD_SOURCE_MATRIX");
            for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                var value = local[4 * row + col];
                if ((float)value != value) throw new McpException("OSD_SOURCE_MATRIX");
            }
        }
        var placed = ApplyRotation(nodeToX1, local);
        if (!(strict ? AssemblyTools.IsRigid(placed) : AssemblyTools.IsRigid(placed, floatTolerance)))
            throw new McpException("POSE_MATRIX");
        return placed;
    }

    internal static (ContactPose Separation, ContactPose Overlap, bool Matches) CompareContacts(
        OsdTools.ContactSetup setup, HullContact.Hull[] fixedHulls, HullContact.Hull[] rotatingHulls,
        double separatedDeg, double overlapDeg, double toleranceMm, CancellationToken token)
    {
        return CompareContactFrames(fixedHulls, rotatingHulls, HeadFrame(setup, separatedDeg),
            HeadFrame(setup, overlapDeg), toleranceMm, token);
    }

    internal static (ContactPose Separation, ContactPose Overlap, bool Matches) CompareContactFrames(
        HullContact.Hull[] first, HullContact.Hull[] second, ContactFrame separatedFrame, ContactFrame overlapFrame,
        double toleranceMm, CancellationToken token)
    {
        long remainingWork = 80_000_000;
        var separation = MeasureContactFrame(first, second, separatedFrame, toleranceMm, token, ref remainingWork);
        var overlap = MeasureContactFrame(first, second, overlapFrame, toleranceMm, token, ref remainingWork);
        return (separation, overlap, separation.Status == "separated" && overlap.Status == "overlap");
    }

    internal static (ContactPart[] First, ContactPart[] Second) PlaceContactPair(HullContact.Hull[] first,
        HullContact.Hull[] second, ContactFrame frame, CancellationToken token)
    {
        ContactPart[] Place(HullContact.Hull[] hulls, double[] matrix) =>
            hulls.Select(hull => ContactPart.Create(new HullContact.Hull(
                hull.Vertices.Select(p => TransformPoint(matrix, p)).ToArray(), hull.Triangles), token)).ToArray();
        try
        {
            // A common translation cannot affect contact. Remove it before placing
            // either body so small differences survive a remote Base origin.
            double[] aPose = [.. frame.First], bPose = [.. frame.Second];
            for (int k = 3; k < 12; k += 4)
            {
                bPose[k] -= aPose[k];
                aPose[k] = 0;
            }
            return (Place(first, aPose), Place(second, bPose));
        }
        catch (InvalidDataException) { throw new McpException("CH_CONTACT_GEOMETRY"); }
    }

    internal static ContactPose MeasureContactFrame(HullContact.Hull[] first, HullContact.Hull[] second,
        ContactFrame frame, double toleranceMm, CancellationToken token, ref long remainingWork)
    {
        var (stationary, moving) = PlaceContactPair(first, second, frame, token);
        try
        {

            // A separated pair of boxes proves separation of their contents. An overlapping
            // pair of boxes alone never establishes contact. Test the convex hulls in that case.
            int tested = 0, skipped = 0, fixedIndex = -1, rotatingIndex = -1;
            double minimum = double.PositiveInfinity;
            string status = "separated";
            for (int i = 0; i < stationary.Length; i++)
            for (int j = 0; j < moving.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                var a = stationary[i];
                var b = moving[j];
                double gap = a.BoundsGap(b);
                if (!double.IsFinite(gap)) throw new McpException("CH_CONTACT_GEOMETRY");
                string pairStatus;
                if (gap > toleranceMm)
                {
                    pairStatus = "separated";
                    skipped++;
                }
                else
                {
                    var result = HullContact.Compare(a.Prepared, b.Prepared, toleranceMm, token, ref remainingWork);
                    gap = result.ProjectionMm;
                    pairStatus = result.Status;
                    tested++;
                }
                if (gap < minimum)
                {
                    minimum = gap;
                    status = pairStatus;
                    fixedIndex = i;
                    rotatingIndex = j;
                }
            }
            return new ContactPose(frame.Angle, frame.Effective, frame.First, frame.Second, status, minimum,
                fixedIndex, rotatingIndex, tested, skipped);
        }
        catch (InvalidDataException) { throw new McpException("CH_CONTACT_GEOMETRY"); }
    }
}
