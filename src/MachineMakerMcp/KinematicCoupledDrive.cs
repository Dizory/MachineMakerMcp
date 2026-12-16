using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "compile_coupled_drives", ReadOnly = true, Idempotent = true),
     Description("Заменить независимые оси явного дерева ведомыми по заданным формулам нескольких входов. " +
        "Каждое слагаемое вычисляется от взвешенной суммы команд. Сохраняет независимые адреса ведущих осей. " +
        "Возвращает definition для create_kinematic_draft без общей команды Path.")]
    public static string CompileCoupledDrives(
        [Description(TreeContract)] JsonElement definition,
        [Description("Массив {target,offset?,terms:[{inputs:{AxisA:1,AxisB:-1},law?,xmlTolerance?}]}. " +
            "target и ключи inputs — ID узлов. law как у drive, без law используется сама сумма. " +
            "xmlTolerance на слагаемое, в мм или градусах. offset — смещение результата.")] JsonElement drives,
        CancellationToken cancellationToken = default) =>
        KinematicCoupledDrive.Compile(definition, drives, cancellationToken);
}

// A serial chain of coaxial translations or rotations adds its input angles
// or distances. Every link in a one-dimensional implementation of f(t) can
// therefore use t = sum(w_i * q_i), even when f itself is nonlinear.
internal static class KinematicCoupledDrive
{
    private sealed record Input(KinematicNode Axis, double Weight);
    private sealed record Projection(Input[] Inputs, KinematicNode[] Links, KinematicDrive Drive, double Home, double Design,
        double Min, double Max, double Error, object Report);

    internal sealed record Compilation(JsonElement Definition, IReadOnlyList<object> Drives, string[] Addresses,
        bool RequiresExternalCoordination)
    {
        public string ErrorScope => "localMathematicalChain";
        public bool EditorVerified => false;
        public bool CamVerified => false;
    }

    internal static string Compile(JsonElement definition, JsonElement drives, CancellationToken token) =>
        JsonSerializer.Serialize(Expand(definition, drives, token), JsonSerializerOptions.Web);

    private sealed record Coupling(KinematicNode Target, double Offset, Projection[] Parts,
        double Min, double Max, double Design, double Home, double Error);

    // Evaluate the source laws in the authored frames. No harmonic fitting or
    // extra addresses are needed for a pose, even for nonlinear rotary axes.
    internal sealed class Evaluator
    {
        private readonly Dictionary<string, KinematicNode> axes;
        private readonly Coupling[] couplings;
        internal string[] PassiveAddresses => couplings.Select(c => c.Target.Address!).ToArray();

        internal Evaluator(KinematicTree tree, JsonElement drives, CancellationToken token)
        {
            if (tree.NativeSwiss) throw Error("TREE", "Expected an explicit machine tree.");
            axes = tree.Nodes.Where(n => n.Address != null)
                .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
            couplings = Resolve(tree, drives, false, token).ToArray();
        }

        internal (JsonElement Positions, Dictionary<string, double> Derived) Evaluate(JsonElement? positions)
        {
            var commands = KinematicPoses.ReadPositions(positions, axes);
            var derived = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var coupling in couplings)
            {
                string id = coupling.Target.Id;
                string address = coupling.Target.Address!;
                if (commands.ContainsKey(address)) throw Error("COMMAND", address);
                double result = coupling.Offset + coupling.Parts.Sum(part =>
                {
                    double x = part.Inputs.Aggregate(0d, (v, input) => Math.FusedMultiplyAdd(input.Weight,
                        commands.GetValueOrDefault(input.Axis.Address!, input.Axis.Home), v));
                    return part.Drive.Position(x);
                });
                commands.Add(address, Finite(result, id));
                derived.Add(id, result);
            }
            return (JsonSerializer.SerializeToElement(commands), derived);
        }
    }

    private static IEnumerable<Coupling> Resolve(KinematicTree tree, JsonElement drives, bool compile, CancellationToken token)
    {
        if (drives.ValueKind != JsonValueKind.Array || drives.GetArrayLength() is < 1 or > 32)
            throw Error("INPUT", "Expected 1 to 32 driven axes.");
        var byId = tree.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var targetIds = new HashSet<string>(StringComparer.Ordinal);
        var specifications = drives.EnumerateArray().Select((raw, index) =>
        {
            string path = $"drives[{index}]";
            var fields = KinematicTree.Fields(raw, path, "target", "offset", "terms");
            string id = KinematicTree.ReadText(fields["target"], path + ".target");
            if (!targetIds.Add(id) || !byId.TryGetValue(id, out var target) || !Continuous(target) ||
                Math.Abs(target.Scale) != 1 || tree.Equipment.IsInactive(id) || tree.Nodes.Any(n => n.Drive?.RootId == id))
                throw Error("TARGET", id);
            var terms = fields["terms"];
            if (terms.ValueKind != JsonValueKind.Array || terms.GetArrayLength() is < 1 or > 32)
                throw Error("TERMS", path + ".terms requires 1 to 32 terms.");
            double offset = fields["offset"].ValueKind == JsonValueKind.Undefined ? 0 :
                KinematicSettings.Number(fields["offset"], path + ".offset");
            return (target, path, terms, offset);
        }).ToArray();

        foreach (var (target, path, terms, offset) in specifications)
        {
            token.ThrowIfCancellationRequested();
            var parts = terms.EnumerateArray().Select((e,i) => Project(e, $"{path}.terms[{i}]", target)).ToArray();
            double min = offset + parts.Sum(p => p.Min), max = offset + parts.Sum(p => p.Max);
            double design = offset + parts.Sum(p => p.Design), home = offset + parts.Sum(p => p.Home);
            double error = parts.Sum(p => p.Error);
            if (!double.IsFinite(home) || !double.IsFinite(design) || !double.IsFinite(min) || !double.IsFinite(max) ||
                min < target.Min || max > target.Max || home < target.Min || home > target.Max)
                throw Error("RANGE", $"{target.Id} cannot contain the sum of the travel bounds of its terms.");
            yield return new(target, offset, parts, min, max, design, home, error);
        }

        Projection Project(JsonElement term, string path, KinematicNode target)
        {
            token.ThrowIfCancellationRequested();
            var fields = KinematicTree.Fields(term, path, "inputs", "law", "xmlTolerance");
            if (fields["inputs"].ValueKind != JsonValueKind.Object) throw Error("INPUTS", path);
            var keys = new HashSet<string>();
            var inputs = fields["inputs"].EnumerateObject().Select(e =>
            {
                if (!keys.Add(e.Name) || targetIds.Contains(e.Name) || !byId.TryGetValue(e.Name, out var axis) ||
                    !Continuous(axis) || tree.Equipment.IsInactive(e.Name) || axis.Min == axis.Max)
                    throw Error("SOURCE", e.Name);
                double weight = KinematicSettings.Number(e.Value, path + ".inputs." + e.Name);
                if (weight == 0) throw Error("WEIGHT", e.Name);
                return new Input(axis, weight);
            }).ToArray();
            if (inputs.Length is < 1 or > 32) throw Error("INPUTS", path);
            double Weighted(Func<Input, double> selector) =>
                Finite(inputs.Aggregate(0d, (v, input) => Math.FusedMultiplyAdd(input.Weight, selector(input), v)), path);
            var master = new KinematicNode("Input", "Base", target.Kind, [0,0,0], [0,0,1], "I",
                Weighted(t => t.Weight < 0 ? t.Axis.Max : t.Axis.Min),
                Weighted(t => t.Weight < 0 ? t.Axis.Min : t.Axis.Max),
                Weighted(t => t.Axis.Home), Weighted(t => t.Axis.Design), "CNC", 1, 0, null)
                { ParameterId = "InputPos" };
            if (master.Min >= master.Max) throw Error("WEIGHT", path);
            var law = fields["law"].ValueKind == JsonValueKind.Undefined ? null :
                KinematicLaw.Parse(fields["law"], path + ".law");
            double? tolerance = fields["xmlTolerance"].ValueKind == JsonValueKind.Undefined ? null :
                KinematicSettings.Number(fields["xmlTolerance"], path + ".xmlTolerance");
            if (tolerance is <= 0 || target.Kind == "rotary" && tolerance is >= 180)
                throw Error("TOLERANCE", path);
            var drive = new KinematicDrive(master.Id, 1, 0) { Law = law, XmlTolerance = tolerance };
            var follower = new KinematicNode("Output", "Base", target.Kind, [0,0,0],
                target.Direction.Select(d => d * target.Scale).ToArray(), null, -float.MaxValue, float.MaxValue,
                0, 0, "CNC", 1, 0, null) { Drive = drive };
            var basis = byId["Base"] with { Image = null };
            KinematicNode[] original = [basis, master, follower];
            var resolved = KinematicDrive.Resolve(original, original.ToDictionary(n => n.Id));
            var motion = new KinematicTree("Term", tree.Group, resolved);
            var approximations = new Dictionary<string, KinematicHarmonicApproximation>();
            var chain = compile ? KinematicDriveExport.Expand(motion, approximations).Nodes.Skip(2).ToArray() : [];
            var value = resolved[2];
            double bound = approximations.TryGetValue(value.Id, out var result) ? result.MaximumError : 0;
            return new(inputs, chain, value.Drive!, value.Home, value.Design, value.Drive!.Minimum, value.Drive.Maximum, bound,
                new
                {
                    inputs = fields["inputs"], inputMin = master.Min, inputMax = master.Max,
                    inputDesign = master.Design, inputHome = master.Home, law = law?.Definition,
                    mode = result != null ? "boundedApproximation" : "analytical",
                    requestedTolerance = tolerance, approximationBound = bound
                });
        }
    }

    internal static Compilation Expand(JsonElement definition, JsonElement drives, CancellationToken token)
    {
        var tree = KinematicTree.Parse(definition);
        var output = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = output["nodes"]!.AsArray();
        var items = nodes.ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!.AsObject());
        var ids = items.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int sequence = 0, links = 0;
        var reports = new List<object>();
        foreach (var (target, _, parts, min, max, design, home, error) in Resolve(tree, drives, true, token))
        {
            var item = items[target.Id];
            string parent = target.Parent!;
            int countBefore = links;
            JsonObject Append(string kind)
            {
                if (++links > 4096) throw Error("SIZE", "Too many generated joints.");
                string id;
                do id = "CoupledJoint" + ++sequence; while (!ids.Add(id));
                var link = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
                nodes.Add(link);
                parent = id;
                return link;
            }

            // Fold translations into the next pivot, including the final
            // fixed image carrier. Each redundant frame costs five levels in
            // the editor's nested socket/connection serialization.
            double initial = target.Displacement(design);
            double[]? basis = target.Kind == "rotary" && initial != 0
                ? KinematicPoses.JointMatrix(target, initial, false) : null;
            double[] Rotate(double[] vector) => basis == null ? vector : new[] { 0, 4, 8 }
                .Select(i => basis[i] * vector[0] + basis[i+1] * vector[1] + basis[i+2] * vector[2]).ToArray();
            item.Remove("origin", out var origin);
            item.Remove("originOffset");
            bool parametric = target.OriginExpressions != null;
            var pending = (parametric ? target.OriginOffset ?? [0d,0d,0d] : target.Origin).ToArray();
            if (target.Kind == "linear")
                for (int i = 0; i < 3; i++) pending[i] += initial * target.Direction[i];
            void Place(JsonObject node)
            {
                if (parametric) node["origin"] = origin;
                if (pending.Any(x => x != 0)) node[parametric ? "originOffset" : "origin"] = Vector(pending);
                parametric = false;
                Array.Clear(pending);
            }
            // R0 R(d,q) = R(R0 d,q) R0. Carry R0 to the final frame so
            // the first rotation starts at the actual mounting point.
            foreach (var part in parts)
            foreach (var link in part.Links)
            {
                token.ThrowIfCancellationRequested();
                var delta = Rotate(link.Origin);
                for (int i = 0; i < 3; i++) pending[i] += delta[i];
                if (link.Kind == "fixed") continue;
                var direction = Rotate(link.Direction);
                foreach (var input in part.Inputs)
                {
                    var axis = input.Axis;
                    double factor = link.XmlScale * input.Weight;
                    foreach (double value in SplitScale(factor, target.Id))
                    {
                        var joint = Append(link.Kind);
                        Place(joint);
                        double scale = Math.Abs(value);
                        joint["direction"] = Vector(direction.Select(d => value < 0 ? -d : d));
                        var drive = new JsonObject { ["source"] = axis.Id, ["ratio"] = scale };
                        if (axis.Kind != link.Kind)
                            drive["ratioUnit"] = link.Kind == "linear" ? "mmPerDeg" : "degPerMm";
                        joint["drive"] = drive;
                        joint["min"] = Finite(scale * axis.Min, target.Id);
                        joint["max"] = Finite(scale * axis.Max, target.Id);
                    }
                }
            }
            foreach (string key in new[] { "address", "direction", "min", "max", "home", "design", "control",
                "scale", "channel", "parameterId", "unlimited", "increment", "hasBrake", "rapidFeed", "order",
                "priority", "supportShortestPathRotation" }) item.Remove(key);
            item["kind"] = "fixed";
            item["parent"] = parent;
            Place(item);
            if (basis != null) item["rotation"] = Vector(KinematicSolveBake.Euler(basis));
            reports.Add(new
            {
                target = target.Id, replacedAddress = target.Address, home, design,
                travelBounds = new { min, max }, units = target.Kind == "linear" ? "mm" : "deg",
                addedNodes = links - countBefore, sumOfApproximationBounds = error,
                terms = parts.Select(p => p.Report)
            });
        }
        var result = JsonSerializer.SerializeToElement(output);
        var compiled = KinematicTree.Parse(result);
        var expanded = KinematicDriveExport.Expand(compiled);
        _ = KinematicXml.Build(expanded, result, "CoupledDrives", Guid.Empty, previewOnly: true);
        return new(result, reports, compiled.Nodes.Where(n => n.Address != null).Select(n => n.Address!).ToArray(),
            compiled.Nodes.Any(n => n.Drive?.OutputAddress != null));
    }

    private static bool Continuous(KinematicNode axis) => axis.IsMotion && axis.Drive == null && !axis.Unlimited &&
        axis.Control != "Indexed" && axis.ShortestPath != true && axis.Stations == null && axis.ClampId == null;

    // Preserve a non-binary32 scale without changing the user command:
    // neighbouring links share one pivot, one parameter and add their scales.
    private static IEnumerable<double> SplitScale(double weight, string id)
    {
        for (int i = 0; i < 3; i++)
        {
            double part = (float)weight;
            if (part == 0 || !double.IsFinite(part)) break;
            yield return part;
            weight -= part;
            if (weight == 0) yield break;
        }
        throw Error("SCALE", id);
    }

    private static JsonNode Vector(IEnumerable<double> components) => JsonSerializer.SerializeToNode(components.ToArray())!;
    private static double Finite(double value, string id) => float.IsFinite((float)value) ? value : throw Error("RANGE", id);
    private static McpException Error(string code, string path) => new($"KINEMATIC_COUPLED_{code}: {path}");
}
