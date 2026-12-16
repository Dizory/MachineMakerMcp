namespace MachineMakerMcp;

internal static partial class ConveyorMotion
{
    internal sealed record TimeKnot(double Time, LoadFrame Frame);
    internal sealed record TimeProgram(double End, double PositionTolerance, double AngleTolerance, TimeKnot[][] Tracks,
        bool IsDistance = false);

    private static TimeProgram BuildTimeProgram(List<Segment> route, Placement[] placements,
        Dictionary<string, List<Phase>> timelines, double end, double positionTolerance, double angleTolerance,
        CancellationToken token)
    {
        if (end <= 0) throw Error("timeAxis requires a positive final sample time");
        var tracks = new TimeKnot[placements.Length][];
        for (int i = 0; i < placements.Length; i++)
        {
            var placement = placements[i];
            var knots = new List<TimeKnot> { new(0, placement.InitialFrame) };
            foreach (var phase in timelines[placement.Load.Id])
            {
                token.ThrowIfCancellationRequested();
                if (phase.StartTime >= end) break;
                double until = Math.Min(phase.EndTime, end);
                var segment = route.FirstOrDefault(segment => phase.Distance < segment.End) ?? route[^1];
                var section = segment.Section;
                var frame = Frame(segment, phase.Distance);
                Add(phase.StartTime, frame);
                if (phase.Speed == 0)
                {
                    Add(until, frame);
                    continue;
                }

                double distanceAtEnd = Math.Min(segment.End, phase.Distance + (until - phase.StartTime) * phase.Speed);
                double start = phase.Distance;
                double[] breaks = section.Grade == 0 ? [] : new[]
                    { segment.Start + section.Transition, segment.End - section.Transition };
                double curvature = section.Kind == "curvedBelt" ? 1 / section.Radius :
                    section.Grade == 0 ? 0 : Math.Abs(section.Grade) / section.Transition;
                foreach (double finish in breaks.Where(d => d > start && d < distanceAtEnd).Distinct().Append(distanceAtEnd))
                {
                    // For arc-length parameterization the second derivative norm equals curvature.
                    // Subdivide until the chord error consumes at most one quarter of the budget.
                    double span = finish - start;
                    double subdivisions = Math.Max(1, Math.Ceiling(span * Math.Sqrt(curvature / (2 * positionTolerance))));
                    if (subdivisions > 4096 - knots.Count)
                        throw Error("timeAxis exceeds 4096 motion knots for load " + placement.Load.Id);
                    for (int j = 1; j <= (int)subdivisions; j++)
                    {
                        double distance = double.Lerp(start, finish, j / subdivisions);
                        double time = j == subdivisions && finish == distanceAtEnd ? until :
                            phase.StartTime + (distance - phase.Distance) / phase.Speed;
                        if (time <= knots[^1].Time || time > until)
                            throw Error("timeAxis knot exceeds time resolution for load " + placement.Load.Id);
                        Add(time, Frame(segment, distance));
                    }
                    start = finish;
                }
            }
            Add(end, knots[^1].Frame);
            tracks[i] = knots.ToArray();

            void Add(double time, LoadFrame frame)
            {
                if (knots[^1].Time == time) return;
                if (knots.Count == 4096)
                    throw Error("timeAxis exceeds 4096 motion knots for load " + placement.Load.Id);
                knots.Add(new(time, frame));
            }
        }
        return new(end, positionTolerance, angleTolerance, tracks);
    }
}
