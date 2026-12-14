using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace MachineMakerMcp;

// MachineCore registers global services. Run exactly one job per process.
internal static class MillingWorker
{
    private const string Model = "Assets.Scripts.Model.";
    private const string Scheme = "Assets.Scripts.Serialization.MachineScheme.";
    private sealed record Image(byte[] Bytes, double[] Matrix, bool EmptyAxis);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Job(string Path, JsonElement Layout, JsonElement Poses, string[]? AllowEmptyAxes = null);

    internal static async Task Run()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
        };
        var job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput(), options)
            ?? throw new JsonException();
        var path = job.Path;
        var json = await AssemblyTools.CheckMillingExport(path, job.Layout, job.Poses, CancellationToken.None, job.AllowEmptyAxes);
        using var checkedPlan = JsonDocument.Parse(json);
        var plan = checkedPlan.RootElement;
        if (!plan.GetProperty("inputsAccepted").GetBoolean())
            throw new InvalidDataException("MILLING_INPUT_REJECTED");

        var source = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var images = new Dictionary<string, Image>(StringComparer.Ordinal);
        foreach (var row in plan.GetProperty("assignments").EnumerateArray())
        {
            string target = row.GetProperty("target").GetString()!;
            if (target is not ("Base" or "X" or "Y" or "Z")) throw new InvalidDataException();
            string file = AssemblyTools.LocalFile(source, row.GetProperty("model").GetString()!);
            using var stream = File.OpenRead(file);
            if (stream.Length is < 105 or > 32 * 1024 * 1024) throw new InvalidDataException();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.GetProperty("sha256").GetString())
                throw new InvalidDataException("OSD_DIGEST_MISMATCH");
            images.Add(target, new(bytes, row.GetProperty("matrixRowMajor").Deserialize<double[]>()!,
                row.GetProperty("status").GetString() == "EMPTY_AXIS"));
        }
        var output = Directory.CreateTempSubdirectory("MM-");
        string id = "MM_" + Guid.NewGuid().ToString("N");
        try
        {
            var result = await Create(images, output.FullName, id);
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        catch
        {
            // Only our own fresh directory can contain a partially written machine.
            if (output.Exists && !output.Attributes.HasFlag(FileAttributes.ReparsePoint))
                output.Delete(recursive: true);
            throw;
        }
    }

    private static async Task<object> Create(Dictionary<string, Image> images, string folder, string id)
    {
        string cam = Environment.GetEnvironmentVariable("MM_CAM_EXE") ?? "";
        if (!Path.IsPathFullyQualified(cam) || !File.Exists(cam) ||
            !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CAM_PATH_REQUIRED");
        var resources = MillingResources.Load(MachineTools.Root);
        var managed = Path.Combine(MachineTools.Root, "MachineMaker_Data", "Managed");
        var core = Assembly.LoadFrom(Path.Combine(managed, "MachineCore.dll"));
        var math = Assembly.LoadFrom(Path.Combine(managed, "MachineCore.Math.dll"));
        Type Core(string name) => core.GetType(name, true)!;
        dynamic New(string name) => Activator.CreateInstance(Core(Model + name))!;
        var host = new ServiceState(cam);
        void Register(string name)
        {
            var contract = Core(name);
            var proxy = DispatchProxy.Create(contract, typeof(Services));
            ((Services)proxy).State = host;
            contract.GetMethod("SetInstance")!.Invoke(null, [proxy]);
        }
        Register("ILogger");
        Register("ICAMUtilsProvider");
        var reader = Core(Scheme + "MachineSchemeDeserializer");
        string guid = Guid.NewGuid().ToString("B");
        dynamic collection = Call(reader, "LoadInheritedFromAbstractMachine", id);
        Register("IGuidGenerator");
        Register("ILocalizationProvider");
        dynamic assembly = host.Assembly = New("Assembly.Assembly");
        dynamic load = host.Load = New("Assembly.AssemblyDeserializationSession");
        Register("IAssemblyProvider");
        Func<string, string> geometry = name => name == MillingResources.Template
            ? resources.Geometry : throw new InvalidDataException("UNKNOWN_LAYOUT");
        Func<string, string> extensions = name => Path.GetFileName(name) == "MillingMachineExtensions"
            ? resources.Extensions : throw new InvalidDataException("UNKNOWN_RESOURCE");
        Core(Model + "Mechanisms.GenericGeometryTemplate").GetProperty("TextLoader")!.SetValue(null, geometry);
        reader.GetProperty("InternalResourceText")!.SetValue(null, extensions);
        dynamic machine = New("Mechanisms.MillingMachine");
        machine.EnableGeneric();
        if (!machine.ChangeKinematicsByTemplateType(MillingResources.Template))
            throw new InvalidDataException("TEMPLATE_LOAD_FAILED");
        dynamic save = host.Save = New("Assembly.AssemblySerializationSession");
        assembly.Mechanisms.Add(machine);
        save.Start();
        save.SetMechanisms(assembly.Mechanisms);
        var imageFolder = Directory.CreateDirectory(Path.Combine(folder, "Images")).FullName;
        save.SetSchemeMainFolder(folder);
        save.SetMachineCollection(collection);
        collection.Caption = id;
        var ext = Core(Model + "MachineScheme.SCTypeExtensions");
        Call(ext, "AddChildObject", (object)collection, "GUID", guid, false);
        Call(ext, "AddChildObject", (object)collection, "Name", id, false);
        dynamic schema = GetSchema(ext, collection);
        Call(ext, "MakeObjectByType", (object)schema, (object)collection.XMLObjectType, null, null);
        schema.Parent = collection;
        var matrixType = math.GetType("MachineCore.Mathematics.Matrix4x4D", true)!;
        var original = Nodes((object)machine);
        foreach (var (axis, image) in images)
        {
            dynamic visual = original[axis].VisualModel;
            var file = Path.Combine(imageFolder, axis + ".osd");
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                MillingImage.WriteCopy(stream, image.Bytes);
            visual.FileName = file;
            object matrix = Activator.CreateInstance(matrixType)!;
            for (int i = 0; i < 16; i++)
                matrixType.GetField($"m{i / 4}{i % 4}")!.SetValue(matrix, image.Matrix[i]);
            object location = visual.Location;
            location.GetType().GetMethod("SetMatrixD")!.Invoke(location, [matrix]);
        }
        Call(Core(Scheme + "MachineSchemeData.MillingMachineData"), "SaveMillingMachine",
            (object)schema, (object)machine);
        var writer = Core(Scheme + "MachineSchemeSerializer");
        string xml = Path.Combine(folder, id + ".xml");
        if (!(bool)Call(writer, "SaveToPath", (object)save.GetResultSCCollection(), xml))
            throw new InvalidDataException("SAVE_FAILED");
        var doc = new XmlDocument { XmlResolver = null };
        doc.Load(xml);
        var root = doc.SelectSingleNode($"/SCCollection/SCType[@Type='AbstractMachine' and @ID='{id}']");
        if (!(bool)Call(writer, "CheckSchemeContentHash", doc) ||
            root?.SelectSingleNode("GUID/@DefaultValue")?.Value != guid ||
            root.SelectSingleNode("Name/@DefaultValue")?.Value != id ||
            doc.SelectNodes("//ImageFile")!.Count != images.Count) throw new InvalidDataException("XML_MISMATCH");
        load.Start();
        load.SetSCCollectionItems(Call(reader, "LoadSCCollectionItemsFromPath", xml, true), xml);
        dynamic task = Call(Core(Scheme + "MachineSchemeDataConverter"), "LoadMechanismFromXML",
            (object)load.Schema, folder, true);
        await (Task)task;
        if (task.Result.Count != 1) throw new InvalidDataException("MACHINE_COUNT");
        var restored = Nodes((object)task.Result[0]);
        foreach (var (axis, node) in restored)
        {
            for (int i = 0; i < 16; i++)
                if (node.Location.MatrixD[i / 4, i % 4] != original[axis].Location.MatrixD[i / 4, i % 4])
                    throw new InvalidDataException("JOINT_MISMATCH");
            string? file = node.VisualModel.FileName;
            if (!images.TryGetValue(axis, out var image))
            {
                if (!string.IsNullOrEmpty(file)) throw new InvalidDataException("EXTRA_IMAGE");
                continue;
            }
            if (file != Path.Combine(imageFolder, axis + ".osd")) throw new InvalidDataException("IMAGE_PATH");
            if (image.EmptyAxis)
            {
                // A metadata-only OSD has a pose but no mesh for OSDReader.Read.
                MillingImage.Verify(image.Bytes, File.ReadAllBytes(file), image.Matrix);
                dynamic pose = Call(Core(Model + "OSD.OSDReader"), "GetMatrixFromOSD", file);
                for (int i = 0; i < 16; i++)
                    if (!(Math.Abs((double)pose[i / 4, i % 4] - image.Matrix[i]) <= 1e-8))
                        throw new InvalidDataException("POSE_MISMATCH");
                continue;
            }
            var response = await MachineTools.ReadOsd(file, null, CancellationToken.None,
                data => MillingImage.Verify(image.Bytes, data, image.Matrix));
            using var mesh = JsonDocument.Parse(response);
            var saved = mesh.RootElement.GetProperty("matrixRowMajor").Deserialize<double[]>()!;
            if (saved.Length != 16 || saved.Where((x, i) => !(Math.Abs(x - image.Matrix[i]) <= 1e-8)).Any())
                throw new InvalidDataException("POSE_MISMATCH");
        }
        return new { id, guid, xml, imageCount = images.Count, readBack = true };
    }

    private static Dictionary<string, dynamic> Nodes(dynamic machine)
    {
        var result = new Dictionary<string, dynamic>();
        foreach (dynamic node in machine.Nodes)
        {
            dynamic? parent = node.GetIncomingConnectionPlace(true)?.Connection?.Parent?.Owner;
            string name = parent is null ? "Base" : node.AxisParameters?.Address ?? "Enclosure";
            if (name == "X" ? parent?.AxisParameters?.Address != "Y" :
                parent is not null && !ReferenceEquals(parent, machine.BaseNode))
                throw new InvalidDataException("PARENT_MISMATCH");
            result.Add(name, node);
        }
        if (!result.Keys.ToHashSet().SetEquals(["Base", "Enclosure", "X", "Y", "Z"]))
            throw new InvalidDataException("NODE_MISMATCH");
        return result;
    }

    private static object GetSchema(Type ext, object collection)
    {
        foreach (var name in new[] { "GetChildByType", "GetChildById" })
        {
            var getter = ext.GetMethods().Single(m => m.Name == name &&
                m.GetParameters().Length == 3 && m.GetParameters()[2].IsOptional);
            if (getter.Invoke(null, [collection, "Schema", null]) is { } schema) return schema;
        }
        throw new InvalidDataException("NO_SCHEMA");
    }

    private static dynamic Call(Type type, string method, params object?[] args) =>
        type.InvokeMember(method, BindingFlags.InvokeMethod | BindingFlags.Static | BindingFlags.Public,
            null, null, args)!;

    internal sealed class ServiceState(string path)
    {
        internal readonly string Cam = path;
        internal object? Assembly, Load, Save;
    }

    public class Services : DispatchProxy
    {
        internal ServiceState State = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "GetCAMExeFilePath" => State.Cam,
            "get_Assembly" => State.Assembly,
            "get_LoadSession" => State.Load,
            "get_SaveSession" => State.Save,
            "Message" or "Error" or "Warning" => null,
            "IsLocalizableTableKey" => false,
            "Generate" => Guid.NewGuid().ToString(args![0] is true ? "N" : "D"),
            "GetEnglishStringValue" => args![0]?.ToString(),
            _ => throw new NotSupportedException(method?.Name)
        };
    }
}
