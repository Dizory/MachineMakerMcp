using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using static MachineMakerMcp.MachineCoreHost;

namespace MachineMakerMcp;

internal static partial class RobotTcpWorker
{
    internal const string InputError = "ROBOT_TCP_INPUT_INVALID";
    private const string ProfileError = "ROBOT_TCP_PROFILE_UNAVAILABLE";
    private const string ResourceError = "ROBOT_TCP_RESOURCES_INVALID";
    private const string OutputError = "ROBOT_TCP_POSE_INVALID";
    private const string WorkerError = "ROBOT_TCP_WORKER_FAILED";
    private const string MathNamespace = "MachineCore.Mathematics.";
    private const string TransformNamespace = "MachineCore.Helpers.Transformations.";
    private static readonly string[] Orientations = ["Default", "XPositive", "XNegative", "YPositive", "YNegative", "ZNegative"];

    internal sealed record Job(string? Template, double[]? Position, double[]? Rotation,
        double? ToolLength, string? ToolOrientation, string? NodeId = null);
    private sealed record Profile(string Template, string Brand, string[] RotationFields,
        string RotationUnits, string Format, string? Resource, string? MappingStatus);

    internal static string ErrorCode(string message) => message is InputError or ProfileError or ResourceError
        or OutputError or EditorBuild.Error or "CAM_PATH_REQUIRED" ? message : WorkerError;

    internal static void Validate(Job job, string? rotationUnits = null)
    {
        if (job.Template == null)
        {
            if (job.Position != null || job.Rotation != null || job.ToolLength != null || job.ToolOrientation != null || job.NodeId != null)
                throw new InvalidDataException(InputError);
            return;
        }

        if (string.IsNullOrWhiteSpace(job.Template) || job.Template.Length > 128 ||
            job.Template.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            job.Position is not { Length: 3 } || !Numeric(job.Position) ||
            job.Rotation is not { Length: 3 or 4 } || !Numeric(job.Rotation) ||
            job.ToolLength is not double length || !float.IsFinite((float)length) ||
            (job.ToolOrientation != null && !Orientations.Contains(job.ToolOrientation)))
            throw new InvalidDataException(InputError);

        if (rotationUnits == null) return;
        bool quaternion = rotationUnits == "quaternion";
        if (job.Rotation.Length != (quaternion ? 4 : 3) ||
            (quaternion && Math.Abs(job.Rotation.Sum(value => value * value) - 1) > 1e-6))
            throw new InvalidDataException(InputError);
    }

    private static bool Numeric(IEnumerable<double> values) => values.All(value => float.IsFinite((float)value));

    internal static async Task Run()
    {
        var job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput())
            ?? throw new InvalidDataException(InputError);
        Validate(job);
        // Resolve inherited templates from the verified installation assets only.
        var host = new MachineCoreHost("");
        if (host.VerifiedCoreSha256 != EditorBuild.CoreEe2cac || host.EditorVersion is not { } version)
            throw new InvalidDataException(EditorBuild.Error);

        Dictionary<string, string> resources;
        try
        {
            host.RegisterBrandMapping();
            resources = MillingResources.LoadPinnedTexts(MachineTools.Root, Pins);
            foreach (var key in resources.Keys)
                resources[key] = resources[key].TrimStart('\uFEFF');
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(ResourceError);
        }

        var transforms = host.Core(TransformNamespace + "TcpTransforms");
        object mapping = transforms.GetProperty("Brands")!.GetValue(null)!;
        var templates = ReadTemplates(resources);
        Profile[] profiles = ReadProfiles(mapping, templates).OrderBy(profile => profile.Template, StringComparer.Ordinal).ToArray();
        const string schema = "mm.native-robot-tcp/1";
        if (job.Template == null)
        {
            Write(new
            {
                schema, editorVersion = version, positionUnits = "mm", toolOrientations = Orientations,
                profiles = profiles.Select(profile => new
                {
                    profile.Template, profile.Brand, profile.RotationFields, profile.RotationUnits,
                    profile.Format, profile.MappingStatus, available = profile.Resource != null
                })
            });
            return;
        }

        var matches = profiles.Where(profile => profile.Template == job.Template).ToArray();
        if (matches.Length != 1 || matches[0].Resource is not string resource)
            throw new InvalidDataException(ProfileError);
        var profile = matches[0];
        Validate(job, profile.RotationUnits);
        string orientation = job.ToolOrientation ?? "Default";
        var pose = Compose(host, transforms, resources, resource, profile, job, orientation);
        Write(new
        {
            schema, editorVersion = version, profile.Template, profile.Brand, profile.RotationFields,
            profile.RotationUnits, profile.MappingStatus, positionUnits = "mm",
            toolOrientation = orientation, toolLength = job.ToolLength,
            tcpInToolOwner = pose.Frame, tcpVisualWithOwnerAtConnector = pose.Visual,
            frameEdit = KinematicTcp.FrameEdit(job.NodeId, pose.Frame)
        });
    }

    private static void Write(object value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));

    private static Dictionary<string, string?> ReadTemplates(Dictionary<string, string> resources)
    {
        var templates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (asset, xml) in resources)
        {
            var document = new XmlDocument { XmlResolver = null };
            document.LoadXml(xml);
            foreach (XmlElement element in document.DocumentElement!.ChildNodes.OfType<XmlElement>())
            {
                if (element.Name != "SCType" || element.GetAttribute("ID") is not { Length: > 0 } id)
                    continue;
                if (!templates.TryAdd(id, asset)) templates[id] = null;
            }
        }
        return templates;
    }

    private static IEnumerable<Profile> ReadProfiles(object nativeMapping, Dictionary<string, string?> templates)
    {
        dynamic mapping = nativeMapping;
        foreach (dynamic entry in (IEnumerable)mapping.Brands)
        {
            string format = entry.RotationFormat.ToString();
            string units = format switch
            {
                "Quaternion" => "quaternion",
                "AxisAngleRad" => "rad",
                _ => "deg"
            };
            var fields = ((IEnumerable)entry.Fields).Cast<dynamic>().Take(units == "quaternion" ? 4 : 3)
                .Select(field => (string)field.Id).ToArray();
            foreach (dynamic template in (IEnumerable)entry.Templates)
            {
                string name = template.Name;
                templates.TryGetValue(name, out string? resource);
                yield return new Profile(name, (string)entry.Name, fields, units, format, resource,
                    (string?)template.Rotation?.Status);
            }
        }
    }

    private static (double[] Frame, double[] Visual) Compose(MachineCoreHost host, Type transforms,
        Dictionary<string, string> resources, string resource, Profile profile, Job job, string orientationName)
    {
        host.Register("ILogger");
        host.Register("ICAMUtilsProvider");
        var deserializer = host.Core(Scheme + "MachineSchemeDeserializer");
        Func<string, string?> readResource = path =>
            resources.GetValueOrDefault(Path.GetFileName(path.Replace('\\', '/')));
        deserializer.GetProperty("InternalResourceText")!.SetValue(null, readResource);

        var document = new XmlDocument { XmlResolver = null };
        document.LoadXml(resources[resource]);
        var read = deserializer.GetMethod("LoadSCCollectionItems", [typeof(string), typeof(XmlDocument), typeof(bool)])!;
        var collection = (IEnumerable)read.Invoke(null, [resource, document, true])!;
        var template = collection.Cast<dynamic>().SingleOrDefault(item => (string)item.Id == profile.Template)
            ?? throw new InvalidDataException(ProfileError);

        // MachineCore's class-based facade resolves an implicit template. Use its same parser
        // and convention service with the exact catalog ID selected by the caller.
        var helper = host.Core(TransformNamespace + "RobotTemplateHelper");
        var orderData = helper.GetMethod("ParseRobotTemplateToolBlockTransforms", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [(object)template])!;
        var boundary = host.Core(TransformNamespace + "TcpMathBoundary");
        var order = boundary.GetMethod("ToPure", BindingFlags.Static | BindingFlags.NonPublic,
            null, [orderData.GetType()], null)!.Invoke(null, [orderData])!;
        if (!(bool)((dynamic)order).IsDefined)
            throw new InvalidDataException(ProfileError);

        var vector = host.Math.GetType(MathNamespace + "Vector3D", true)!;
        var robotData = host.Core(Scheme + "MachineSchemeData.RobotData");
        var readAdditional = robotData.GetMethod("TryLoadAdditionalTurn", [host.Core(Model + "MachineScheme.SCType"), vector.MakeByRefType()])!;
        object?[] additional = [(object)template, null];
        bool hasAdditional = (bool)readAdditional.Invoke(null, additional)!;
        var orientationType = host.Core(Model + "Connectors.ConnectionPlace+ToolOrientations");
        object orientation = Enum.Parse(orientationType, orientationName);
        object orientationDeg = Call(host.Core(Model + "Assembly.Assembly"), "GetToolOrientationTurn", orientation);
        var inputsType = host.Math.GetType(MathNamespace + "TcpFrameInputs", true)!;
        object inputs = inputsType.GetConstructors().Single().Invoke(
            [order, hasAdditional, additional[1], orientationName, orientationDeg, job.ToolLength!.Value]);
        object position = Activator.CreateInstance(vector, job.Position![0], job.Position[1], job.Position[2])!;
        object convention = transforms.GetProperty("Convention")!.GetValue(null)!;
        var serviceType = convention.GetType();
        var compose = serviceType.GetMethods().Single(method => method.Name == "ComposeFrame" &&
            method.GetParameters()[0].ParameterType == typeof(string));
        dynamic result = compose.Invoke(convention, [profile.Brand, inputs, position, job.Rotation!])!;
        dynamic rotation = result.Item2;
        dynamic translation = result.Item1;
        dynamic matrix = rotation.ToMatrix(false);
        matrix.m03 = translation.X;
        matrix.m13 = translation.Y;
        matrix.m23 = translation.Z;
        var visualize = serviceType.GetMethods().Single(method => method.Name == "VisualInConnector" &&
            method.GetParameters()[0].ParameterType == typeof(string));
        var visual = visualize.Invoke(convention, [profile.Brand, (object)translation, (object)rotation, additional[1]])!;
        return (ReadMatrix(matrix), ReadMatrix((dynamic)visual));
    }

    private static double[] ReadMatrix(dynamic matrix)
    {
        double[] values = [
            matrix.m00, matrix.m01, matrix.m02, matrix.m03,
            matrix.m10, matrix.m11, matrix.m12, matrix.m13,
            matrix.m20, matrix.m21, matrix.m22, matrix.m23,
            matrix.m30, matrix.m31, matrix.m32, matrix.m33
        ];
        return Numeric(values) && AssemblyTools.IsRigid(values)
            ? values : throw new InvalidDataException(OutputError);
    }
}
