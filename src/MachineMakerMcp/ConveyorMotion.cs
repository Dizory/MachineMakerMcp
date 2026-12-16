using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        [Description("Сценарий {startSectionId,times,fallbackSpeed?,loads,stationDwells?,axisMode?}. " +
            "startSectionId — первая секция расчётного маршрута. times — возрастающие секунды. " +
            "loads — [{id,startTime?,startDistance?,sourceId?,length,width,height?}], размеры в мм. " +
            "fallbackSpeed — мм/с вне зон, stationDwells — объект {ID станции: секунды}. " +
            "dynamics:{acceleration,deceleration,gap?,step?,sources?:[{id,distance?}],receiver?:{id,availableAt?,serviceTime?,capacity?}}. " +
            "axisMode для экспорта в XML: externalAxisPositions (по умолчанию) или routeAxis, либо timeAxis с допусками positionToleranceMm и angleToleranceDeg.")] JsonElement scenario,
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
    internal sealed record Segment(ConveyorRoute.Section Section, double Start, double Yaw)
    {
        internal double End => Start + Section.PathLength;
    }

    private sealed record Zone(string Id, double Start, double End, double Speed, double Stop, double Gap,
        bool Release, string? SensorId);

    private sealed record Station(string Id, double Position, double Dwell);
    private sealed record Sensor(string Id, double Position);
    internal sealed record Load(string Id, double StartTime, double Distance, double Length, double Width, double Height, string? Source = null);
    internal sealed record Phase(double EndTime, double StartTime, double Distance, double Speed, string State);
    internal sealed record LoadFrame(double[] Position, double[] Rotation, double Yaw, double Pitch);
    internal sealed record Placement(Load Load, LoadFrame InitialFrame);
    internal sealed record LoadPosition(string LoadId, string SectionId, double SectionDistance, double RouteDistance,
        double[] Position, double[] Rotation, double Speed, string State, string[] ActiveSensors, string[] Stations,
        [property: JsonIgnore] LoadFrame Frame);
    internal sealed record Sample(double Time, List<LoadPosition> Loads, List<object> Diagnostics);
    internal sealed record Result(string Schema, string Scope, double RouteLength, string[] Sections, List<Sample> Samples,
        [property: JsonIgnore] Placement[] Placements, [property: JsonIgnore] string AxisMode, [property: JsonIgnore] TimeProgram? Program);

    internal static Result Preview(JsonElement definition, JsonElement scenario, CancellationToken token,
        ConveyorRoute.Section[]? parsedSections = null)
    {
        token.ThrowIfCancellationRequested();
        var sections = (parsedSections ?? ConveyorRoute.Read(new("Conveyor preview", definition)))
            .ToDictionary(section => section.Id, StringComparer.Ordinal);
        var input = KinematicTree.Fields(scenario, "scenario", "startSectionId", "times", "fallbackSpeed", "loads", "stationDwells", "axisMode", "positionToleranceMm", "angleToleranceDeg", "dynamics");
        if (Encoding.UTF8.GetByteCount(scenario.GetRawText()) > 256 * 1024) throw Error("scenario exceeds 256 KiB");
        string first = Text(input["startSectionId"], "scenario.startSectionId");
        var successors = Collection(definition, "connections").ToDictionary(item => Name(item, "fromSectionId"), item => Name(item, "toSectionId"));
        var route = new List<Segment>();
        double end = 0, yaw = 0;
        for (string? id = first; id != null; id = successors.GetValueOrDefault(id))
        {
            if (!sections.TryGetValue(id, out var section)) throw Error("unknown section " + id);
            yaw = route.Count == 0 ? section.Yaw : yaw + Math.IEEERemainder(section.Yaw - yaw, Math.Tau);
            route.Add(new(section, end, yaw));
            end += section.PathLength;
            yaw += section.At(section.PathLength).Yaw;
        }
        string axisMode = KinematicTree.ReadText(input["axisMode"], "scenario.axisMode", "externalAxisPositions");
        if (axisMode is not ("externalAxisPositions" or "routeAxis" or "timeAxis"))
            throw Error("axisMode expects externalAxisPositions, routeAxis or timeAxis");

        double positionTolerance = Number(input["positionToleranceMm"], "positionToleranceMm", 5);
        double angleTolerance = Number(input["angleToleranceDeg"], "angleToleranceDeg", 12);
        bool approximateRoute = axisMode == "routeAxis" && (route.Count > 1 || route[0].Section.Grade != 0);
        if (input["positionToleranceMm"].ValueKind != JsonValueKind.Undefined ||
            input["angleToleranceDeg"].ValueKind != JsonValueKind.Undefined)
        {
            if (axisMode != "timeAxis" && !approximateRoute) throw Error("motion tolerances require timeAxis or a profiled routeAxis");
            if (positionTolerance <= 0 || angleTolerance is <= 0 or >= 180)
                throw Error("motion approximation requires positive tolerances and angleToleranceDeg < 180");
        }

        double fallback = Number(input["fallbackSpeed"], "scenario.fallbackSpeed", 0);
        var (zones, stations, sensors) = Devices(definition, input["stationDwells"], route);
        var dynamics = input["dynamics"].ValueKind == JsonValueKind.Undefined ? null :
            ReadDynamics(input["dynamics"], end);
        if (dynamics != null && axisMode == "timeAxis") throw Error("dynamics uses externalAxisPositions or routeAxis");
        var loadIds = new HashSet<string>(StringComparer.Ordinal);
        var loads = new List<Load>();
        foreach (var item in Array(input["loads"], 1, 32, "scenario.loads"))
        {
            var fields = KinematicTree.Fields(item, "load", "id", "startTime", "startDistance", "length", "width", "height", "sourceId");
            string id = Text(fields["id"], "load.id");
            if (!loadIds.Add(id)) throw Error("duplicate load ID " + id);
            double distance = Number(fields["startDistance"], id + ".startDistance", 0);
            string? sourceId = null;
            if (fields["sourceId"].ValueKind != JsonValueKind.Undefined)
            {
                sourceId = Text(fields["sourceId"], id + ".sourceId");
                if (dynamics == null || !dynamics.Sources.TryGetValue(sourceId, out distance) ||
                    fields["startDistance"].ValueKind != JsonValueKind.Undefined)
                    throw Error(id + ": sourceId requires a configured source and replaces startDistance");
            }
            if (distance > end) throw Error(id + ".startDistance lies beyond the route");
            double height = fields["height"].ValueKind == JsonValueKind.Undefined ? 50 : Positive(fields["height"], id + ".height");
            loads.Add(new(id, Number(fields["startTime"], id + ".startTime", 0), distance,
                Positive(fields["length"], id + ".length"), Positive(fields["width"], id + ".width"), height, sourceId));
        }

        var boundaries = route.Select(segment => segment.End)
            .Concat(zones.SelectMany(zone => new[] { zone.Start, zone.End, zone.Stop }))
            .Concat(stations.Select(station => station.Position)).Distinct().Order().ToArray();
        var stops = zones.Where(zone => !zone.Release).Select(zone => zone.Stop).ToHashSet();
        var dwells = stations.GroupBy(station => station.Position)
            .ToDictionary(group => group.Key, group => group.Sum(station => station.Dwell));
        var timelines = loads.ToDictionary(load => load.Id,
            load => dynamics == null ? Plan(load, boundaries, zones, stops, dwells, fallback, token) : []);
        var simulation = dynamics == null ? null : new DynamicsRun(dynamics, loads, boundaries, zones, stops, dwells, fallback);
        var cursors = loads.ToDictionary(load => load.Id, _ => 0);
        var samples = new List<Sample>();
        double previous = -1;
        foreach (var item in Array(input["times"], 1, 512, "scenario.times"))
        {
            token.ThrowIfCancellationRequested();
            double time = Number(item, "scenario.times");
            if (time <= previous) throw Error("scenario.times must be strictly increasing");
            previous = time;
            var positions = new List<LoadPosition>();
            var diagnostics = new List<object>();
            var occupied = new List<(Load Load, double Position)>();
            simulation?.Advance(time, token);
            foreach (var load in loads)
            {
                if (time < load.StartTime) continue;
                double distance, speed;
                string state;
                if (simulation != null)
                {
                    (distance, speed, state) = simulation.Position(load, time);
                    if (state == "waitingSource")
                    {
                        diagnostics.Add(new { code = state, loadId = load.Id, sourceId = load.Source });
                        continue;
                    }
                }
                else
                {
                    var timeline = timelines[load.Id];
                    int index = cursors[load.Id];
                    while (time >= timeline[index].EndTime) index++;
                    cursors[load.Id] = index;
                    var phase = timeline[index];
                    distance = Math.Min(end, phase.Distance + (time - phase.StartTime) * phase.Speed);
                    (speed, state) = (phase.Speed, phase.State);
                }
                if (simulation != null && state is ("waitingReceiver" or "finished"))
                    diagnostics.Add(new { code = state == "finished" ? "received" : state,
                        loadId = load.Id, receiverId = simulation.ReceiverId });
                var segment = AtDistance(distance);
                var frame = Frame(segment, distance);
                if (state != "finished")
                {
                    occupied.Add((load, distance));
                    if (load.Width > segment.Section.Width)
                        diagnostics.Add(new { code = "loadWiderThanSection", loadId = load.Id, sectionId = segment.Section.Id });
                }
                positions.Add(new(load.Id, segment.Section.Id, distance - segment.Start, distance,
                    frame.Position, frame.Rotation, speed, state,
                    sensors.Where(sensor => state != "finished" &&
                        Math.Abs(sensor.Position - distance) <= load.Length / 2).Select(sensor => sensor.Id).Distinct().ToArray(),
                    stations.Where(station => state != "finished" &&
                        Math.Abs(station.Position - distance) <= load.Length / 2).Select(station => station.Id).ToArray(),
                    frame));
            }
            CheckSpacing(occupied, zones, diagnostics);
            samples.Add(new(time, positions, diagnostics));
        }
        var placements = loads.Select(load => new Placement(load, Frame(AtDistance(load.Distance), load.Distance))).ToArray();
        return new("mm.conveyor-motion/1", "kinematicPreview", end, route.Select(segment => segment.Section.Id).ToArray(),
            samples, placements, axisMode, axisMode == "timeAxis"
                ? BuildTimeProgram(route, placements, timelines, previous, positionTolerance, angleTolerance, token)
                : approximateRoute ? BuildRouteProgram(route, positionTolerance, angleTolerance, token) : null);

        Segment AtDistance(double distance) => route.FirstOrDefault(candidate => distance < candidate.End) ?? route[^1];
    }

    private static LoadFrame Frame(Segment segment, double distance)
    {
        var frame = segment.Section.At(Math.Clamp(distance - segment.Start, 0, segment.Section.PathLength));
        var (sin, cos) = Math.SinCos(segment.Section.Yaw);
        var origin = segment.Section.Position;
        double[] position = [origin.X + frame.Center.X * cos - frame.Center.Y * sin,
            origin.Y + frame.Center.X * sin + frame.Center.Y * cos, origin.Z + frame.Center.Z];
        var (sy, cy) = Math.SinCos((segment.Section.Yaw + frame.Yaw) / 2);
        var (sp, cp) = Math.SinCos(frame.Pitch / 2);
        return new(position, [cy * sp, sy * sp, sy * cp, cy * cp], segment.Yaw + frame.Yaw, frame.Pitch);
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
