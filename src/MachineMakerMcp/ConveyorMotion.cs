using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class ConveyorMotionTools
{
    [McpServerTool(Name = "preview_conveyor_motion", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Автономно рассчитывает движение грузов по ConveyorDefinition v1 для заданных моментов времени.")]
    public static string PreviewConveyorMotion(
        [Description("Существующее определение секционного конвейера ConveyorDefinition v1.")] JsonElement definition,
        [Description("Сценарий {startSectionId,times,fallbackSpeed?,loads,stationDwells?}. " +
            "startSectionId — первая секция расчётного маршрута. times — возрастающие секунды. " +
            "loads — [{id,startTime?,startDistance?,length,width}], размеры в мм. " +
            "fallbackSpeed — мм/с вне зон, stationDwells — объект {ID станции: секунды}.")] JsonElement scenario,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return JsonSerializer.Serialize(ConveyorMotion.Preview(definition, scenario, cancellationToken), JsonSerializerOptions.Web);
        }
        catch (InvalidDataException ex) { throw new McpException(ex.Message); }
    }
}

internal static partial class ConveyorMotion
{
    private sealed record Segment(ConveyorRoute.Section Section, double Start)
    {
        internal double End => Start + Section.PathLength;
    }

    private sealed record Zone(string Id, double Start, double End, double Speed, double Stop, double Gap,
        bool Release, string? SensorId);

    private sealed record Station(string Id, double Position, double Dwell);
    private sealed record Sensor(string Id, double Position);
    private sealed record Load(string Id, double StartTime, double Distance, double Length, double Width);
    private sealed record Phase(double EndTime, double StartTime, double Distance, double Speed, string State);

    internal static object Preview(JsonElement definition, JsonElement scenario, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var sections = ConveyorRoute.Read(new("Conveyor preview", definition)).ToDictionary(section => section.Id, StringComparer.Ordinal);
        var input = KinematicTree.Fields(scenario, "scenario", "startSectionId", "times", "fallbackSpeed", "loads", "stationDwells");
        string first = Text(input["startSectionId"], "scenario.startSectionId");
        var successors = Collection(definition, "connections").ToDictionary(item => Name(item, "fromSectionId"), item => Name(item, "toSectionId"));
        var route = new List<Segment>();
        double end = 0;
        for (string? id = first; id != null; id = successors.GetValueOrDefault(id))
        {
            if (!sections.TryGetValue(id, out var section)) throw Error("unknown section " + id);
            route.Add(new(section, end));
            end += section.PathLength;
        }

        double fallback = Number(input["fallbackSpeed"], "scenario.fallbackSpeed", 0);
        var (zones, stations, sensors) = Devices(definition, input["stationDwells"], route);
        var loadIds = new HashSet<string>(StringComparer.Ordinal);
        var loads = new List<Load>();
        foreach (var item in Array(input["loads"], 1, 32, "scenario.loads"))
        {
            var fields = KinematicTree.Fields(item, "load", "id", "startTime", "startDistance", "length", "width");
            string id = Text(fields["id"], "load.id");
            if (!loadIds.Add(id)) throw Error("duplicate load ID " + id);
            double distance = Number(fields["startDistance"], id + ".startDistance", 0);
            if (distance > end) throw Error(id + ".startDistance lies beyond the route");
            loads.Add(new(id, Number(fields["startTime"], id + ".startTime", 0), distance,
                Positive(fields["length"], id + ".length"), Positive(fields["width"], id + ".width")));
        }

        var boundaries = route.Select(segment => segment.End)
            .Concat(zones.SelectMany(zone => new[] { zone.Start, zone.End, zone.Stop }))
            .Concat(stations.Select(station => station.Position)).Distinct().Order().ToArray();
        var stops = zones.Where(zone => !zone.Release).Select(zone => zone.Stop).ToHashSet();
        var dwells = stations.GroupBy(station => station.Position)
            .ToDictionary(group => group.Key, group => group.Sum(station => station.Dwell));
        var timelines = loads.ToDictionary(load => load.Id,
            load => Plan(load, boundaries, zones, stops, dwells, fallback, token));
        var cursors = loads.ToDictionary(load => load.Id, _ => 0);
        var samples = new List<object>();
        double previous = -1;
        foreach (var item in Array(input["times"], 1, 512, "scenario.times"))
        {
            token.ThrowIfCancellationRequested();
            double time = Number(item, "scenario.times");
            if (time <= previous) throw Error("scenario.times must be strictly increasing");
            previous = time;
            var positions = new List<object>();
            var diagnostics = new List<object>();
            var occupied = new List<(Load Load, double Position)>();
            foreach (var load in loads)
            {
                if (time < load.StartTime) continue;
                var timeline = timelines[load.Id];
                int index = cursors[load.Id];
                while (time >= timeline[index].EndTime) index++;
                cursors[load.Id] = index;
                var phase = timeline[index];
                double distance = Math.Min(end, phase.Distance + (time - phase.StartTime) * phase.Speed);
                var segment = route.FirstOrDefault(candidate => distance < candidate.End) ?? route[^1];
                var frame = segment.Section.At(distance - segment.Start);
                var (sin, cos) = Math.SinCos(segment.Section.Yaw);
                var origin = segment.Section.Position;
                var position = new[] { origin.X + frame.Center.X * cos - frame.Center.Y * sin,
                    origin.Y + frame.Center.X * sin + frame.Center.Y * cos, origin.Z + frame.Center.Z };
                var (sy, cy) = Math.SinCos((segment.Section.Yaw + frame.Yaw) / 2);
                var (sp, cp) = Math.SinCos(frame.Pitch / 2);
                if (phase.State != "finished")
                {
                    occupied.Add((load, distance));
                    if (load.Width > segment.Section.Width)
                        diagnostics.Add(new { code = "loadWiderThanSection", loadId = load.Id, sectionId = segment.Section.Id });
                }
                positions.Add(new
                {
                    loadId = load.Id, sectionId = segment.Section.Id, sectionDistance = distance - segment.Start,
                    routeDistance = distance, position, rotation = new[] { cy * sp, sy * sp, sy * cp, cy * cp },
                    speed = phase.Speed, state = phase.State,
                    activeSensors = sensors.Where(sensor => phase.State != "finished" &&
                        Math.Abs(sensor.Position - distance) <= load.Length / 2).Select(sensor => sensor.Id).Distinct().ToArray(),
                    stations = stations.Where(station => phase.State != "finished" &&
                        Math.Abs(station.Position - distance) <= load.Length / 2).Select(station => station.Id).ToArray()
                });
            }
            CheckSpacing(occupied, zones, diagnostics);
            samples.Add(new { time, loads = positions, diagnostics });
        }
        return new { schema = "mm.conveyor-motion/1", scope = "kinematicPreview", routeLength = end,
            sections = route.Select(segment => segment.Section.Id).ToArray(), samples };
    }

    private static List<Phase> Plan(Load load, double[] boundaries, List<Zone> zones, HashSet<double> stops,
        Dictionary<double, double> dwells, double fallback, CancellationToken token)
    {
        double time = load.StartTime, position = load.Distance;
        var timeline = new List<Phase>();
        int zoneIndex = 0;
        foreach (double next in boundaries.Where(value => value > load.Distance).Append(double.PositiveInfinity))
        {
            token.ThrowIfCancellationRequested();
            if (stops.Contains(position)) { Add(double.PositiveInfinity, 0, "held"); return timeline; }
            double dwell = dwells.GetValueOrDefault(position);
            if (dwell > 0) Add(time + dwell, 0, "stationDwell");
            if (double.IsPositiveInfinity(next)) { Add(next, 0, "finished"); return timeline; }
            while (zoneIndex < zones.Count && zones[zoneIndex].End <= position) zoneIndex++;
            double speed = zoneIndex < zones.Count && zones[zoneIndex].Start <= position ? zones[zoneIndex].Speed : fallback;
            if (speed == 0) { Add(double.PositiveInfinity, 0, "unpowered"); return timeline; }
            Add(time + (next - position) / speed, speed, "moving");
            position = next;
        }
        return timeline;

        void Add(double until, double speed, string state)
        {
            if (state is "moving" or "stationDwell" && (!double.IsFinite(until) || until <= time))
                throw Error("elapsed time exceeds numeric resolution for load " + load.Id);
            timeline.Add(new(until, time, position, speed, state));
            time = until;
        }
    }

    private static void CheckSpacing(List<(Load Load, double Position)> occupied, List<Zone> zones, List<object> diagnostics)
    {
        for (int i = 0; i < occupied.Count; i++)
        for (int j = i + 1; j < occupied.Count; j++)
        {
            var (first, a) = occupied[i];
            var (second, b) = occupied[j];
            double spacing = Math.Abs(a - b) - (first.Length + second.Length) / 2;
            if (spacing < 0)
                diagnostics.Add(new { code = "routeFootprintOverlap", loadIds = new[] { first.Id, second.Id }, spacing });
            else
            {
                double midpoint = (a + b) / 2;
                double gap = zones.FirstOrDefault(zone => zone.Start <= midpoint && midpoint < zone.End)?.Gap ?? 0;
                if (spacing < gap)
                    diagnostics.Add(new { code = "zoneGapViolation", loadIds = new[] { first.Id, second.Id }, spacing, requiredGap = gap });
            }
        }
    }
}
