using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using static MachineMakerMcp.MachineCoreHost;

namespace MachineMakerMcp;

internal static class ConveyorWorker
{
    internal const string InputError = "CONVEYOR_DEFINITION_INVALID";
    private const string BuildError = "CONVEYOR_NATIVE_BUILD_FAILED";
    private const string CapacityError = "CONVEYOR_GEOMETRY_CAPACITY";
    private const string ReadError = "CONVEYOR_READBACK_FAILED";
    private const string NativeNamespace = Model + "Mechanisms.Conveyors.";

    internal sealed record Job(string Caption, JsonElement Definition);
    internal sealed record Receipt(string Id, string Version, int Sections, string[] Images, string XmlSha256);

    internal static string ErrorCode(string message) => message is InputError or BuildError or ReadError or CapacityError
        or EditorBuild.Error or "CAM_PATH_REQUIRED" or ReadError + "_ROOT" or ReadError + "_HASH"
        or ReadError + "_FILE" or ReadError + "_IMAGE_SET" or ReadError + "_NODE" or ReadError + "_TYPE"
        or ReadError + "_DEFINITION" or ReadError + "_GEOMETRY" ? message : BuildError;

    internal static void Validate(Job job)
    {
        if (string.IsNullOrWhiteSpace(job.Caption) || job.Caption.Length > 128 ||
            job.Caption.Any(char.IsControl) || job.Definition.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(InputError);
        if (!job.Definition.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number != 1 ||
            !job.Definition.TryGetProperty("sections", out var sections) ||
            sections.ValueKind != JsonValueKind.Array || sections.GetArrayLength() is < 1 or > 128 ||
            job.Definition.GetRawText().Length > 1024 * 1024)
            throw new InvalidDataException(InputError);
    }

    internal static async Task Run()
    {
        Job? job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput());
        if (job is null) throw new InvalidDataException(InputError);
        Validate(job);

        var host = new MachineCoreHost(CamPath());
        if (host.EditorVersion is not ("19.0.0.5" or "20.0.1.7") ||
            host.VerifiedCoreSha256 != EditorBuild.CoreEe2cac)
            throw new InvalidDataException(EditorBuild.Error);

        host.Register("ILogger");
        host.Register("ICAMUtilsProvider");
        host.Register("IGuidGenerator");
        host.Register("ILocalizationProvider");
        host.RegisterBrandMapping();
        dynamic assembly = host.Assembly = host.New("Assembly.Assembly");
        dynamic load = host.Load = host.New("Assembly.AssemblyDeserializationSession");
        dynamic save = host.Save = host.New("Assembly.AssemblySerializationSession");
        host.Register("IAssemblyProvider");

        var storage = host.Core(NativeNamespace + "ConveyorStorage");
        dynamic parsed = Call(storage, "Parse", job.Definition.GetRawText());
        if (!(bool)parsed.IsReadable) throw new InvalidDataException(InputError);
        object definition = parsed.Definition;
        string canonical;
        try
        {
            canonical = Call(storage, "ToJson", definition);
        }
        catch (TargetInvocationException ex) when
            (ex.InnerException?.GetType().FullName == NativeNamespace + "ConveyorValidationException")
        {
            throw new InvalidDataException(InputError);
        }

        CheckGeometryCapacity(host, (IEnumerable)((dynamic)definition).Sections);

        string id = "MM_" + Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Path.GetTempPath(), id);
        if (Path.Exists(folder)) throw new InvalidDataException(BuildError);
        string images = Directory.CreateDirectory(Path.Combine(folder, "Images")).FullName;
        dynamic conveyor = Call(host.Core(NativeNamespace + "ConveyorBuilder"), "Create", definition, job.Caption);
        host.Mechanism = conveyor;
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic node in conveyor.Nodes)
        {
            dynamic visual = node.VisualModel;
            object? stream = visual.VisualDataStream;
            visual.FileName = "";
            if (stream is null) continue;
            if (stream is not byte[] { Length: > 0 } bytes || !Guid.TryParse((string)node.GUID, out var guid))
                throw new InvalidDataException(BuildError);
            string file = guid.ToString("D") + ".osd";
            string path = Path.Combine(images, file);
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(bytes);
            visual.FileName = path;
            expected.Add(file, Digest(bytes));
        }
        if (expected.Count == 0) throw new InvalidDataException(BuildError);

        var reader = host.Core(Scheme + "MachineSchemeDeserializer");
        var writer = host.Core(Scheme + "MachineSchemeSerializer");
        var ext = host.Core(Model + "MachineScheme.SCTypeExtensions");
        dynamic collection = Call(reader, "LoadInheritedFromAbstractMachine", id);
        collection.Caption = job.Caption;
        Call(ext, "AddChildObject", (object)collection, "GUID", Guid.NewGuid().ToString("B"), false);
        Call(ext, "AddChildObject", (object)collection, "Name", id, false);

        assembly.Mechanisms.Add(conveyor);
        save.Start();
        save.SetMechanisms(assembly.Mechanisms);
        save.SetSchemeMainFolder(folder);
        save.SetMachineCollection(collection);
        dynamic schema = GetSchema(ext, (object)collection);
        Call(ext, "MakeObjectByType", (object)schema, (object)collection.XMLObjectType, null, null);
        schema.Parent = collection;
        dynamic mechanism = Call(host.Core(Scheme + "MachineSchemeData.MachineData"), "SaveGenericMechanism",
            (object)schema, (object)conveyor, false);
        string mechanismId = mechanism.Id;
        Call(host.Core(Scheme + "MachineSchemeData.MachineMakerData"), "SetMachineMakerData",
            (object)collection, host.EditorVersion, false);
        string xml = Path.Combine(folder, id + ".xml");
        if (!(bool)Call(writer, "SaveToPath", (object)save.GetResultSCCollection(), xml))
            throw new InvalidDataException(BuildError);
        var doc = new XmlDocument { XmlResolver = null };
        doc.Load(xml);
        var root = doc.SelectSingleNode($"/SCCollection/SCType[@ID='{id}']") ?? throw new InvalidDataException(ReadError + "_ROOT");
        EditorBuild.VerifyXml(root, host.EditorVersion);
        if (!(bool)Call(writer, "CheckSchemeContentHash", doc))
            throw new InvalidDataException(ReadError + "_HASH");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (XmlElement file in root.SelectNodes(".//ImageFile[@DefaultValue]")!)
        {
            string relative = file.GetAttribute("DefaultValue").Replace('\\', '/');
            if (relative.Length == 0) continue;
            string name = Path.GetFileName(relative);
            if (!relative.Equals("Images/" + name, StringComparison.OrdinalIgnoreCase) ||
                !expected.TryGetValue(name, out string? digest) || !seen.Add(name) ||
                Digest(File.ReadAllBytes(Path.Combine(images, name))) != digest)
                throw new InvalidDataException(ReadError + "_FILE");
        }
        if (!seen.SetEquals(expected.Keys)) throw new InvalidDataException(ReadError + "_IMAGE_SET");

        load.Start();
        load.SetSCCollectionItems(Call(reader, "LoadSCCollectionItemsFromPath", xml, true), xml);
        object restoredNode = Child(ext, (object)load.Schema, mechanismId, "GetChildById")
            ?? throw new InvalidDataException(ReadError + "_NODE");
        dynamic task = Call(host.Core(Scheme + "MachineSchemeDataConverter"), "LoadMechanismFromXML",
            restoredNode, folder + Path.DirectorySeparatorChar, false);
        await (Task)task;
        object[] restored = ((IEnumerable)task.Result).Cast<object>().ToArray();
        if (restored.Length != 1 || restored[0].GetType() != host.Core(Model + "Mechanisms.Conveyor"))
            throw new InvalidDataException(ReadError + "_TYPE");
        dynamic readBack = Call(storage, "Read", restored[0]);
        if (!(bool)readBack.IsReadable || (string)Call(storage, "ToJson", (object)readBack.Definition) != canonical)
            throw new InvalidDataException(ReadError + "_DEFINITION");
        // The generic loader restores the parametric mechanism, but does not instantiate
        // its section nodes. Rebuild them from the recovered parameters, not the input.
        Call(host.Core(NativeNamespace + "ConveyorBuilder"), "Apply", restored[0], (object)readBack.Definition);
        var rebuilt = new List<string>();
        foreach (dynamic node in ((dynamic)restored[0]).Nodes)
            if (node.VisualModel.VisualDataStream is byte[] data) rebuilt.Add(Digest(data));
        if (!rebuilt.SequenceEqual(expected.Values))
            throw new InvalidDataException(ReadError + "_GEOMETRY");
        Console.WriteLine(JsonSerializer.Serialize(new Receipt(id, host.EditorVersion,
            job.Definition.GetProperty("sections").GetArrayLength(), [.. expected.Keys.Order(StringComparer.Ordinal)],
            Digest(File.ReadAllBytes(xml)))));
    }

    // Native validation bounds each section and roller count. Bound the total mesh allocation
    // as well, since the native node count considers a long swept mesh to be a single node.
    private static void CheckGeometryCapacity(MachineCoreHost host, IEnumerable sections)
    {
        const long maximumTriangles = 1_000_000;
        long triangles = 0;
        var path = host.Core(NativeNamespace + "ConveyorPath");
        foreach (dynamic section in sections)
        {
            double length = Call(path, "LengthOf", (object)section);
            string kind = section.Kind.ToString();
            long spans = kind is "StraightBelt" or "Roller" ? 1 :
                Math.Clamp((long)Math.Ceiling(length / 50), 16, 4096);
            long trianglesPerSweep = 8 * spans + 4;
            long legRows = Math.Max(2, (long)Math.Ceiling(length / 1000) + 1);
            triangles += 2 * trianglesPerSweep + 24 * legRows;
            triangles += kind == "Roller"
                ? 144 * Math.Max(1, (long)Math.Floor(length / (double)section.RollerPitch))
                : trianglesPerSweep + 288;
            if (triangles > maximumTriangles) throw new InvalidDataException(CapacityError);
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
