using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissHeadMeasurements
{
    private const double AxisTolerance = 1e-8;
    private const double ToleranceMm = 0.001;
    private static readonly string[] Axes = ["x1Mm", "y1Mm", "bDeg"];
    private static readonly string[] Anchors = ["F0", "F1", "F3", "R5"];

    internal static object Compare(JsonElement measurements, JsonElement reference)
    {
        var input = ReadObject(measurements, "frame", "units", "manifestSha256", "steps");
        if (ReadString(input["frame"]) != "Base" || ReadString(input["units"]) != "mm" ||
            ReadString(input["manifestSha256"]) != reference.GetProperty("manifestSha256").GetString())
            throw Invalid();

        var rows = input["steps"];
        var referenceRows = reference.GetProperty("steps");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != referenceRows.GetArrayLength())
            throw Invalid();

        var fixedPoints = ReadObject(reference.GetProperty("fixedInX1Mm"), "F0", "F1", "F3");
        var observations = new Dictionary<string, Point>[rows.GetArrayLength()];
        for (var i = 0; i < observations.Length; i++)
        {
            var row = ReadObject(rows[i], "x1Mm", "y1Mm", "bDeg", "points");
            foreach (var axis in Axes)
                if (Math.Abs(ReadNumber(row[axis]) - referenceRows[i].GetProperty(axis).GetDouble()) > AxisTolerance)
                    throw Invalid();

            var points = ReadObject(row["points"], Anchors);
            observations[i] = points.ToDictionary(entry => entry.Key, entry => ReadPoint(entry.Value));
        }

        var differences = new List<object>();
        var result = new Dictionary<string, object>
        {
            ["matches"] = false,
            ["toleranceMm"] = ToleranceMm,
            ["differences"] = differences,
            ["absoluteHomeChecked"] = false,
            ["camVerified"] = false,
            ["motionChecked"] = false,
            ["chChecked"] = false
        };

        void Check(int step, string field, Point actual, Point expected)
        {
            var errorMm = Subtract(actual, expected).Length();
            if (errorMm > ToleranceMm)
                differences.Add(new { step, field, expected = expected.ToArray(), actual = actual.ToArray(), errorMm });
        }

        // The control pins X1 +X to Base +X. Fit the remaining roll only at the first checkpoint.
        var first = observations[0];
        var fixedOrigin = ReadPoint(fixedPoints["F0"]);
        Check(0, "F1FromF0InBaseMm", Subtract(first["F1"], first["F0"]),
            Subtract(ReadPoint(fixedPoints["F1"]), fixedOrigin));

        var (dx, dy, dz) = Subtract(first["F3"], first["F0"]);
        var span = double.Hypot(dy, dz);
        Check(0, "F3FromF0InX1Mm", new Point(dx, span, 0), Subtract(ReadPoint(fixedPoints["F3"]), fixedOrigin));
        if (differences.Count != 0)
            return result;

        var cosine = dy / span;
        var sine = dz / span;
        Point InX1(Point delta) =>
            new(delta.X, cosine * delta.Y + sine * delta.Z, -sine * delta.Y + cosine * delta.Z);

        for (var i = 0; i < observations.Length; i++)
        {
            var points = observations[i];
            var target = referenceRows[i];
            Check(i, "r5FromF0InX1Mm", InX1(Subtract(points["R5"], points["F0"])),
                ReadPoint(target.GetProperty("r5FromF0InX1Mm")));
            if (i == 0)
                continue;

            var previous = observations[i - 1];
            var expectedFixedDelta = ReadPoint(target.GetProperty("fixedDeltaInBaseMm"));
            foreach (var name in fixedPoints.Keys)
                Check(i, name + "DeltaInBaseMm", Subtract(points[name], previous[name]), expectedFixedDelta);

            var delta = Subtract(points["R5"], previous["R5"]);
            if (target.TryGetProperty("r5DeltaInBaseMm", out var expectedBaseDelta))
                Check(i, "r5DeltaInBaseMm", delta, ReadPoint(expectedBaseDelta));
            else
            {
                Check(i, "r5DeltaInX1Mm", InX1(delta), ReadPoint(target.GetProperty("r5DeltaInX1Mm")));
                result["r5ChordMm"] = delta.Length();
            }
        }

        result["matches"] = differences.Count == 0;
        return result;
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement value, params string[] keys)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != keys.Length)
            throw Invalid();
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!keys.Contains(property.Name) || !properties.TryAdd(property.Name, property.Value))
                throw Invalid();
        return properties;
    }

    private static string ReadString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Invalid();

    private static double ReadNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : throw Invalid();

    private static Point ReadPoint(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Invalid();
        return new Point(ReadNumber(value[0]), ReadNumber(value[1]), ReadNumber(value[2]));
    }

    private static Point Subtract(Point point, Point origin) =>
        new(point.X - origin.X, point.Y - origin.Y, point.Z - origin.Z);

    private static McpException Invalid() => new("SWISS_MEASUREMENTS_INVALID");

    private readonly record struct Point(double X, double Y, double Z)
    {
        internal double[] ToArray() => [X, Y, Z];

        internal double Length()
        {
            var length = double.Hypot(double.Hypot(X, Y), Z);
            return double.IsFinite(length) ? length : throw Invalid();
        }
    }
}
