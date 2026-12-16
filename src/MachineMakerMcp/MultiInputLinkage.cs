using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "compile_multi_input_linkage", ReadOnly = true, Idempotent = true),
     Description("Заменить пассивные оси замкнутого механизма совместными приводами от двух или более независимых адресов. " +
        "Все ведущие оси сохраняют собственный ход. Проверка дискретная, включая промежуточные позы. " +
        "В create_kinematic_draft передавайте только definition при sampled_within_tolerances.")]
    public static string CompileMultiInputLinkage(
        [Description("Явное дерево. Начальная ветвь определяется позой home.")] JsonElement definition,
        [Description(ClosureContract)] KinematicClosure[] closures,
        [Description("Адреса как минимум двух непрерывных ведущих осей с конечным ходом.")] string[] masterAxes,
        [Description("Адреса непрерывных пассивных осей, заменяемых приводами.")] string[] axes,
        [Description("4–16 интервалов на вход. При большой размерности используется разреженная выборка.")] int intervals = 6,
        double positionToleranceMm = 0.1, double angleToleranceDeg = 0.1,
        double xmlLinearToleranceMm = 0.01, double xmlRotaryToleranceDeg = 0.01,
        double maxRotaryStepDeg = 45, CancellationToken cancellationToken = default) =>
        MultiInputLinkage.Compile(definition, closures, masterAxes, axes, intervals, positionToleranceMm,
            angleToleranceDeg, xmlLinearToleranceMm, xmlRotaryToleranceDeg, maxRotaryStepDeg, cancellationToken);
}

internal static class MultiInputLinkage
{
    internal static string Compile(JsonElement definition, KinematicClosure[] goals, string[] addresses, string[] axes,
        int intervals, double mm, double degrees, double xmlMm, double xmlDegrees, double maxStep, CancellationToken token)
    {
        KinematicSolveBake.Validate(2, 1, mm, degrees, xmlMm, xmlDegrees, maxStep);
        if (addresses is not { Length: >= 2 } || axes is not { Length: >= 1 and <= 32 } ||
            addresses.Concat(axes).Any(string.IsNullOrWhiteSpace) ||
            addresses.Concat(axes).Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length + axes.Length ||
            intervals is < 4 or > 16)
            throw Error("INPUT", "Use distinct addresses, at least 2 masters, 1–32 passive axes and 4–16 intervals.");
        var tree = KinematicTree.Parse(definition);
        var byId = tree.Nodes.ToDictionary(n => n.Id);
        var byAddress = tree.Nodes.Where(n => n.Address != null && !tree.Equipment.IsInactive(n.Id))
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        KinematicNode Axis(string address) =>
            byAddress.TryGetValue(address, out var a) && a.Drive == null && a.Min < a.Max && !a.Unlimited &&
            a.Stations == null && a.Control != "Indexed" && a.ShortestPath != true ? a : throw Error("AXIS", address);
        var roots = addresses.Select(Axis).ToArray();
        var followers = axes.Select(Axis).ToArray();
        if (roots.Any(n => n.Design < n.Min || n.Design > n.Max))
            throw Error("DESIGN", "The master design pose must be inside the operating range.");
        var passive = followers.Select(n => n.Id).ToHashSet();
        var affected = new HashSet<string>();
        foreach (var n in tree.Nodes)
        {
            if (n.Drive != null && passive.Contains(n.Drive.RootId)) throw Error("CASCADE", n.Id);
            if (passive.Contains(n.Id) || n.Parent != null && affected.Contains(n.Parent)) affected.Add(n.Id);
            if (affected.Contains(n.Id) && n.Image is { Frame: not "local" }) throw Error("IMAGE_FRAME", n.Id);
        }
        var home = Solve(roots.Select(r => r.Home).ToArray(), null);
        var participants = new HashSet<string>();
        foreach (var goal in goals)
        {
            var branch = Parents(goal.NodeId);
            branch.SymmetricExceptWith(Parents(goal.ReferenceNodeId));
            foreach (var id in branch)
            {
                var joint = byId[id];
                var root = byId[joint.Drive?.RootId ?? id];
                if (root.IsMotion && root.Min < root.Max) participants.Add(root.Id);
            }
        }
        if (!participants.SetEquals(roots.Concat(followers).Select(n => n.Id)))
            throw Error("INPUTS", "Specify exactly the independent joints affecting closure: " + string.Join(", ", participants));

        int dim = roots.Length;
        bool fullGrid = dim <= 4 && Math.Pow(intervals + 1, dim) <= 4096;
        double Command(int j, double index) => double.Lerp(roots[j].Min, roots[j].Max, index / intervals);
        var probes = new List<(double[] Input, Sample Prior)>();
        var training = fullGrid ? TrainGrid() : TrainSparse();

        Sample[] TrainGrid()
        {
            // Walk from home to a neighbouring grid point and continue from solved neighbours.
            var stride = new int[dim];
            int size = 1;
            var center = new int[dim];
            int first = 0;
            for (int j = 0; j < dim; j++)
            {
                var root = roots[j];
                center[j] = (int)Math.Round(intervals * (root.Home - root.Min) / (root.Max - root.Min));
                stride[j] = size;
                first += center[j] * size;
                size *= intervals + 1;
            }
            int Coordinate(int row, int j) => row / stride[j] % (intervals + 1);
            var grid = new Sample[size];
            var pending = new Queue<int>();
            grid[first] = Solve(center.Select((v, j) => Command(j, v)).ToArray(), home);
            pending.Enqueue(first);
            while (pending.TryDequeue(out int row))
            {
                for (int j = 0; j < dim; j++)
                    foreach (int sign in new[] { -1, 1 })
                    {
                        int coordinate = Coordinate(row, j) + sign;
                        if (coordinate < 0 || coordinate > intervals) continue;
                        int adjacent = row + sign * stride[j];
                        if (grid[adjacent] == null)
                        {
                            var command = (double[])grid[row].Input.Clone();
                            command[j] = Command(j, coordinate);
                            grid[adjacent] = Solve(command, grid[row]);
                            pending.Enqueue(adjacent);
                        }
                        else CheckStep(grid[row], grid[adjacent]);
                    }
            }
            for (int row = 0; row < size; row++)
            {
                var mid = (double[])grid[row].Input.Clone();
                bool moved = false;
                for (int j = 0; j < dim; j++)
                {
                    int k = Coordinate(row, j);
                    if (k == intervals) continue;
                    mid[j] = Command(j, k + 0.5);
                    moved = true;
                }
                if (moved) probes.Add((mid, grid[row]));
            }
            return grid;
        }

        Sample[] TrainSparse()
        {
            var samples = new List<Sample>();
            for (int j = 0; j < dim; j++)
            {
                double position = intervals * ((home.Input[j] - roots[j].Min) / (roots[j].Max - roots[j].Min));
                foreach (int sign in new[] { -1, 1 })
                {
                    var prior = home;
                    int index = sign < 0 ? (int)Math.Ceiling(position) - 1 : (int)Math.Floor(position) + 1;
                    for (; index >= 0 && index <= intervals; index += sign)
                    {
                        var command = (double[])home.Input.Clone();
                        command[j] = Command(j, index);
                        var midpoint = (double[])home.Input.Clone();
                        midpoint[j] = double.Lerp(prior.Input[j], command[j], 0.5);
                        probes.Add((midpoint, prior));
                        prior = Solve(command, prior);
                        samples.Add(prior);
                    }
                }
            }

            foreach (var command in MixedCommands(dim * 4, seed: 78247))
                samples.Add(ContinueFromHome(command));
            return samples.ToArray();
        }

        IEnumerable<double[]> MixedCommands(int count, int seed)
        {
            var random = new Random(seed);
            for (int row = 0; row < count; row++)
            {
                var command = new double[dim];
                for (int j = 0; j < dim; j++)
                {
                    double fraction = random.NextDouble();
                    if (row % 4 == 0 || row % 4 == 1 && j == row / 4 % dim)
                        fraction = fraction < 0.5 ? 0 : 1;
                    command[j] = double.Lerp(roots[j].Min, roots[j].Max, fraction);
                }
                yield return command;
            }
        }

        Sample ContinueFromHome(double[] input)
        {
            var prior = home;
            for (int step = 1; step <= intervals; step++)
            {
                double fraction = (double)step / intervals;
                var command = input.Select((value, j) => double.Lerp(home.Input[j], value, fraction)).ToArray();
                prior = Solve(command, prior);
            }
            return prior;
        }
        var design = Solve(roots.Select(r => r.Design).ToArray(), home, false);
        var output = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var items = nodes.ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!.AsObject());
        var ids = items.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int sequence = 0;
        string NewId()
        {
            string key;
            do key = "LinkDrive" + ++sequence; while (!ids.Add(key));
            return key;
        }

        var terms = new Dictionary<string, int>();
        var formulas = new Term[followers.Length][];
        for (int f = 0; f < followers.Length; f++)
        {
            var node = followers[f];
            double tolerance = node.Kind == "linear" ? xmlMm : xmlDegrees;
            double offset = design.Output[f];
            var formula = Fit(roots, training, f, offset, tolerance * 0.5, token);
            formulas[f] = formula;
            terms.Add(node.Id, formula.Length);
            Expand(nodes, items[node.Id], node, roots, offset, formula, tolerance, NewId);
        }

        var result = JsonSerializer.SerializeToElement(output);
        var authored = KinematicTree.Parse(result);
        var expanded = KinematicDriveExport.Expand(authored);
        _ = KinematicXml.Build(expanded, result, "LinkagePreview", Guid.Empty, previewOnly: true);
        int checkedCount = 0;
        double maxMm = 0, maxDeg = 0, maxShift = 0, maxTurn = 0, worst = 0;
        double[]? worstInput = null;
        bool rangeExceeded = false;
        foreach (var sample in training) Verify(sample);
        Verify(home);
        Verify(design);
        foreach (var probe in probes) Verify(Solve(probe.Input, probe.Prior));
        if (!fullGrid)
            foreach (var input in MixedCommands(dim * 8, seed: 52183))
                Verify(ContinueFromHome(input));
        bool ok = worst <= 1 && !rangeExceeded;
        return JsonSerializer.Serialize(new
        {
            schema = "mm.multi-input-linkage/1", status = ok ? "sampled_within_tolerances" : "closure_error",
            masterAxes = roots.Select(n => n.Address), passiveAxes = axes, terms, sampledOnly = true,
            sampling = fullGrid ? "grid" : "sparse", trainingSamples = training.Length, verificationSamples = checkedCount, worstInput, rangeExceeded,
            maximumPositionErrorMm = maxMm, maximumAngleErrorDeg = maxDeg,
            maximumLocalShiftErrorMm = maxShift, maximumLocalRotationErrorDeg = maxTurn,
            definition = ok ? result : (JsonElement?)null
        }, JsonSerializerOptions.Web);

        HashSet<string> Parents(string? id)
        {
            var set = new HashSet<string>();
            while (id != null && set.Add(id)) id = byId[id].Parent;
            return set;
        }

        Sample Solve(double[] input, Sample? prior, bool limitJump = true)
        {
            token.ThrowIfCancellationRequested();
            var seed = prior == null ? new Dictionary<string, double>() : new(prior.Commands);
            for (int j = 0; j < roots.Length; j++) seed[roots[j].Address!] = input[j];
            var solved = KinematicSolve.Run(tree, goals, axes, JsonSerializer.SerializeToElement(seed),
                Math.Min(mm, xmlMm) / 100, Math.Min(degrees, xmlDegrees) / 100, 150, token);
            if (solved.Status != "converged")
                throw Error("SOLVE", string.Join(", ", input) + " " + solved.Reason);
            var sample = new Sample(input, solved.Positions, followers.Select(
                n => n.Displacement(solved.Positions[n.Address!])).ToArray());
            if (prior != null && limitJump) CheckStep(prior, sample);
            return sample;
        }

        void CheckStep(Sample a, Sample b)
        {
            for (int f = 0; f < followers.Length; f++)
                if (followers[f].Kind == "rotary" && Math.Abs(a.Output[f] - b.Output[f]) > maxStep)
                    throw Error("STEP", followers[f].Id);
        }

        void Verify(Sample sample)
        {
            token.ThrowIfCancellationRequested();
            checkedCount++;
            var commands = sample.Commands.Where(pair => !axes.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary();
            var poses = KinematicPoses.Solve(expanded, JsonSerializer.SerializeToElement(commands)).ToDictionary(p => p.Node.Id);
            double ratio = 0;
            foreach (var goal in goals)
            {
                var measurement = KinematicSolve.Measure(poses, goal);
                maxMm = Math.Max(maxMm, measurement.PositionErrorMm ?? 0);
                maxDeg = Math.Max(maxDeg, measurement.AngleErrorDeg ?? 0);
                ratio = Math.Max(ratio, Math.Max((measurement.PositionErrorMm ?? 0) / mm, (measurement.AngleErrorDeg ?? 0) / degrees));
            }
            for (int f = 0; f < followers.Length; f++)
            {
                var n = followers[f];
                var local = KinematicPoses.JointMatrix(n, sample.Output[f], false);
                var actual = KinematicSolve.Measure(poses, new(n.Id, n.Parent, [local[3], local[7], local[11]],
                    KinematicSolveBake.Euler(local)));
                double shift = actual.PositionErrorMm!.Value, turn = actual.AngleErrorDeg!.Value;
                maxShift = Math.Max(maxShift, shift);
                maxTurn = Math.Max(maxTurn, turn);
                ratio = Math.Max(ratio, Math.Max(shift / xmlMm, turn / xmlDegrees));
                double delta = design.Output[f] + formulas[f].Sum(t => t.Coefficient * t.Eval(roots, sample.Input));
                double command = n.Design + delta / n.Scale;
                if (command < n.Min - 1e-8 || command > n.Max + 1e-8) rangeExceeded = true;
            }
            if (ratio > worst) { worst = ratio; worstInput = sample.Input; }
        }
    }

    private sealed record Sample(double[] Input, Dictionary<string, double> Commands, double[] Output);
    private sealed record Term(double[] Rates, string Kind, double Coefficient = 1)
    {
        internal double Eval(KinematicNode[] roots, double[] command)
        {
            double phase = 0;
            for (int j = 0; j < roots.Length; j++) phase += Rates[j] * (command[j] - roots[j].Design);
            return Kind switch
            {
                "sin" => double.SinPi(phase / 180),
                "cos" => double.CosPi(phase / 180) - 1,
                _ => phase
            };
        }
    }

    // A frequency vector means a sum of independent commands. Collinear
    // rotations implement that sum without an extra command or a runtime plugin.
    // Orthogonal least squares picks mixed harmonics only where the data needs them.
    private static Term[] Fit(KinematicNode[] roots, Sample[] samples, int output, double baseline,
        double target, CancellationToken token)
    {
        int count = samples.Length;
        var residual = samples.Select(p => p.Output[output] - baseline).ToArray();
        var chosen = new List<Term>();
        var basis = new List<double[]>();
        int maxTerms = Math.Max(32, roots.Length + 16);
        var triangular = new List<double[]>();
        var projected = new List<double>();
        var pool = new List<(Term Term, double[] Column, double[] Weights)>();
        static double Dot(double[] a, double[] b)
        {
            double dot = 0;
            for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
            return dot;
        }
        void Add(Term term)
        {
            var column = samples.Select(s => term.Eval(roots, s.Input)).ToArray();
            if (column.All(double.IsFinite)) pool.Add((term, column, new double[maxTerms]));
        }
        for (int j = 0; j < roots.Length; j++)
        {
            var rate = new double[roots.Length];
            rate[j] = 1 / (roots[j].Max - roots[j].Min);
            Add(new(rate, "linear"));
        }
        IEnumerable<double[]> FrequencyDirections()
        {
            int dimensions = roots.Length;
            if (dimensions <= 4)
            {
                for (int code = 1; code < (int)Math.Pow(3, dimensions); code++)
                {
                    int k = code;
                    var sign = new double[dimensions];
                    for (int j = 0; j < dimensions; j++, k /= 3)
                        sign[j] = k % 3 == 2 ? -1 : k % 3;
                    if (sign.First(d => d != 0) > 0) yield return sign;
                }
                yield break;
            }

            for (int j = 0; j < dimensions; j++)
            {
                var single = new double[dimensions];
                single[j] = 1;
                yield return single;
                for (int k = j + 1; k < Math.Min(dimensions, j + 16); k++)
                {
                    var same = (double[])single.Clone();
                    var opposite = (double[])single.Clone();
                    same[k] = 1;
                    opposite[k] = -1;
                    yield return same;
                    yield return opposite;
                }
            }
            yield return Enumerable.Repeat(1d, dimensions).ToArray();
            yield return Enumerable.Range(0, dimensions).Select(j => j % 2 == 0 ? 1d : -1d).ToArray();
        }

        void AddHarmonics()
        {
            foreach (var sign in FrequencyDirections())
            {
                token.ThrowIfCancellationRequested();
                foreach (double sweep in new[] { 24d, 60d, 120d, 180d })
                {
                    double[] rates = sign.Select((s, j) => (double)(float)(s * sweep / (roots[j].Max - roots[j].Min))).ToArray();
                    Add(new(rates, "sin"));
                    Add(new(rates, "cos"));
                }
            }
        }

        for (int step = 0; step < maxTerms; step++)
        {
            token.ThrowIfCancellationRequested();
            if (step == roots.Length)
            {
                AddHarmonics();
                for (int i = 0; i < basis.Count; i++)
                foreach (var (_, column, weights) in pool)
                {
                    double weight = Dot(basis[i], column);
                    weights[i] = weight;
                    for (int j = 0; j < count; j++) column[j] -= weight * basis[i][j];
                }
            }
            double best = -1;
            int pick = -1;
            for (int i = 0; i < pool.Count; i++)
            {
                var column = pool[i].Column;
                double length = Math.Sqrt(Dot(column, column));
                if (length <= 1e-8 * Math.Sqrt(count)) continue;
                double score = Math.Abs(Dot(residual, column)) / length;
                if (score > best) { best = score; pick = i; }
                if (pool[i].Term.Kind == "linear") break;
            }
            if (pick < 0) break;
            var (term, q, coefficients) = pool[pick];
            pool.RemoveAt(pick);
            double norm = Math.Sqrt(Dot(q, q));
            for (int i = 0; i < count; i++) q[i] /= norm;
            coefficients[step] = norm;
            basis.Add(q);
            triangular.Add(coefficients);
            chosen.Add(term);
            double amount = Dot(q, residual);
            projected.Add(amount);
            for (int i = 0; i < count; i++) residual[i] -= amount * q[i];
            if (residual.All(v => Math.Abs(v) <= target)) break;
            foreach (var (_, column, weights) in pool)
            {
                double w = Dot(q, column);
                weights[step] = w;
                for (int i = 0; i < count; i++) column[i] -= w * q[i];
            }
        }
        for (int i = chosen.Count - 1; i >= 0; i--)
        {
            double value = projected[i];
            for (int j = i + 1; j < chosen.Count; j++) value -= triangular[j][i] * chosen[j].Coefficient;
            chosen[i] = chosen[i] with { Coefficient = value / triangular[i][i] };
        }
        if (chosen.Any(t => !double.IsFinite(t.Coefficient))) throw Error("FIT", "Non-finite coefficients.");
        return chosen.Where(t => Math.Abs(t.Coefficient) > 1e-10).ToArray();
    }

    private static void Expand(JsonArray nodes, JsonObject item, KinematicNode n, KinematicNode[] roots,
        double baseline, Term[] terms, double tolerance, Func<string> nextId)
    {
        if (item.ContainsKey("clampId")) throw Error("CLAMP", n.Id);
        string parent = n.Parent!;
        var d = n.Direction;
        void Link(string kind, double[]? origin = null, double[]? direction = null, KinematicNode? root = null,
            double ratio = 0, double[]? rotation = null, bool mount = false)
        {
            string id = nextId();
            var link = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
            if (mount)
            {
                foreach (string key in new[] { "origin", "originOffset" })
                    if (item.Remove(key, out var value)) link[key] = value;
            }
            if (origin != null) link["origin"] = JsonSerializer.SerializeToNode(origin);
            if (rotation != null) link["rotation"] = JsonSerializer.SerializeToNode(rotation);
            if (root != null)
            {
                if (ratio == 0 || !float.IsFinite((float)ratio)) throw Error("RANGE", n.Id);
                var axis = direction!.Select(v => ratio < 0 ? -v : v).ToArray();
                double scale = Math.Abs((double)(float)ratio);
                link["direction"] = JsonSerializer.SerializeToNode(axis);
                link["drive"] = JsonSerializer.SerializeToNode(new { source = root.Id, ratio = scale });
                if (kind != root.Kind) link["drive"]!["ratioUnit"] = kind == "rotary" ? "degPerMm" : "mmPerDeg";
                link["min"] = root.Min * scale;
                link["max"] = root.Max * scale;
            }
            nodes.Add(link);
            parent = id;
        }

        Link("fixed", mount: true);
        if (baseline != 0)
        {
            if (n.Kind == "linear") Link("fixed", d.Select(x => x * baseline).ToArray());
            else Link("fixed", rotation: KinematicSolveBake.Euler(
                KinematicPoses.JointMatrix(n with { Origin = [0, 0, 0] }, baseline, false)));
        }
        void Phase(double[] rates, double multiplier, double[] axis, double[]? origin = null, string kind = "rotary")
        {
            for (int j = 0; j < roots.Length; j++)
                if (rates[j] != 0)
                {
                    Link(kind, origin, axis, roots[j], multiplier * rates[j]);
                    origin = null;
                }
        }
        foreach (var term in terms.Where(t => t.Kind == "linear"))
            Phase(term.Rates, term.Coefficient, d, kind: n.Kind);
        var waves = terms.Where(t => t.Kind != "linear").GroupBy(t => t.Rates).ToArray();
        foreach (var group in waves)
        {
            double sine = group.SingleOrDefault(t => t.Kind == "sin")?.Coefficient ?? 0;
            double cosine = group.SingleOrDefault(t => t.Kind == "cos")?.Coefficient ?? 0;
            if (n.Kind == "linear")
            {
                double length = double.Hypot(d[0], d[1]);
                double[] tangent = length == 0 ? [1, 0, 0] : [d[1] / length, -d[0] / length, 0];
                double[] normal = [tangent[1] * d[2], -tangent[0] * d[2], tangent[0] * d[1] - tangent[1] * d[0]];
                double[] Arm(int sign) => d.Select((x, i) => (cosine * x + sign * sine * tangent[i]) / 2).ToArray();
                Phase(group.Key, 1, normal);
                Phase(group.Key, -2, normal, Arm(1));
                Phase(group.Key, 1, normal, Arm(-1));
                Link("fixed", d.Select(x => -cosine * x).ToArray());
            }
            else
            {
                var rotations = new List<KinematicRotaryJoint>();
                double amplitude = double.Hypot(sine, cosine);
                double repeats = Math.Ceiling(Math.Sqrt(Math.Pow(amplitude, 3) * waves.Length * 0.00001 / tolerance));
                if (repeats > 20) throw Error("ROTARY_DEPTH", n.Id);
                KinematicRotary.AppendTerm(rotations, d, new(1, sine, cosine), Math.Max(1, (int)repeats));
                foreach (var joint in rotations) Phase(group.Key, joint.Scale, joint.Direction);
            }
        }

        foreach (string key in new[] { "address", "direction", "min", "max", "home", "design", "control",
            "scale", "channel", "parameterId", "unlimited", "increment", "hasBrake", "rapidFeed", "order",
            "priority", "supportShortestPathRotation" }) item.Remove(key);
        item["kind"] = "fixed";
        item["parent"] = parent;
    }

    private static McpException Error(string code, string detail) =>
        new("KINEMATIC_MULTI_LINKAGE_" + code + ": " + detail);
}
