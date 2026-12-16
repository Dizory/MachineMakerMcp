using System.Text.Json;

namespace MachineMakerMcp;

internal static partial class ConveyorMotion
{
    private static (List<Zone> Zones, List<Station> Stations, List<Sensor> Sensors) Devices(
        JsonElement definition, JsonElement stationDwells, List<Segment> route)
    {
        var segments = route.ToDictionary(segment => segment.Section.Id, StringComparer.Ordinal);
        var drives = Collection(definition, "drives").ToDictionary(item => Name(item, "id"), StringComparer.Ordinal);
        var sensorsById = Collection(definition, "sensors").ToDictionary(item => Name(item, "id"), StringComparer.Ordinal);
        var requested = ReadDwells(stationDwells);
        var zones = new List<Zone>();
        var stations = new List<Station>();
        var sensors = new List<Sensor>();
        foreach (var item in Collection(definition, "zones"))
        {
            string sectionId = Name(item, "sectionId");
            if (!segments.TryGetValue(sectionId, out var segment)) continue;
            string id = Name(item, "id");
            double start = LocalPosition(item, "start", segment, id);
            double end = LocalPosition(item, "end", segment, id);
            double stop = LocalPosition(item, "stopPosition", segment, id, end);
            if (start >= end || stop < start || stop > end) throw Error(id + ": expected start < end and stopPosition within the zone");
            string driveId = Name(item, "driveId");
            if (!drives.TryGetValue(driveId, out var drive)) throw Error(id + ": unknown drive " + driveId);
            double speed = Number(Property(drive, "workingSpeed"), driveId + ".workingSpeed");
            speed = Math.Min(speed, Number(Property(drive, "speedLimit"), driveId + ".speedLimit", speed));
            bool release = Property(item, "releaseEnabled").ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Error(id + ".releaseEnabled must be a Boolean")
            };
            var sensorProperty = Property(item, "sensorId");
            string? sensorId = sensorProperty.ValueKind switch
            {
                JsonValueKind.Undefined => null,
                JsonValueKind.String => sensorProperty.GetString(),
                _ => throw Error(id + ".sensorId must be a string")
            };
            if (sensorId == "") sensorId = null;
            if (sensorId != null && (!sensorsById.TryGetValue(sensorId, out var sensor) ||
                Name(sensor, "sectionId") != sectionId))
                throw Error(id + ": sensorId must refer to a sensor on the same section");
            zones.Add(new(id, segment.Start + start, segment.Start + end, speed, segment.Start + stop,
                Number(Property(item, "gap"), id + ".gap", 0), release, sensorId));
        }
        zones.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < zones.Count; i++)
            if (zones[i].Start < zones[i - 1].End)
                throw Error(zones[i - 1].Id + " and " + zones[i].Id + ": overlapping speed zones");

        var linkedStops = zones.Where(zone => zone.SensorId != null).ToLookup(zone => zone.SensorId!, zone => zone.Stop);
        foreach (var (id, sensor) in sensorsById)
        {
            if (!segments.TryGetValue(Name(sensor, "sectionId"), out var segment)) continue;
            if (Property(sensor, "position").ValueKind != JsonValueKind.Undefined)
                sensors.Add(new(id, segment.Start + LocalPosition(sensor, "position", segment, id)));
            else
            {
                foreach (double stop in linkedStops[id].Distinct())
                    sensors.Add(new(id, stop));
            }
        }

        foreach (var item in Collection(definition, "stations"))
        {
            string id = Name(item, "id");
            if (!segments.TryGetValue(Name(item, "sectionId"), out var segment)) continue;
            bool configured = requested.Remove(id, out double dwell);
            if (!configured && Property(item, "position").ValueKind == JsonValueKind.Undefined) continue;
            stations.Add(new(id, segment.Start + LocalPosition(item, "position", segment, id), dwell));
        }
        if (requested.Count != 0) throw Error("stationDwells refers to an unknown station on the route: " + requested.Keys.First());
        return (zones, stations, sensors);
    }

    private static Dictionary<string, double> ReadDwells(JsonElement value)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (value.ValueKind == JsonValueKind.Undefined) return result;
        if (value.ValueKind != JsonValueKind.Object) throw Error("stationDwells must be an object");
        foreach (var property in value.EnumerateObject())
            if (!result.TryAdd(property.Name, Number(property.Value, "stationDwells." + property.Name)))
                throw Error("duplicate stationDwells key " + property.Name);
        return result;
    }

    private static double LocalPosition(JsonElement item, string key, Segment segment, string id, double? fallback = null)
    {
        double value = Number(Property(item, key), id + "." + key, fallback);
        if (value > segment.Section.PathLength) throw Error(id + "." + key + " lies beyond its section");
        return value;
    }

    private static IEnumerable<JsonElement> Collection(JsonElement owner, string key) =>
        owner.TryGetProperty(key, out var value) ? value.EnumerateArray().ToArray() : [];

    private static JsonElement.ArrayEnumerator Array(JsonElement value, int min, int max, string path)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < min || value.GetArrayLength() > max)
            throw Error(path + $" must contain {min}–{max} entries");
        return value.EnumerateArray();
    }

    private static JsonElement Property(JsonElement owner, string key) => owner.TryGetProperty(key, out var value) ? value : default;

    private static string Name(JsonElement owner, string key) => Text(Property(owner, key), key);

    private static string Text(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 128 } text &&
        !string.IsNullOrWhiteSpace(text) ? text : throw Error(path + " must be a nonempty ID");

    private static double Number(JsonElement value, string path, double? fallback = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && fallback.HasValue) return fallback.Value;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double n) || !double.IsFinite(n) || n < 0)
            throw Error(path + " must be a finite nonnegative number");
        return n;
    }

    private static double Positive(JsonElement value, string path)
    {
        double number = Number(value, path);
        if (number <= 0) throw Error(path + " must be positive");
        return number;
    }

    private static InvalidDataException Error(string message) => new("CONVEYOR_MOTION_INPUT: " + message);
}
