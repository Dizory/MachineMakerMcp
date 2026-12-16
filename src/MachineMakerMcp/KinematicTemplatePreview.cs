using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "preview_kinematic_template", ReadOnly = true, Idempotent = true),
     Description("Вычислить одну позу явного XML после правок в памяти. Показывает системы координат узлов XML, включая переходные звенья. Не открывает OSD и CH, не запускает CAM и не сохраняет файлы.")]
    public static Task<string> PreviewKinematicTemplate(
        [Description("Объект definition с template из inspect_kinematic_template или inspect_standard_template и правками create_kinematic_draft. Для наследуемых схем нужен expand. Имя необязательно, images и hulls игнорируются.")] JsonElement definition,
        [Description("Координаты по адресам, например {\"X\":12,\"B\":30}. Остальные параметры берутся из InitialValue или нуля. У направляющих робота без ParameterName метка previewOnlyAddress=true означает локальную координату предпросмотра. Для записи внешней оси используйте bindRail.")] JsonElement? positions = null,
        CancellationToken cancellationToken = default,
        [Description(RobotInputContract)] JsonElement? robotInput = null) => Run(cancellationToken, async () =>
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("template", out _) ||
            definition.TryGetProperty("swiss", out _))
            throw PreviewError("expected definition.template");
        var plan = await PrepareKinematics(definition, "Preview", Guid.Empty, false, cancellationToken, framesOnly: true);
        if (plan.XmlType != "AbstractMachine") throw PreviewError("use an expanded template");
        var machine = plan.Doc.Root!.Elements("SCType").Single(e => e.Element("Schema") != null);
        return new TemplateFrames(machine, cancellationToken).Solve(plan, positions, robotInput);
    });

    private static McpException PreviewError(string detail) => new("KINEMATIC_TEMPLATE_PREVIEW: " + detail);

    // Keep the XML coordinate frames (including rotary basis changes) rather than
    // trying to recover the original authoring tree from the final machine.
    private sealed partial class TemplateFrames(XElement machine, CancellationToken token)
    {
        private readonly bool isRobot = KinematicAssembly.IsRobot(machine);
        private readonly Dictionary<string, double> dimensions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, KinematicNode> axes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(XElement Source, KinematicNode Node, string Path, bool Active)> nodes = [];
        private readonly ILookup<string, XElement> parameters =
            TemplateChild(machine, "MachineStateParameters").Elements().ToLookup(KinematicCollisions.Id);

        private void ReadFrames()
        {
            if (Child(machine, "MachineDimensions") is { } sizes)
                foreach (var size in sizes.Elements().Where(s => !s.HasElements && s.Attribute("DefaultValueExpression") == null))
                    if (double.TryParse((string?)size.Attribute("DefaultValue"), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) &&
                        !dimensions.TryAdd(KinematicCollisions.Id(size), value))
                        throw PreviewError("ambiguous MachineDimensions");
            var schema = TemplateChild(machine, "Schema");
            Visit(schema, null, "Schema", true, 0);
            if (schema.Descendants().Count(IsBranchElement) != nodes.Count - 1)
                throw PreviewError("unsupported nested node");
        }

        internal (Dictionary<string,double> Commands, object? Report) CommandsForPose(JsonElement? positions, JsonElement? robotInput, bool path = false)
        {
            var flags = KinematicAssembly.Describe(machine) as Dictionary<string, bool> ?? [];
            if (flags.ContainsValue(true) && robotInput == null)
                throw PreviewError("native robot joint couplings require robotInput.model or Internal");
            if (nodes.Count == 0) ReadFrames();
            var commands = KinematicPoses.ReadPositions(positions, axes);
            foreach (var (address, axis) in axes)
                if (commands.TryAdd(address, axis.Home) && (axis.Home < axis.Min || axis.Home > axis.Max))
                    throw PreviewError("InitialValue outside limits, specify a position for " + address);
            return (commands, robotInput == null ? null : ConvertRobotInput(robotInput.Value, commands, flags, path));
        }

        public object Solve(KinematicPlan plan, JsonElement? positions, JsonElement? robotInput)
        {
            var (commands, robotJointConversion) = CommandsForPose(positions, robotInput);
            var schema = TemplateChild(machine, "Schema");
            var frames = new Dictionary<XElement, double[]>();
            var result = new List<object>(nodes.Count);
            foreach (var (source, node, path, active) in nodes)
            {
                token.ThrowIfCancellationRequested();
                double? position = node.Address == null ? null : commands[node.Address];
                double? displacement = position.HasValue ? node.Displacement(position.Value) : null;
                var local = Frame(source, path);
                if (displacement.HasValue)
                    local = KinematicPoses.Multiply(local, KinematicPoses.JointMatrix(node, displacement.Value, false));
                var world = source == schema ? local : KinematicPoses.Multiply(frames[source.Parent!], local);
                if (world.Any(v => !double.IsFinite(v))) throw PreviewError("nonfinite matrix at " + path);
                frames.Add(source, world);
                result.Add(new
                {
                    node.Id, node.Parent, path, node.Kind, type = TemplateXmlType(source), active,
                    node.ParameterId, node.Address, channel = node.IsMotion ? node.Channel : (int?)null,
                    previewOnlyAddress = node.IsMotion && node.ParameterId == null,
                    position, displacement, motionUnits = node.Kind switch { "linear" => "mm", "rotary" => "deg", _ => null },
                    positionUnits = node.Stations.HasValue ? "index" :
                        node.Kind switch { "linear" => "mm", "rotary" => "deg", _ => null },
                    coordinatesMm = new[] { world[3], world[7], world[11] }, localMatrix = local, worldMatrix = world
                });
            }
            return new
            {
                plan.Name, plan.Group, scope = "xmlNodeFrames", units = "mm", angleUnits = "deg",
                matrixLayout = "rowMajor", vectorConvention = "column", axisPositions = commands,
                bakedImageFrames = plan.Transforms, robotJointConversion,
                nodes = result, addedDrives = new { plan.RequiresExternalCoordination, plan.NonlinearDrives }
            };
        }

        private void Visit(XElement source, string? parent, string path, bool active, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 160 || nodes.Count >= 4096 || path.Length > 4096)
                throw PreviewError("schema size limit");
            string id = KinematicCollisions.Id(source);
            var type = TemplateXmlType(source);
            var kind = parent == null ? "base" : type switch
            {
                "TToolHolderNode" or "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder" => "tool",
                "TWorkpieceHolderNode" => "workpiece",
                _ => "fixed"
            };
            var node = new KinematicNode(id, parent, kind, [0,0,0], [0,0,1], null, 0,0,0,0,"CNC",0,0,null);
            string? parameter = Text(source, "ParameterName");
            string? mode = Text(source, "AxisType");
            if (type == "TMachineAxis" && mode == "Linear" && DisabledRobotCoordinate(source, path, parameter))
            {
                active = false;
            }
            else if (parameter == null && mode == "Linear" && type == "TMachineAxis" &&
                RobotRail(source, path, node) is { } rail)
            {
                node = rail;
            }
            else if (mode is "Linear" or "Rotary")
            {
                if (type is not ("TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ") ||
                    string.IsNullOrEmpty(parameter) || parameters[parameter].Take(2).ToArray() is not [var axis] ||
                    !IsTemplateAxis(axis) || Text(axis, "Address") is not { Length: > 0 } address)
                    throw PreviewError("unresolved axis at " + path);
                double[] direction = [0,0,1];
                if (mode == "Linear")
                {
                    if (Child(source, "Direction") is { } vector)
                        direction = Vector(vector, "X", "Y", "Z");
                    else if (type.StartsWith("TToolAxis", StringComparison.Ordinal))
                    {
                        direction = [0,0,0];
                        direction[type[^1] - 'X'] = 1;
                    }
                    else throw PreviewError("missing Direction at " + path);
                    double length = Math.Sqrt(direction.Sum(d => d*d));
                    if (!double.IsFinite(length) || Math.Abs(length - 1) > 1e-5)
                        throw PreviewError("expected unit Direction at " + path);
                    direction = direction.Select(d => d / length).ToArray();
                }
                double channel = Number(source, "Channel", 0);
                if (channel < 0 || channel > int.MaxValue || channel != Math.Truncate(channel))
                    throw PreviewError("invalid Channel at " + path);
                node = node with
                {
                    Kind = mode == "Linear" ? "linear" : "rotary", ParameterId = parameter, Address = address,
                    Direction = direction, Channel = (int)channel, Scale = Number(source, "Scale", 1),
                    Min = Number(axis, "Min", double.MinValue), Max = Number(axis, "Max", double.MaxValue),
                    Home = Number(axis, "InitialValue", 0), Design = Number(axis, "DesignTimeValue", 0)
                };
                if (node.Min > node.Max || node.Scale == 0) throw PreviewError("axis limits or scale at " + path);
                if (mode == "Rotary" && Text(axis, "AxisControl") == "Indexed" &&
                    Number(axis, "Incr", 0) == 1 && node.Min == 0 && node.Max is >= 1 and < int.MaxValue &&
                    double.IsInteger(node.Max) && Math.Abs(Math.Abs(node.Scale)*(node.Max+1)-360) < 1e-6)
                {
                    if (!double.IsInteger(node.Home)) throw PreviewError("invalid station index at " + path);
                    node = node with { Stations = (int)node.Max + 1 };
                }
            }
            else if (!string.IsNullOrEmpty(parameter) || mode is not (null or "" or "Fixed") ||
                     type is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ")
                throw PreviewError("unsupported axis at " + path);
            if (node.Address is { } motionAddress && !axes.TryAdd(motionAddress, node) &&
                (node.ParameterId == null || axes[motionAddress].ParameterId != node.ParameterId))
                throw PreviewError("ambiguous address " + motionAddress);
            nodes.Add((source, node, path, active));

            string? selected = type == "TCaseNode" ? Text(source, "ActiveNode") : null;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in source.Elements())
            {
                if (!IsBranchElement(child))
                {
                    if (child.Element("Matrix") != null || child.Element("ImageFile") != null ||
                        child.Element("ParameterName") != null || child.Element("AxisType") != null ||
                        TemplateXmlType(child)?.EndsWith("Node", StringComparison.Ordinal) == true)
                        throw PreviewError("unsupported node at " + path + "/" + KinematicCollisions.Id(child));
                    continue;
                }
                string key = KinematicCollisions.Id(child);
                if (key.Length == 0 || key.Contains('/') || !ids.Add(key)) throw PreviewError("invalid child at " + path);
                Visit(child, id, path + "/" + key, active && (selected == null || selected == key), depth + 1);
            }
            if (type == "TCaseNode" && (selected == null || !ids.Contains(selected)))
                throw PreviewError("unresolved ActiveNode at " + path);
        }

        private double[] Frame(XElement source, string path)
        {
            var matrix = Child(source, "Matrix");
            var mount = Child(source, "TransformData");
            if (matrix == null && mount == null) return Identity;
            if (matrix != null && (matrix.Attribute("DefaultValue") != null ||
                matrix.Attribute("DefaultValueExpression") != null || !string.IsNullOrWhiteSpace(matrix.Value)))
                throw PreviewError("matrix at " + path);
            var pose = new KinematicNode("", null, "fixed", [0,0,0], [0,0,1], null,0,0,0,0,"CNC",0,0,null);
            if (matrix?.Elements().ToArray() is [var transform] && TemplateXmlType(transform) == "TComplexTransformation3d")
            {
                var rotation = TemplateChild(transform, "Rotation");
                if (Text(rotation, "Convention") != "EulerXYZ") throw PreviewError("rotation convention at " + path);
                pose = pose with { Origin = Vector(TemplateChild(transform, "Translation"), "X","Y","Z"),
                    Rotation = Vector(rotation, "R1","R2","R3") };
            }
            else if (matrix != null)
            {
                foreach (var item in matrix.Elements())
                {
                    string? type = TemplateXmlType(item);
                    if (type is not ("TRotateX" or "TRotateY" or "TRotateZ" or "TTranslateX" or "TTranslateY" or "TTranslateZ"))
                        throw PreviewError("unsupported transform at " + path);
                    bool translation = type.StartsWith("TTranslate", StringComparison.Ordinal);
                    var vector = translation ? pose.Origin : pose.Rotation;
                    vector[type[^1] - 'X'] += Literal(item, matrixTranslation: translation);
                }
            }
            if (mount != null)
            {
                var origin = Vector(mount, "X","Y","Z");
                var rotation = Vector(mount, "Rx","Ry","Rz");
                if (matrix != null && (!origin.SequenceEqual(pose.Origin) || !rotation.SequenceEqual(pose.Rotation)))
                    throw PreviewError("conflicting equipment poses at " + path);
                pose = pose with { Origin = origin, Rotation = rotation };
            }
            return KinematicPoses.JointMatrix(pose, 0, false);
        }

        private static XElement? Child(XElement source, string key) =>
            source.Elements().Where(e => KinematicCollisions.Id(e) == key).Take(2).ToArray() switch
            {
                [] => null, [var e] => e, _ => throw PreviewError("duplicate " + key)
            };

        private static string? Text(XElement source, string key) => Child(source, key) is { } field ? Scalar(field) : null;

        private static string Scalar(XElement field) =>
            !field.HasElements && string.IsNullOrWhiteSpace(field.Value) && field.Attribute("DefaultValueExpression") == null &&
            field.Attribute("DefaultValue") is { } value ? value.Value : throw PreviewError("expected literal " + KinematicCollisions.Id(field));

        private double[] Vector(XElement source, string x, string y, string z) =>
            [Number(source, x, 0), Number(source, y, 0), Number(source, z, 0)];

        private double Number(XElement source, string key, double fallback) =>
            Child(source, key) is { } field ? Literal(field) : fallback;

        private double Literal(XElement field, bool matrixTranslation = false)
        {
            string value = Scalar(field);
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) && double.IsFinite(result))
                return result;
            if (matrixTranslation && KinematicDimensions.TryReadMatrixLink(machine, value, out result))
                return result;
            if (value.Contains("[MachineDimensions.", StringComparison.Ordinal))
                return KinematicDimensions.Evaluate(value, dimensions);
            throw PreviewError("expected finite number at " + KinematicCollisions.Id(field));
        }
    }
}
