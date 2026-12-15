using System.Collections;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using static MachineMakerMcp.MachineCoreHost;

namespace MachineMakerMcp;

internal static class MillingGeometryWorker
{
    internal const string InputError = "MILLING_GEOMETRY_INPUT";
    internal const string BuildError = "MILLING_GEOMETRY_BUILD";
    internal const string OutputError = "MILLING_GEOMETRY_OUTPUT";
    internal const string CoreError = "MILLING_GEOMETRY_MACHINECORE";
    internal const string XmlName = "geometry.xml";
    private const string Mechanisms = Model + "Mechanisms.";

    internal sealed record Job(string Name, string Layout, JsonElement? Dimensions);
    internal sealed record PartResult(string Id, string NodeId, string ParentId, string Sha256,
        Dictionary<string, double> Dimensions);
    internal sealed record Receipt(string XmlSha256, string MachineCoreVersion, PartResult[] Parts);

    internal static string ErrorCode(string message) => message is InputError or BuildError or OutputError or CoreError
        or MillingGeometryProfile.LayoutError or MillingGeometryProfile.ResourceError or "CAM_PATH_REQUIRED"
        or MillingGeometryProfile.DimensionsError ? message :
        message.StartsWith(MillingGeometryProfile.DimensionsError + ": ", StringComparison.Ordinal) &&
            MillingGeometryProfile.IsPartId(message[(MillingGeometryProfile.DimensionsError.Length + 2)..])
            ? message : BuildError;

    internal static void CheckInput(Job job)
    {
        if (string.IsNullOrWhiteSpace(job.Name) || job.Name.Length > 120)
            throw new McpException(InputError);
        try { XmlConvert.VerifyXmlChars(job.Name); }
        catch (XmlException) { throw new McpException(InputError); }
        MillingGeometryProfile.Pins(job.Layout);
        MillingGeometryProfile.ReadDimensions(job.Dimensions);
    }

    internal static async Task Run()
    {
        var job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput())
            ?? throw new InvalidDataException(InputError);
        CheckInput(job);
        string folder = Path.GetFullPath(Path.GetTempPath());
        var receipt = Generate(job, folder);
        Console.WriteLine(JsonSerializer.Serialize(receipt, JsonSerializerOptions.Web));
    }

    private static Receipt Generate(Job job, string folder)
    {
        Dictionary<string, string> resources;
        try { resources = MillingResources.LoadPinnedTexts(MachineTools.Root, MillingGeometryProfile.Pins(job.Layout)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new InvalidDataException(MillingGeometryProfile.ResourceError); }
        var catalog = MillingGeometryProfile.ReadParts(resources[job.Layout], job.Layout);
        var overrides = MillingGeometryProfile.ReadDimensions(job.Dimensions, catalog);

        var host = new MachineCoreHost(CamPath());
        if (host.VerifiedCoreSha256 != EditorBuild.CoreEe2cac || host.EditorVersion is not { } version)
            throw new InvalidDataException(CoreError);
        var nativeTemplate = host.Core(Mechanisms + "GenericGeometryTemplate");
        var deserializer = host.Core(Scheme + "MachineSchemeDeserializer");
        Func<string, string> geometry = name => name == job.Layout || name == "Shapes" ? resources[name] :
            throw new InvalidDataException(MillingGeometryProfile.ResourceError);
        Func<string, string> extensions = name => Path.GetFileName(name) == "MillingMachineExtensions"
            ? resources["MillingMachineExtensions"] : throw new InvalidDataException(MillingGeometryProfile.ResourceError);
        nativeTemplate.GetProperty("TextLoader")!.SetValue(null, geometry);
        host.Register("ILogger");
        host.Register("ICAMUtilsProvider");
        string id = "MM_" + Guid.NewGuid().ToString("N");
        dynamic collection = Call(deserializer, "LoadInheritedFromAbstractMachine", id);
        deserializer.GetProperty("InternalResourceText")!.SetValue(null, extensions);
        host.Register("IGuidGenerator");
        host.Register("ILocalizationProvider");
        dynamic assembly = host.Assembly = host.New("Assembly.Assembly");
        host.Load = host.New("Assembly.AssemblyDeserializationSession");
        host.Register("IAssemblyProvider");
        dynamic machine = host.New("Mechanisms.MillingMachine");
        machine.EnableGeneric();
        if (!machine.ChangeKinematicsByTemplateType(job.Layout))
            throw new InvalidDataException(BuildError);

        var keys = host.Core(Mechanisms + "GenericMachineParameters");
        var argument = host.Core(Model + "Data.Structures+AttributeUniversalValue");
        foreach (var (part, dimensions) in overrides)
            foreach (var (dimension, value) in dimensions)
            {
                string nativeDimension = char.ToUpperInvariant(dimension[0]) + dimension[1..];
                string key = Call(keys, "DimensionKey", job.Layout, part, nativeDimension);
                dynamic parameter = Activator.CreateInstance(argument, value)!;
                machine.SetParameterValue(key, parameter);
            }

        object layout = Call(nativeTemplate, "LoadLayout", job.Layout);
        object shapes = Call(nativeTemplate, "LoadShapes");
        var parts = (IEnumerable)Call(host.Core(Mechanisms + "GenericGeometryBuilder"), "Build",
            (object)machine, layout, shapes);

        dynamic save = host.Save = host.New("Assembly.AssemblySerializationSession");
        assembly.Mechanisms.Add(machine);
        save.Start();
        save.SetMechanisms(assembly.Mechanisms);
        save.SetSchemeMainFolder(folder);
        save.SetMachineCollection(collection);
        collection.Caption = job.Name;
        var ext = host.Core(Model + "MachineScheme.SCTypeExtensions");
        Call(ext, "AddChildObject", (object)collection, "GUID", Guid.NewGuid().ToString("B"), false);
        Call(ext, "AddChildObject", (object)collection, "Name", job.Name, false);
        dynamic schema = GetSchema(ext, collection);
        Call(ext, "MakeObjectByType", (object)schema, (object)collection.XMLObjectType, null, null);
        schema.Parent = collection;
        Call(host.Core(Scheme + "MachineSchemeData.MillingMachineData"), "SaveMillingMachine",
            (object)schema, (object)machine);

        // The intermediate native XML supplies the actual Generic joint and holder
        // frames, including tool clearance. Keep the model paths out of MachineCore.
        string nativePath = Path.Combine(folder, "kinematics-native.xml");
        if (!(bool)Call(host.Core(Scheme + "MachineSchemeSerializer"), "SaveToPath",
            (object)save.GetResultSCCollection(), nativePath))
            throw new InvalidDataException(OutputError);
        var doc = OsdTools.LoadDraftXml(File.ReadAllBytes(nativePath));
        File.Delete(nativePath);
        var machineXml = doc.Root?.Elements("SCType").SingleOrDefault(e => (string?)e.Attribute("ID") == id);
        var schemaXml = machineXml?.Element("Schema") ?? throw new InvalidDataException(OutputError);
        if (schemaXml.Descendants("ImageFile").Any(e => !string.IsNullOrEmpty((string?)e.Attribute("DefaultValue")) ||
            e.Attribute("CHFileName") != null))
            throw new InvalidDataException(OutputError);
        doc.Root!.Elements("SCType").Where(e => (string?)e.Attribute("ID") == "SchemeContentHash").Remove();
        machineXml!.SetAttributeValue("Enabled", "True");
        if (machineXml.Element("Group") is { } group) group.SetAttributeValue("DefaultValue", "Milling");
        else machineXml.Add(new XElement("Group", new XAttribute("DefaultValue", "Milling")));

        string images = Directory.CreateDirectory(Path.Combine(folder, "Images")).FullName;
        var written = new Dictionary<string, PartResult>(StringComparer.Ordinal);
        foreach (dynamic part in parts)
        {
            string partId = part.Id;
            if (!catalog.TryGetValue(partId, out var declaration) || written.ContainsKey(partId) ||
                declaration.Cylinder != (bool)part.Cylinder)
                throw new InvalidDataException(OutputError);
            bool isBase = ReferenceEquals((object)part.Node, (object)machine.BaseNode);
            var nativeOwner = save.AddedMachineXMLNodes[part.Node];
            string owner = isBase ? "Schema" : (string)nativeOwner.Id;
            var parent = isBase ? schemaXml : schemaXml.Descendants()
                .SingleOrDefault(e => OsdTools.IsBranchElement(e) && KinematicCollisions.Id(e) == owner)
                ?? throw new InvalidDataException(OutputError);

            var dimensions = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                [declaration.Cylinder ? "diameter" : "width"] = (double)part.Width,
                ["length"] = (double)part.Length
            };
            if (!declaration.Cylinder) dimensions.Add("height", (double)part.Height);
            if (dimensions.Values.Any(value => !MillingGeometryProfile.ValidDimension(value)) ||
                overrides.TryGetValue(partId, out var requested) && requested.Any(dim => dimensions[dim.Key] != dim.Value))
                throw new InvalidDataException(OutputError);

            string nodeId = "Geometry_" + partId;
            if (schemaXml.Descendants().Any(e => KinematicCollisions.Id(e) == nodeId))
                throw new InvalidDataException(OutputError);
            string image = nodeId + ".osd";
            byte[] data = Encode(host, (object)machine, part);
            WriteNew(Path.Combine(images, image), data);
            parent.Add(new XElement("SCType", new XAttribute("ID", nodeId), new XAttribute("Type", "TMachineNode"),
                new XAttribute("Caption", (string)part.Caption),
                new XElement("ImageFile", new XAttribute("DefaultValue", @"Images\" + image))));
            written.Add(partId, new(partId, nodeId, owner, OsdTools.Hash(data), dimensions));
        }
        if (written.Count != catalog.Count)
            throw new InvalidDataException(OutputError);

        byte[] xml = KinematicEditor.Bytes(doc);
        WriteNew(Path.Combine(folder, XmlName), xml);
        return new(OsdTools.Hash(xml), version, written.Values.ToArray());
    }

    private static byte[] Encode(MachineCoreHost host, object machine, dynamic part)
    {
        var renderType = host.Core(Model + "VisualModels.RenderMeshData");
        object mesh = part.Geometry;
        object render = Call(renderType, "FromGenerated", mesh, true);
        byte[] data;
        try
        {
            data = (byte[]?)Call(host.Core(Model + "OSD.OSDWriter"), "CreateOSDBytes", render,
                (object)part.Color, null, (object)part.Geometry.SnapObjects) ?? throw new InvalidDataException(OutputError);
        }
        finally { Call(renderType, "Release", render); }

        // Builder vertices and snaps use the machine model frame. Store the
        // inverse owner transform as OSD Matrix for a fixed child of that owner.
        dynamic frame = Call(host.Core(Mechanisms + "GenericMillingGeometry"), "NodeFrameFromBase",
            machine, (object)part.Node);
        dynamic inverse = frame.Inverse();
        var matrix = new double[16];
        for (int i = 0; i < matrix.Length; i++)
            matrix[i] = inverse[i / 4, i % 4];
        return PlaceMesh(data, matrix, CancellationToken.None);
    }

    internal static byte[] PlaceMesh(byte[] data, double[] matrix, CancellationToken token)
    {
        // The native managed writer uses the bare OSD v2 title. Mark it as
        // native-generated in the standard padded header without moving records.
        if (data.AsSpan().StartsWith("OpenGL stream file (version 2.00)"u8))
            "!OpenGL stream file (version 2.00)"u8.CopyTo(data);
        return OsdRigid.SetPose(data, matrix, token);
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes);
    }
}
