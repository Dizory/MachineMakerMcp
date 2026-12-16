using System.Text.Json;

namespace MachineMakerMcp;

internal static partial class ConveyorMotion
{
    private sealed record Receiver(string Id, double AvailableAt, double ServiceTime, int Capacity);
    private sealed record Dynamics(double Acceleration, double Deceleration, double Gap, double Step,
        Dictionary<string, double> Sources, Receiver Receiver);

    private static Dynamics ReadDynamics(JsonElement input, double end)
    {
        var fields = KinematicTree.Fields(input, "dynamics", "acceleration", "deceleration", "gap", "step",
            "sources", "receiver");
        double Scale(JsonElement value, string key)
        {
            double result = Positive(value, "dynamics." + key);
            return result is >= 0.001 and <= 1_000_000 ? result : throw Error(key + " must be in [0.001, 1000000]");
        }

        double step = Number(fields["step"], "dynamics.step", 0.02);
        if (step is < 0.005 or > 0.1) throw Error("dynamics.step must be in [0.005, 0.1] s");
        double gap = Number(fields["gap"], "dynamics.gap", 0);
        if (gap > 1_000_000) throw Error("dynamics.gap exceeds 1000000 mm");
        var sources = new Dictionary<string, double>(StringComparer.Ordinal);
        if (fields["sources"].ValueKind != JsonValueKind.Undefined)
        {
            foreach (var value in Array(fields["sources"], 0, 32, "dynamics.sources"))
            {
                var source = KinematicTree.Fields(value, "source", "id", "distance");
                string id = Text(source["id"], "source.id");
                double distance = Number(source["distance"], "source.distance", 0);
                if (distance >= end || !sources.TryAdd(id, distance))
                    throw Error("each source must have a unique ID and lie before the route end");
            }
        }

        Receiver receiver = new("Outlet", 0, 0, 32);
        if (fields["receiver"].ValueKind != JsonValueKind.Undefined)
        {
            var sink = KinematicTree.Fields(fields["receiver"], "receiver", "id", "availableAt", "serviceTime", "capacity");
            double capacity = Number(sink["capacity"], "receiver.capacity", 32);
            if (capacity > 32 || capacity != Math.Truncate(capacity)) throw Error("receiver.capacity must be an integer in [0, 32]");
            receiver = new(Text(sink["id"], "receiver.id"), Number(sink["availableAt"], "receiver.availableAt", 0),
                Number(sink["serviceTime"], "receiver.serviceTime", 0), (int)capacity);
        }
        return new(Scale(fields["acceleration"], "acceleration"), Scale(fields["deceleration"], "deceleration"),
            gap, step, sources, receiver);
    }

    private sealed class DynamicsRun
    {
        private const double DistanceTolerance = 1e-8;
        private const double TimeTolerance = 1e-10;
        private const double SpeedTolerance = 1e-8;
        private readonly Dynamics settings;
        private readonly Dictionary<string, Carrier> carriers;
        private readonly Carrier[] arrivals;
        private readonly List<Carrier> active = [];
        private readonly TravelLimit[] limits;
        private readonly RouteStop[] stops;
        private readonly double gap;
        private readonly double end;
        private double availableAt;
        private int received;
        private int tick = -1;

        private sealed record TravelLimit(double Distance, double Speed, double TailSquared);
        private sealed record RouteStop(double Distance, bool Hold, double Dwell);

        private sealed class Carrier(Load load)
        {
            internal Load Load { get; } = load;
            internal bool Admitted { get; set; }
            internal string State { get; set; } = "waitingSource";
            internal double Distance { get; set; } = load.Distance;
            internal double Speed { get; set; }
            internal double Acceleration { get; set; }
            internal int Stop { get; set; }
            internal double ReleaseTime { get; set; }
        }

        internal DynamicsRun(Dynamics settings, List<Load> loads, double[] boundaries, List<Zone> zones,
            HashSet<double> holds, Dictionary<double, double> dwells, double fallback)
        {
            this.settings = settings;
            end = boundaries[^1];
            if (loads.Any(load => load.Length is < 0.0001 or > 1_000_000))
                throw Error("dynamics load lengths must be in [0.0001, 1000000] mm");
            if (fallback > 1_000_000 || zones.Any(zone => zone.Speed > 1_000_000 || zone.Gap > 1_000_000))
                throw Error("dynamics zone speeds and gaps must not exceed 1000000");
            gap = Math.Max(settings.Gap, zones.Select(zone => zone.Gap).DefaultIfEmpty().Max());
            carriers = loads.ToDictionary(load => load.Id, load => new Carrier(load), StringComparer.Ordinal);
            arrivals = carriers.Values.OrderBy(carrier => carrier.Load.StartTime)
                .ThenByDescending(carrier => carrier.Load.Distance).ToArray();
            availableAt = settings.Receiver.AvailableAt;

            var points = boundaries.Prepend(0).Distinct().ToArray();
            var routeStops = new List<RouteStop>();
            limits = new TravelLimit[points.Length];
            for (int i = points.Length - 1; i >= 0; i--)
            {
                double position = points[i];
                double speed = position == end ? 0 :
                    zones.FirstOrDefault(zone => zone.Start <= position && position < zone.End)?.Speed ?? fallback;
                if (position != end && speed == 0) holds.Add(position);
                if (position == end || holds.Contains(position) || dwells.GetValueOrDefault(position) > 0)
                    routeStops.Add(new(position, holds.Contains(position), dwells.GetValueOrDefault(position)));
                double tail = i == points.Length - 1 ? 0 :
                    limits[i + 1].TailSquared + 2 * settings.Deceleration * (points[i + 1] - position);
                limits[i] = new(position, speed, Math.Min(speed * speed, tail));
            }
            stops = routeStops.OrderBy(stop => stop.Distance).ToArray();
        }

        internal string ReceiverId => settings.Receiver.Id;

        internal void Advance(double time, CancellationToken token)
        {
            if (time / settings.Step > 120_000) throw Error("dynamics exceeds 120000 integration steps");
            while ((tick + 1) * settings.Step <= time + TimeTolerance)
            {
                token.ThrowIfCancellationRequested();
                if (tick >= 0)
                {
                    foreach (var carrier in active)
                        (carrier.Distance, carrier.Speed) = Move(carrier, carrier.Acceleration, settings.Step);
                }
                tick++;
                Tick(tick * settings.Step);
            }
        }

        internal (double Distance, double Speed, string State) Position(Load load, double time)
        {
            var carrier = carriers[load.Id];
            var (distance, speed) = Move(carrier, carrier.Acceleration, Math.Max(0, time - tick * settings.Step));
            return (distance, speed, carrier.State);
        }

        private void Tick(double time)
        {
            foreach (var carrier in arrivals)
            {
                if (carrier.Admitted || carrier.Load.StartTime > time + TimeTolerance) continue;
                int index = active.FindIndex(other => other.Distance <= carrier.Distance);
                if (index < 0) index = active.Count;
                if (index > 0 && carrier.Distance > FollowingLimit(active[index - 1], carrier)) continue;
                if (index < active.Count)
                {
                    var follower = active[index];
                    // Insertion makes the standing new load an immediate barrier.
                    double stoppingDistance = follower.Speed * follower.Speed / (2 * settings.Deceleration);
                    if (follower.Distance + stoppingDistance > FollowingLimit(carrier, follower)) continue;
                }
                carrier.Admitted = true;
                carrier.Stop = System.Array.FindIndex(stops, stop => stop.Distance >= carrier.Distance);
                active.Insert(index, carrier);
            }

            Carrier? leader = null;
            for (int i = 0; i < active.Count;)
            {
                var carrier = active[i];
                var stop = stops[carrier.Stop];
                if (stop.Distance - carrier.Distance <= DistanceTolerance && carrier.Speed <= SpeedTolerance &&
                    (leader == null || stop.Distance <= FollowingLimit(leader, carrier)))
                {
                    carrier.Distance = stop.Distance;
                    carrier.Speed = carrier.Acceleration = 0;
                    if (stop.Hold)
                    {
                        carrier.State = "held";
                        leader = carrier;
                        i++;
                        continue;
                    }
                    if (carrier.State != "stationDwell" && carrier.State != "waitingReceiver" && stop.Dwell > 0)
                    {
                        carrier.State = "stationDwell";
                        carrier.ReleaseTime = time + stop.Dwell;
                    }
                    if (time + TimeTolerance < carrier.ReleaseTime)
                    {
                        leader = carrier;
                        i++;
                        continue;
                    }
                    if (stop.Distance == end)
                    {
                        carrier.State = "waitingReceiver";
                        if (received < settings.Receiver.Capacity && time + TimeTolerance >= availableAt)
                        {
                            availableAt = time + settings.Receiver.ServiceTime;
                            received++;
                            carrier.State = "finished";
                            active.RemoveAt(i);
                            continue;
                        }
                        leader = carrier;
                        i++;
                        continue;
                    }
                    stop = stops[++carrier.Stop];
                }

                double barrier = leader == null ? stop.Distance : Math.Min(stop.Distance, FollowingLimit(leader, carrier));
                carrier.Acceleration = Command(carrier, barrier);
                carrier.State = carrier.Speed == 0 && carrier.Acceleration <= 0 ? "queued" :
                    carrier.Acceleration > SpeedTolerance ? "accelerating" :
                    carrier.Acceleration < -SpeedTolerance ? "braking" : "moving";
                leader = carrier;
                i++;
            }
        }

        private double FollowingLimit(Carrier leader, Carrier follower) =>
            leader.Distance - (leader.Load.Length + follower.Load.Length) / 2 - gap;

        private double Command(Carrier carrier, double barrier)
        {
            double high = settings.Acceleration;
            if (Fits(high)) return high;
            double low = -settings.Deceleration;
            // Each follower plans against the leader's current position, as if it were fixed.
            // That barrier can only advance, so an admissible braking path remains available.
            for (int i = 0; i < 42; i++)
            {
                double middle = (low + high) / 2;
                if (Fits(middle)) low = middle;
                else high = middle;
            }
            return Math.Abs(low) < 1e-9 ? 0 : low;

            bool Fits(double acceleration)
            {
                var (position, speed) = Move(carrier, acceleration, settings.Step);
                if (position > barrier) return false;
                double available = Math.Min(2 * settings.Deceleration * (barrier - position), SpeedSquared(position));
                if (speed * speed > available) return false;
                int first = LimitIndex(carrier.Distance);
                int last = LimitIndex(position);
                for (int i = first + 1; i <= last; i++)
                {
                    var transition = limits[i];
                    double speedAtCrossing = carrier.Speed * carrier.Speed +
                        2 * acceleration * (transition.Distance - carrier.Distance);
                    double crossingSpeedLimit = Math.Min(transition.Speed, limits[i - 1].Speed);
                    if (speedAtCrossing > crossingSpeedLimit * crossingSpeedLimit + 1e-10) return false;
                }
                return true;
            }
        }

        private double SpeedSquared(double distance)
        {
            int low = LimitIndex(distance);
            double speed = limits[low].Speed;
            if (low == limits.Length - 1) return speed * speed;
            var next = limits[low + 1];
            return Math.Min(speed * speed, next.TailSquared + 2 * settings.Deceleration * (next.Distance - distance));
        }

        private int LimitIndex(double distance)
        {
            int low = 0, high = limits.Length - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (limits[middle].Distance <= distance) low = middle;
                else high = middle - 1;
            }
            return low;
        }

        private static (double Distance, double Speed) Move(Carrier carrier, double acceleration, double duration)
        {
            if (acceleration < 0) duration = Math.Min(duration, -carrier.Speed / acceleration);
            double speed = Math.Max(0, carrier.Speed + acceleration * duration);
            return (carrier.Distance + (carrier.Speed + speed) * duration / 2, speed);
        }
    }
}
