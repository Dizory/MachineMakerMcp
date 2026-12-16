using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    private readonly record struct DeltaVector(double X, double Y, double Z)
    {
        internal double[] Coordinates => [X, Y, Z];
        internal double Length => double.Hypot(double.Hypot(X, Y), Z);
        internal DeltaVector Normalized => this * (1 / Length);
        internal double Dot(DeltaVector other) => X * other.X + Y * other.Y + Z * other.Z;
        internal DeltaVector Cross(DeltaVector other) => new(Y * other.Z - Z * other.Y, Z * other.X - X * other.Z, X * other.Y - Y * other.X);
        public static DeltaVector operator +(DeltaVector a, DeltaVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static DeltaVector operator -(DeltaVector a, DeltaVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static DeltaVector operator *(DeltaVector a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    }

    private string ImportNativeDeltaRobot(XElement root, CancellationToken token)
    {
        const double pointTolerance = 1e-4, orientationTolerance = 1e-8;
        var ids = Objects(root);
        XElement Read(XElement? element) => Resolve(element, ids);
        XElement Member(XElement parent, string name) => Read(Child(parent, name));
        int armCount = (int?)Child(root, "_armsCount") ?? 0;
        if (armCount is < 1 or > 5) throw Error("DELTA_NATIVE_STRUCTURE: invalid arm count");
        var core = Child(root, "Nodes")?.Elements().Select(Read).ToArray() ?? [];
        if (core.Length != 8 || core.Distinct().Count() != 8) throw Error("DELTA_NATIVE_STRUCTURE: base and prototypes");
        var basePart = core[0];
        var upper = Member(root, "_armPrototype_UpperArm");
        var lower = Member(root, "_armPrototype_LowerArm");
        var traveler = Member(root, "_traveler");
        var platformAxis = Member(root, "_rAxis");
        var attachment = Member(root, "_armPrototype_AttachPoint");
        var rod1 = Member(root, "_armPrototype_Rod1");
        var rod2 = Member(root, "_armPrototype_Rod2");
        var registry = Child(root, "m_ClonedNodes")?.Elements().ToArray() ?? [];
        var arms = new[] { upper }.Concat(Clones(upper)).ToArray();
        var lowerArms = new[] { lower }.Concat(Clones(lower)).ToArray();
        var rods = new[] { new[] { rod1 }.Concat(Clones(rod1)).ToArray(), new[] { rod2 }.Concat(Clones(rod2)).ToArray() };
        if (arms.Length != armCount || lowerArms.Length != armCount || rods.Any(pair => pair.Length != armCount) ||
            !new[] { upper, lower, traveler, platformAxis, attachment, rod1, rod2 }.All(core.Contains) ||
            !arms.All(part => Parent(part) == basePart) || Parent(traveler) != basePart || Parent(platformAxis) != traveler || Parent(attachment) != lower)
            throw Error("DELTA_NATIVE_STRUCTURE");

        var parts = new List<(string Id, string? Parent, XElement GraphPart, string Kind, string? Axis)> { ("Base", null, basePart, "base", null) };
        for (int i = 0; i < armCount; i++)
        {
            string prefix = "J" + (i + 1);
            string upperId = prefix + "_UpperArm", lowerId = prefix + "_LowerArm";
            var arm = arms[i];
            var passive = lowerArms.SingleOrDefault(part => Parent(part) == arm) ?? throw Error("DELTA_NATIVE_STRUCTURE");
            parts.Add((upperId, "Base", arm, "rotary", "A" + (i + 1)));
            parts.Add((lowerId, upperId, passive, "rotary", "Aux" + (i + 1)));
            if (i == 0) parts.Add(("J1_AttachPoint", lowerId, attachment, "fixed", null));
            for (int rod = 0; rod < 2; rod++)
            {
                var sibling = rods[rod].SingleOrDefault(part => Parent(part) == arm) ?? throw Error("DELTA_NATIVE_STRUCTURE");
                parts.Add((prefix + "_LowerArm" + (rod + 1), upperId, sibling, "fixed", null));
            }
        }
        parts.Add(("Traveler", "Base", traveler, "fixed", null));
        parts.Add(("R_Axis", "Traveler", platformAxis, "rotary", "A" + (armCount + 1)));
        if (parts.Select(part => part.GraphPart).Distinct().Count() != parts.Count) throw Error("DELTA_NATIVE_STRUCTURE: duplicate arm member");
        var platformSockets = Child(platformAxis, "ConnectionPlaces")?.Elements().Select(Read).ToArray() ?? [];
        if (platformSockets.Length < 2) throw Error("DELTA_NATIVE_STRUCTURE: platform flange");

        var nativeFrames = parts.ToDictionary(part => part.Id, part => LocationOf(part.GraphPart), StringComparer.Ordinal);
        nativeFrames.Add("Flange", LocationOf(platformSockets[1]));
        double width = (double?)Child(root, "LowerArmWidth") ?? double.NaN;
        if (!float.IsFinite((float)width) || width < 0) throw Error("DELTA_NATIVE_STRUCTURE: lower arm width");

        var assets = files.Where(pair => Asset(Key(pair.Key))).ToDictionary(pair => Key(pair.Key), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var output = StepImageDirectory.CreateKinematicDraft();
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodes = new List<Dictionary<string, object?>>();
        try
        {
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                var node = new Dictionary<string, object?> { ["id"] = part.Id, ["kind"] = part.Kind };
                if (part.Parent != null)
                {
                    node["parent"] = part.Parent;
                    node["origin"] = Position(nativeFrames[part.Id]).Coordinates;
                    var joint = Incoming(part.GraphPart);
                    if (part.Axis != null) AddAxis(node, part.Axis, part.GraphPart, joint);
                    else if (TypeName(joint) != "FixedConnection") throw Error("DELTA_NATIVE_STRUCTURE: fixed connection");
                }
                if (ReadImage(part.GraphPart, out var model)) node["image"] = model;
                nodes.Add(node);
            }
            AddTool();
            var caption = Child(root, "Caption")?.Value;
            var definition = JsonSerializer.SerializeToElement(new
            {
                name = string.IsNullOrWhiteSpace(caption) ? "Delta" : caption, group = "Robot", robotClass = "Delta",
                deltaArmCount = armCount, deltaRodSpacingMm = width, deltaNativeFrames = nativeFrames, nodes
            });
            _ = KinematicTree.ForPreview(ArchiveGraph.SchemeInput(definition, out _));
            (object? solver, JsonElement? design, object[]? map) = armCount == 3 ? ReadSolver() : (null, null, null);
            if (paths.Count == 0) output.Cleanup();
            return JsonSerializer.Serialize(new
            {
                schema = "mm.mechanism-tree/1", sourceSha256 = digest, mechanismType = "Delta", basePlacement = nativeFrames["Base"],
                armCount, projection = "nativeDeltaGeometry", designPose = design, solverArguments = solver, axisMapping = map,
                archiveArguments = new { definition, includeScheme = true },
                platformAddress = Child(Member(platformAxis, "AxisParameters"), "Address")?.Value, editorVerified = false
            }, Json);
        }
        catch { output.Cleanup(); throw; }

        void AddAxis(Dictionary<string, object?> node, string address, XElement part, XElement joint)
        {
            if (TypeName(joint) != "RotaryConnection") throw Error("DELTA_NATIVE_STRUCTURE: rotary connection");
            node["direction"] = new double[] { 0, 0, 1 };
            node["address"] = address;
            node["design"] = (double?)Child(joint, "DesignTimeValue") ?? 0;
            node["home"] = (double?)Child(joint, "Home") ?? 0;
            if ((bool?)Child(joint, "IsLimitsEnabled") == false) node["unlimited"] = true;
            else
            {
                node["min"] = (double?)Child(joint, "Min") ?? throw Error("DELTA_NATIVE_STRUCTURE: axis minimum");
                node["max"] = (double?)Child(joint, "Max") ?? throw Error("DELTA_NATIVE_STRUCTURE: axis maximum");
            }
            bool invert = (bool?)Child(joint, "IsInverted") == true;
            if (address.StartsWith("Aux", StringComparison.Ordinal))
            {
                bool parentInvert = (bool?)Child(Incoming(Parent(part)), "IsInverted") == true;
                node["scale"] = invert == parentInvert ? 1 : -1;
                return;
            }
            var axis = Member(part, "AxisParameters");
            if (Child(axis, "Address")?.Value != address) throw Error("DELTA_NATIVE_STRUCTURE: controller address " + address);
            node["scale"] = ((double?)Child(axis, "Scale") ?? 1) * (invert ? -1 : 1);
            node["channel"] = (int?)Child(axis, "Channel") ?? 1;
            node["control"] = Child(axis, "Control")?.Value switch
            {
                null or "Continues" => "CNC", "Manual" => "Manual", "Indexed" => "Indexed", _ => throw Error("TREE_CONTROL")
            };
            if ((double?)Child(axis, "Increment") is > 0 and var increment) node["increment"] = increment;
            if ((bool?)Child(axis, "HasBrake") is { } brake) node["hasBrake"] = brake;
            if ((bool?)Child(axis, "SupportShortestPathRotation") is { } shortest) node["supportShortestPathRotation"] = shortest;
        }

        bool ReadImage(XElement part, out object? model)
        {
            model = null;
            var visual = Member(part, "VisualModel");
            if (Child(visual, "FileName")?.Value is not { Length: > 0 } file) return false;
            if (!file.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) || !assets.TryGetValue(Key(file), out var bytes))
                throw Error("DELTA_NATIVE_STRUCTURE: unresolved OSD");
            var summary = OsdExchange.Read(bytes, token, out _);
            var placement = LocationOf(visual);
            if (!summary.matrixRowMajor.SequenceEqual(placement))
            {
                bytes = OsdRigid.SetPose(bytes, placement, token);
                summary = OsdExchange.Read(bytes, token, out _);
            }
            if (!paths.TryGetValue(summary.sha256, out var path))
            {
                string filename = $"delta-part-{paths.Count + 1:D3}.osd";
                output.Write(filename, bytes, summary.sha256);
                path = Path.Combine(output.Path, filename);
                paths.Add(summary.sha256, path);
            }
            model = new { path, sha256 = summary.sha256, allowEmptyAxis = summary.metadataOnly };
            return true;
        }

        void AddTool()
        {
            var tools = platformSockets.Select(socket => (Socket: socket, Application: Child(socket, "ConnectorApplication")))
                .Where(pair => pair.Application != null && (bool?)pair.Application.Attribute(Instance + "nil") != true)
                .Select(pair => (pair.Socket, Id: Child(Read(pair.Application), "Id")?.Value))
                .Where(pair => pair.Id is not (null or "" or "TDefaultHolderNode")).ToArray();
            if (tools.Length == 0) return;
            if (tools is not [var tool] || tool.Id is not ("TMillToolHolder" or "TLatheCutterHolder"))
                throw Error("DELTA_NATIVE_STRUCTURE: platform tool connector");
            var pose = LocationOf(tool.Socket);
            nodes.Add(new(StringComparer.Ordinal)
            {
                ["id"] = "TCP", ["parent"] = "R_Axis", ["kind"] = "tool", ["origin"] = Position(pose).Coordinates,
                ["rotation"] = KinematicSolveBake.Euler(pose), ["holderClass"] = tool.Id,
                ["number"] = int.TryParse(Parameter(tool.Socket, "ExternalToolNumber"), out int number) && number > 0 ? number : 1
            });
        }

        (object?, JsonElement?, object[]?) ReadSolver()
        {
            try { return SolveProfile(); }
            catch (McpException) { return (null, null, null); }
        }

        (object, JsonElement?, object[]) SolveProfile()
        {

            var center = Position(LocationOf(traveler));
            var up = center.Normalized * -1;
            var firstOrigin = Position(LocationOf(upper));
            var x = (firstOrigin - up * firstOrigin.Dot(up)).Normalized;
            var y = up.Cross(x);
            var origin = up * firstOrigin.Dot(up);
            var attachPoint = Position(LocationOf(attachment));
            var lowerPoint = Position(LocationOf(lower));
            var baseRadius = (firstOrigin - origin).Length;
            double platformRadius = 0, rodLength = 0;
            if (!double.IsFinite(baseRadius) || baseRadius < pointTolerance || !double.IsFinite(center.Length) ||
                center.Length < pointTolerance || attachPoint.Length < .01 || lowerPoint.Length < pointTolerance)
                throw Error("DELTA_PROFILE_DEGENERATE");

            var angles = new double[3];
            var minimum = new double[3];
            var maximum = new double[3];
            var mapping = new object[3];
            for (int i = 0; i < 3; i++)
            {
                token.ThrowIfCancellationRequested();
                var arm = arms[i];
                var passive = lowerArms.SingleOrDefault(part => Parent(part) == arm) ?? throw Error("DELTA_NATIVE_STRUCTURE");
                foreach (var pair in rods)
                    if (pair.Count(part => Parent(part) == arm) != 1) throw Error("DELTA_NATIVE_STRUCTURE");
                var armMatrix = LocationOf(arm);
                var armOrigin = Position(armMatrix);
                var (sin, cos) = Math.SinCos(i * 2 * Math.PI / 3);
                var radial = x * cos + y * sin;
                var tangent = up.Cross(radial);
                var axisDirection = new DeltaVector(armMatrix[2], armMatrix[6], armMatrix[10]);
                double axisSign = axisDirection.Dot(tangent);
                var elbow = Point(armMatrix, lowerPoint);
                var linkDirection = elbow - armOrigin;
                var socket = Point(KinematicPoses.Multiply(armMatrix, LocationOf(passive)), attachPoint);
                double radius = (socket - center).Dot(radial);
                double length = (socket - elbow).Length;
                if (i == 0) { platformRadius = radius; rodLength = length; }
                if ((armOrigin - origin - radial * baseRadius).Length > pointTolerance || Math.Abs(Math.Abs(axisSign) - 1) > orientationTolerance ||
                    Math.Abs(linkDirection.Dot(tangent)) > pointTolerance || radius <= pointTolerance ||
                    (socket - center - radial * platformRadius).Length > pointTolerance || Math.Abs(length - rodLength) > pointTolerance)
                    throw Error("DELTA_PROFILE: unsupported non-symmetric geometry");

                var joint = Incoming(arm);
                var axis = Member(arm, "AxisParameters");
                if (TypeName(joint) != "RotaryConnection" || (bool?)Child(joint, "IsLimitsEnabled") != true)
                    throw Error("DELTA_PROFILE: a solver axis requires finite rotational limits");
                double signedScale = Math.CopySign(1, axisSign) * ((double?)Child(axis, "Scale") ?? 1) *
                    ((bool?)Child(joint, "IsInverted") == true ? -1 : 1);
                double design = (double?)Child(joint, "DesignTimeValue") ?? 0;
                var angle = Math.Atan2(-linkDirection.Dot(up), linkDirection.Dot(radial)) * 180 / Math.PI;
                double offset = angle - design * signedScale;
                double a = ((double?)Child(joint, "Min") ?? double.NaN) * signedScale + offset;
                double b = ((double?)Child(joint, "Max") ?? double.NaN) * signedScale + offset;
                if (!double.IsFinite(a) || !double.IsFinite(b) || signedScale == 0 || Math.Abs(b - a) >= 360)
                    throw Error("DELTA_PROFILE: invalid solver range");
                angles[i] = angle;
                minimum[i] = Math.Min(a, b);
                maximum[i] = Math.Max(a, b);
                mapping[i] = new { address = Child(axis, "Address")?.Value, signedScale, offsetDeg = offset, designCommand = design };
            }

            double[] orientation = [x.X, y.X, up.X, 0, x.Y, y.Y, up.Y, 0, x.Z, y.Z, up.Z, 0, 0, 0, 0, 1];
            var geometry = new KinematicDeltaGeometry(baseRadius, platformRadius, lowerPoint.Length, rodLength, minimum, maximum,
                origin.Coordinates, KinematicSolveBake.Euler(orientation));
            JsonElement? designPose = null;
            string? platformBranch = null;
            foreach (string branch in new[] { "negative", "positive" })
            {
                var pose = JsonSerializer.SerializeToElement(KinematicDelta.Run(geometry, angles, null, branch, null, pointTolerance), Json);
                if (pose.GetProperty("status").GetString() != "closed") continue;
                var p = pose.GetProperty("centerMm").Deserialize<double[]>()!;
                if ((new DeltaVector(p[0], p[1], p[2]) - center).Length > pointTolerance) continue;
                designPose = pose;
                platformBranch = branch;
                break;
            }
            if (!designPose.HasValue) throw Error("DELTA_PROFILE: design pose does not close");
            return (new { geometry, platformBranch }, designPose, mapping);
        }

        XElement[] Clones(XElement prototype)
        {
            var entry = registry.SingleOrDefault(record => Member(record, "Key") == prototype);
            return entry == null ? [] : Child(entry, "Value")?.Elements().Select(Read).ToArray() ?? [];
        }
        XElement Parent(XElement node) => Member(Member(Incoming(node), "Parent"), "Owner");
        XElement Incoming(XElement node)
        {
            if (Member(node, "Owner") != root) throw Error("DELTA_NATIVE_STRUCTURE");
            foreach (var socket in Child(node, "ConnectionPlaces")?.Elements().Select(Read) ?? [])
            {
                var reference = Child(socket, "Connection");
                if (reference == null || (bool?)reference.Attribute(Instance + "nil") == true) continue;
                var joint = Read(reference);
                if (Member(joint, "Child") == socket) return joint;
            }
            throw Error("DELTA_NATIVE_STRUCTURE");
        }
        static DeltaVector Position(double[] m) => new(m[3], m[7], m[11]);
        static DeltaVector Point(double[] m, DeltaVector p) => new(m[0]*p.X + m[1]*p.Y + m[2]*p.Z + m[3],
            m[4]*p.X + m[5]*p.Y + m[6]*p.Z + m[7], m[8]*p.X + m[9]*p.Y + m[10]*p.Z + m[11]);
    }
}
