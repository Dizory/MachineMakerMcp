namespace MachineMakerMcp;

internal static partial class ConveyorMotion
{
    private static TimeProgram BuildRouteProgram(List<Segment> route, double positionTolerance, double angleTolerance,
        CancellationToken token)
    {
        var knots = new List<TimeKnot> { new(0, Frame(route[0], 0)) };
        foreach (var segment in route)
        {
            token.ThrowIfCancellationRequested();
            var section = segment.Section;
            var inlet = Frame(segment, segment.Start);
            var prior = knots[^1].Frame;
            double gap = double.Hypot(double.Hypot(inlet.Position[0] - prior.Position[0],
                inlet.Position[1] - prior.Position[1]), inlet.Position[2] - prior.Position[2]);
            double yawGap = Math.Abs(inlet.Yaw - prior.Yaw) * (180 / Math.PI);
            if (gap > positionTolerance / 8 || yawGap > angleTolerance / 4)
                throw Error("routeAxis section joint exceeds approximation budget at " + section.Id);

            double start = segment.Start;
            double[] breaks = section.Grade == 0 ? [] :
                [segment.Start + section.Transition, segment.End - section.Transition];
            double curvature = section.Kind == "curvedBelt" ? 1 / section.Radius :
                section.Grade == 0 ? 0 : Math.Abs(section.Grade) / section.Transition;
            foreach (double finish in breaks.Where(d => d > segment.Start && d < segment.End).Distinct().Append(segment.End))
            {
                // A chord contributes at most one eighth of the position budget.
                double count = Math.Max(1, Math.Ceiling((finish - start) * Math.Sqrt(curvature / positionTolerance)));
                if (count > 4096 - knots.Count)
                    throw Error("routeAxis exceeds 4096 profile knots");
                for (int i = 1; i <= (int)count; i++)
                {
                    double distance = double.Lerp(start, finish, i / count);
                    if (distance <= knots[^1].Time)
                        throw Error("routeAxis profile exceeds distance resolution");
                    knots.Add(new(distance, Frame(segment, distance)));
                }
                start = finish;
            }
        }
        return new(route[^1].End, positionTolerance, angleTolerance, [knots.ToArray()], IsDistance: true);
    }
}
