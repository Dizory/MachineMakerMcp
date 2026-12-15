using static MachineMakerMcp.MachineCoreHost;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace MachineMakerMcp;

// MachineCore registers global services. Run exactly one job per process.
internal static class MillingWorker
{
    private sealed record Image(string Target, byte[] Bytes, double[] Matrix, bool EmptyAxis);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Job(string Path, [property: JsonConverter(typeof(LayoutReader))] JsonElement Layout, JsonElement Poses,
        string[]? AllowEmptyAxes = null, string[]? FixedNodeIds = null,
        [property: JsonConverter(typeof(LayoutReader))] JsonElement Card = default,
        [property: JsonConverter(typeof(LayoutReader))] JsonElement ReferencePoints = default,
        [property: JsonConverter(typeof(LayoutReader))] JsonElement AssemblyPoses = default,
        [property: JsonConverter(typeof(LayoutReader))] JsonElement CollisionPairs = default);

    internal static bool IsReferenceError(string code) => code is
        "REFERENCE_FORMAT" or "REFERENCE_PAIR_REQUIRED" or "REFERENCE_CONFLICT" or "REFERENCE_READBACK_FAILED"
        or "POSE_FRAME" or "POSE_FORMAT" or "POSE_UNITS" or "POSE_MATRIX" or "POSE_SOURCE" or "POSE_DUPLICATE"
        or "POSE_INCOMPLETE" or "TEMPLATE_TREE" or "TARGET_REUSED";

    // Let the same strict layout parser as the stdio tools classify duplicate keys.
    private sealed class LayoutReader : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            JsonElement.ParseValue(ref reader);

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) =>
            value.WriteTo(writer);
    }

    internal static async Task Run()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
        };
        var job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput(), options)
            ?? throw new JsonException();
        var collisionPairs = MillingCollisionPairs.Parse(job.CollisionPairs);
        var path = job.Path;
        string json;
        MillingCard? preview;
        bool referenceRequested = job.ReferencePoints.ValueKind != JsonValueKind.Undefined ||
            job.AssemblyPoses.ValueKind != JsonValueKind.Undefined;
        try
        {
            (json, preview) = await AssemblyTools.PrepareExport(path, job.Layout, job.Poses, CancellationToken.None,
                job.AllowEmptyAxes, job.FixedNodeIds, job.Card, job.ReferencePoints, job.AssemblyPoses);
        }
        catch (ModelContextProtocol.McpException ex) when (referenceRequested && IsReferenceError(ex.Message))
        {
            throw new InvalidDataException(ex.Message, ex);
        }
        catch (ModelContextProtocol.McpException ex) when (ex.Message == "LAYOUT_FORMAT" &&
            job.Layout.ValueKind == JsonValueKind.Object &&
            job.Layout.EnumerateObject().Any(p => p.Name.Equals("manifestSha256", StringComparison.OrdinalIgnoreCase)))
        {
            // Legacy jobs without the pin retain their existing MILLING_INPUT_REJECTED mapping.
            throw new InvalidDataException("LAYOUT_FORMAT", ex);
        }
        using var checkedPlan = JsonDocument.Parse(json);
        var plan = checkedPlan.RootElement;
        if (!plan.GetProperty("inputsAccepted").GetBoolean())
            throw new InvalidDataException("MILLING_INPUT_REJECTED");
        double[]? axisY = referenceRequested ? plan.GetProperty("reference").GetProperty("axisY").Deserialize<double[]>() : null;
        if (referenceRequested && (axisY is not { Length: 3 } || !axisY.All(double.IsFinite)))
            throw new InvalidDataException("REFERENCE_FORMAT");

        var source = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var images = new Dictionary<string, Image>(StringComparer.Ordinal);
        var assignments = plan.GetProperty("assignments");
        if (assignments.GetArrayLength() > MillingImage.MaxImages)
            throw new InvalidDataException("MILLING_INPUT_REJECTED");
        long totalBytes = 0;
        foreach (var row in assignments.EnumerateArray())
        {
            string target = row.GetProperty("target").GetString()!;
            if (target is not ("Base" or "X" or "Y" or "Z")) throw new InvalidDataException();
            string key = row.TryGetProperty("fixedId", out var child) ? child.GetString() ?? target : target;
            bool empty = row.GetProperty("status").GetString() == "EMPTY_AXIS";
            if (key != target && (empty || target == "Base" || !key.StartsWith(target + "Part", StringComparison.Ordinal)
                || key.Length != 21 || !key[5..].All(char.IsAsciiHexDigitUpper)))
                throw new InvalidDataException("MILLING_INPUT_REJECTED");
            string file = AssemblyTools.LocalFile(source, row.GetProperty("model").GetString()!);
            using var stream = File.OpenRead(file);
            if (stream.Length is < 105 or > 32 * 1024 * 1024) throw new InvalidDataException();
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.GetProperty("sha256").GetString())
                throw new InvalidDataException("OSD_DIGEST_MISMATCH");
            totalBytes += MillingImage.CheckInput(bytes);
            if (totalBytes > MillingImage.MaxTotalBytes) throw new InvalidDataException("MILLING_INPUT_REJECTED");
            images.Add(key, new(target, bytes, row.GetProperty("matrixRowMajor").Deserialize<double[]>()!, empty));
        }
        var output = Directory.CreateTempSubdirectory("MM-");
        string id = "MM_" + Guid.NewGuid().ToString("N");
        try
        {
            var result = await Create(images, output.FullName, id, preview, axisY, collisionPairs);
            Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        }
        catch
        {
            // Only our own fresh directory can contain a partially written machine.
            if (output.Exists && !output.Attributes.HasFlag(FileAttributes.ReparsePoint))
                output.Delete(recursive: true);
            throw;
        }
    }

    private static async Task<object> Create(Dictionary<string, Image> images, string folder, string id, MillingCard? preview,
        double[]? axisY, MillingCollisionPairs.Pair[] collisionPairs)
    {
        string cam = CamPath();
        var resources = MillingResources.Load(MachineTools.Root);
        var host = new MachineCoreHost(cam);
        string? editorVersion = host.EditorVersion;
        var math = host.Math;
        Type Core(string name) => host.Core(name);
        dynamic New(string name) => host.New(name);
        void Register(string name) => host.Register(name);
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
        var original = Nodes((object)machine);
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, image) in images)
        {
            if (name == image.Target) continue;
            dynamic connection = Enum.Parse(Core(Model + "MachineNode+ConnectionType"), "Fixed");
            machine.AddNode(name, original[image.Target], connection);
            parents.Add(name, image.Target);
        }
        if (parents.Count != 0) original = Nodes((object)machine, parents);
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
        string bitmap = Path.Combine(folder, MillingCard.Output);
        if (preview is not null)
        {
            using var stream = new FileStream(bitmap, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(preview.Bytes);
            Call(ext, "SetValueToFoundChildType", (object)collection, "Image", MillingCard.Output);
            Call(ext, "SetValueToFoundChildType", (object)collection, "Group", "Milling");
        }
        dynamic schema = GetSchema(ext, collection);
        Call(ext, "MakeObjectByType", (object)schema, (object)collection.XMLObjectType, null, null);
        schema.Parent = collection;
        var matrixType = math.GetType("MachineCore.Mathematics.Matrix4x4D", true)!;
        void SetLocation(object location, double[] values)
        {
            object matrix = Activator.CreateInstance(matrixType)!;
            for (int i = 0; i < 16; i++)
                matrixType.GetField($"m{i / 4}{i % 4}")!.SetValue(matrix, values[i]);
            location.GetType().GetMethod("SetMatrixD")!.Invoke(location, [matrix]);
        }
        if (axisY != null) CheckFrames((object)machine, original, axisY, SetLocation);
        foreach (var (axis, image) in images)
        {
            dynamic visual = original[axis].VisualModel;
            var file = Path.Combine(imageFolder, axis + ".osd");
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                MillingImage.WriteCopy(stream, image.Bytes);
            visual.FileName = file;
            SetLocation((object)visual.Location, image.Matrix);
        }
        Call(Core(Scheme + "MachineSchemeData.MillingMachineData"), "SaveMillingMachine",
            (object)schema, (object)machine);
        if (axisY != null && axisY.Any(value => value != 0))
        {
            // The ordinary joint serializer rounds translations to two decimals.
            // Use MachineCore's string overload on this new collection before its first save.
            object y = Child(ext, (object)schema, "AxisY", "GetChildById")
                ?? throw new InvalidDataException("REFERENCE_READBACK_FAILED");
            Call(ext, "RemoveChildByType", y, "Matrix");
            static string Number(double value) => value == 0 ? "0" :
                value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            Call(Core(Scheme + "MachineSchemeData.MatrixData"), "AddMatrixToNode",
                y, Number(axisY[0]), Number(axisY[1]), Number(axisY[2]), "0", "0", "0");
        }
        if (editorVersion != null)
            Call(Core(Scheme + "MachineSchemeData.MachineMakerData"), "SetMachineMakerData",
                (object)collection, editorVersion, false);
        var writer = Core(Scheme + "MachineSchemeSerializer");
        string xml = Path.Combine(folder, id + ".xml");
        if (collisionPairs.Length != 0)
        {
            object Add(object parent, string name) => Call(ext, "AddChildObject", parent, name, "", false);
            void Endpoint(object pair, string name, string target)
            {
                var endpoint = Add(pair, name);
                Call(ext, "AddChildInnerText", Add(endpoint, "NodeID"), target);
                Call(ext, "AddChildInnerText", Add(endpoint, "WithChildren"), "False");
            }
            object simulation = Child(ext, (object)collection, "Simulation", "GetChildByType") ??
                Add((object)collection, "Simulation");
            var array = Add(Add(simulation, "CDIgnoreList"), "SCArray");
            foreach (var pair in collisionPairs)
            {
                var row = Add(array, "CollisionPair");
                Endpoint(row, "Node1", pair.Node1);
                Endpoint(row, "Node2", pair.Node2);
            }
        }
        if (!(bool)Call(writer, "SaveToPath", (object)save.GetResultSCCollection(), xml))
            throw new InvalidDataException("SAVE_FAILED");
        var files = new MillingInventory.Capture(folder, id, images.Keys, preview != null);
        var doc = new XmlDocument { XmlResolver = null };
        using (var stream = new MemoryStream(await files.Read(id + ".xml"), writable: false))
            doc.Load(stream);
        var root = doc.SelectSingleNode($"/SCCollection/SCType[@Type='AbstractMachine' and @ID='{id}']");
        if (!(bool)Call(writer, "CheckSchemeContentHash", doc) ||
            root?.SelectSingleNode("GUID/@DefaultValue")?.Value != guid ||
            root.SelectSingleNode("Name/@DefaultValue")?.Value != id ||
            doc.SelectNodes("//ImageFile")!.Count != images.Count) throw new InvalidDataException("XML_MISMATCH");
        CheckTree(root, parents);
        if (collisionPairs.Length != 0)
        {
            var modelImages = images.Where(entry => !entry.Value.EmptyAxis).Select(entry => entry.Key + ".osd");
            MillingCollisionPairs.CheckTargets(root.SelectSingleNode("Schema")!, collisionPairs, modelImages);
            MillingCollisionPairs.CheckXml(root, collisionPairs);
        }
        EditorBuild.VerifyXml(root, editorVersion);
        if (axisY != null) CheckReferenceXml(root, axisY);
        load.Start();
        load.SetSCCollectionItems(Call(reader, "LoadSCCollectionItemsFromPath", xml, true), xml);
        dynamic task = Call(Core(Scheme + "MachineSchemeDataConverter"), "LoadMechanismFromXML",
            (object)load.Schema, folder, true);
        await (Task)task;
        if (task.Result.Count != 1) throw new InvalidDataException("MACHINE_COUNT");
        object? tag = Child(ext, (object)load.MachineCollectionItem, EditorBuild.Node, "GetChildById");
        if ((tag == null) != (editorVersion == null)) throw new InvalidDataException(EditorBuild.Error);
        if (tag != null)
        {
            object flag = Enum.Parse(Core(Model + "MachineScheme.SCTypeAttribute"), EditorBuild.NightFlag);
            if (((dynamic)tag).DefaultValue != editorVersion || !(bool)Call(ext, "HasAttribute", tag, flag) ||
                (string)Call(ext, "GetAttributeValue", tag, flag) != "False")
                throw new InvalidDataException(EditorBuild.Error);
        }
        if (preview is not null)
        {
            bool Matches(string key, string expected) =>
                root.SelectNodes(key)!.Count == 1 && root.SelectSingleNode(key + "/@DefaultValue")?.Value == expected &&
                Child(ext, (object)load.MachineCollectionItem, key, "GetChildByType")?.DefaultValue == expected;
            var savedBitmap = await files.Read(MillingCard.Output);
            if (!Matches("Image", MillingCard.Output) || !Matches("Group", "Milling") ||
                !savedBitmap.AsSpan().SequenceEqual(preview.Bytes))
                throw new ModelContextProtocol.McpException("CARD_READBACK_FAILED");
        }
        var restored = Nodes((object)task.Result[0], parents);
        if (collisionPairs.Length != 0)
        {
            object simulation = Child(ext, (object)load.MachineCollectionItem, "Simulation", "GetChildByType")
                ?? throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");
            assembly.Mechanisms.Clear();
            assembly.Mechanisms.Add(task.Result[0]);
            Call(Core(Scheme + "MachineSchemeData.MachineCollectionParametersData"), "LoadIgnoreCollisions", simulation);
            dynamic list = assembly.IgnoreCollisionList;
            if (list.Count != collisionPairs.Length) throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");
            object Resolve(string target) => restored[target switch
            {
                "Schema" => "Base", "AxisX" => "X", "AxisY" => "Y", "AxisZ" => "Z", _ => target
            }];
            for (int i = 0; i < collisionPairs.Length; i++)
            {
                var pair = collisionPairs[i];
                dynamic saved = list[i];
                if (!ReferenceEquals(saved.FirstNode, Resolve(pair.Node1)) || saved.FirstNodeWithChildren ||
                    !ReferenceEquals(saved.SecondNode, Resolve(pair.Node2)) || saved.SecondNodeWithChildren)
                    throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");
            }
        }
        if (axisY != null) CheckFrames((object)task.Result[0], restored, axisY);
        foreach (var (axis, node) in restored)
        {
            if (axisY == null || axis is not ("X" or "Y" or "Z"))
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
            var bytes = await files.Read($"Images/{axis}.osd");
            MillingImage.Verify(image.Bytes, bytes, image.Matrix);
            if (image.EmptyAxis)
            {
                // A metadata-only OSD has a pose but no mesh for OSDReader.Read.
                dynamic pose = Call(Core(Model + "OSD.OSDReader"), "GetMatrixFromOSD", file);
                for (int i = 0; i < 16; i++)
                    if (!(Math.Abs((double)pose[i / 4, i % 4] - image.Matrix[i]) <= 1e-8))
                        throw new InvalidDataException("POSE_MISMATCH");
                continue;
            }
            var response = await MachineTools.ReadOsdBytes(bytes, null, CancellationToken.None);
            using var mesh = JsonDocument.Parse(response);
            var saved = mesh.RootElement.GetProperty("matrixRowMajor").Deserialize<double[]>()!;
            if (saved.Length != 16 || saved.Where((x, i) => !(Math.Abs(x - image.Matrix[i]) <= 1e-8)).Any())
                throw new InvalidDataException("POSE_MISMATCH");
        }
        return new { id, guid, xml, imageCount = images.Count, readBack = true, editorVersion, inventory = files.Finish() };
    }

    // Apply only to the new mechanism. Always verify against the plan, never against a
    // possibly normalized copy of the mechanism returned by MachineCore.
    private static void CheckFrames(dynamic machine, Dictionary<string, dynamic> nodes, double[] axisY,
        Action<object, double[]>? initialize = null)
    {
        double[] identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        double[] table = [.. identity];
        (table[3], table[7], table[11]) = (axisY[0], axisY[1], axisY[2]);
        static void Verify(dynamic matrix, double[] expected)
        {
            for (int i = 0; i < 16; i++)
                if (!(Math.Abs((double)matrix[i / 4, i % 4] - expected[i]) <= 1e-8))
                    throw new InvalidDataException("REFERENCE_READBACK_FAILED");
        }
        static dynamic Holder(System.Collections.IEnumerable places)
        {
            var items = places.Cast<object>().ToArray();
            if (items.Length != 1) throw new InvalidDataException("REFERENCE_READBACK_FAILED");
            return items[0];
        }
        dynamic tool = Holder((System.Collections.IEnumerable)machine.ToolConnectors);
        dynamic work = Holder((System.Collections.IEnumerable)machine.WorkpieceConnectors);
        foreach (var key in new[] { "X", "Y", "Z" })
        {
            var expected = key == "Y" ? table : identity;
            dynamic location = nodes[key].Location;
            initialize?.Invoke((object)location, expected);
            Verify((object)location.MatrixD, expected);
        }
        initialize?.Invoke((object)tool.Location, identity);
        initialize?.Invoke((object)work.Location, identity);
        Verify((object)tool.Location.MatrixD, identity);
        Verify((object)work.Location.MatrixD, identity);
        Verify((object)machine.GetConnectionPlaceLocationFromBaseD(tool), identity);
        Verify((object)machine.GetConnectionPlaceLocationFromBaseD(work), table);
    }

    internal static void CheckReferenceXml(XmlNode root, double[] axisY)
    {
        const string y = "Schema/SCType[@ID='AxisY']";
        const string x = y + "/SCType[@ID='AxisX']";
        const string wrapper = x + "/SCType[@ID='WorkpieceWorkpieceWrapper']";
        const string z = "Schema/SCType[@ID='AxisZ']";
        foreach (var path in new[] { "Schema", y, x, wrapper, wrapper + "/SCType[@ID='Workpiece']",
                                     z, z + "/SCType[@ID='Tool']" })
        {
            var nodes = root.SelectNodes(path)!;
            if (nodes.Count != 1 || nodes[0]!.SelectNodes("Matrix")!.Count > 1)
                throw new InvalidDataException("REFERENCE_READBACK_FAILED");
            double[] shift = new double[3];
            foreach (XmlElement op in nodes[0]!.SelectNodes("Matrix/*")!)
            {
                int index = op.GetAttribute("Type") switch
                {
                    "TTranslateX" => 0, "TTranslateY" => 1, "TTranslateZ" => 2, _ => -1
                };
                if (op.Name != "SCType" || index < 0 || !double.TryParse(op.GetAttribute("DefaultValue"),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                    throw new InvalidDataException("REFERENCE_READBACK_FAILED");
                shift[index] += value;
            }
            for (int i = 0; i < 3; i++)
                if (!(Math.Abs(shift[i] - (path == y ? axisY[i] : 0)) <= 1e-8))
                    throw new InvalidDataException("REFERENCE_READBACK_FAILED");
        }
    }

    internal static void CheckTree(XmlNode root, IReadOnlyDictionary<string, string> parents)
    {
        const string y = "Schema/SCType[@ID='AxisY']";
        const string x = y + "/SCType[@ID='AxisX']";
        const string z = "Schema/SCType[@ID='AxisZ']";
        if (root.SelectNodes("Schema//SCType[@Type='TMachineAxis']")!.Count != 4 + parents.Count ||
            root.SelectNodes("MachineStateParameters/SCType")!.Count != 3 ||
            root.SelectSingleNode(x + "/SCType[@ID='WorkpieceWorkpieceWrapper']/SCType[@ID='Workpiece' and @Type='TWorkpieceHolderNode']") == null ||
            root.SelectSingleNode(z + "/SCType[@ID='Tool' and @Type='TToolHolderNode']/SupportedToolTypes/MillTool/@DefaultValue")?.Value != "True")
            throw new InvalidDataException("XML_MISMATCH");
        foreach (var (axis, path) in new[] { ("X", x), ("Y", y), ("Z", z) })
        {
            var children = root.SelectNodes(path + "/SCType[@Type='TMachineAxis']")!.Cast<XmlElement>().ToArray();
            var expected = parents.Where(p => p.Value == axis).Select(p => p.Key);
            if (axis == "Y") expected = expected.Prepend("AxisX");
            if (!children.Select(n => n.GetAttribute("ID")).SequenceEqual(expected))
                throw new InvalidDataException("XML_MISMATCH");
            foreach (var child in children.Where(n => n.GetAttribute("ID") != "AxisX"))
            {
                var name = child.GetAttribute("ID");
                if (child.SelectSingleNode("ParameterName|AxisType|Direction|Matrix|SCType") != null ||
                    child.SelectSingleNode("ImageFile/@DefaultValue")?.Value?.Replace('\\', '/') != $"Images/{name}.osd")
                    throw new InvalidDataException("XML_MISMATCH");
            }
        }
    }

    private static Dictionary<string, dynamic> Nodes(dynamic machine, Dictionary<string, string>? parents = null)
    {
        var result = new Dictionary<string, dynamic>();
        foreach (dynamic node in machine.Nodes)
        {
            dynamic? parent = node.GetIncomingConnectionPlace(true)?.Connection?.Parent?.Owner;
            if (parents != null && node.Name is string id && parents.TryGetValue(id, out var address))
            {
                if (parent?.AxisParameters?.Address != address || !string.IsNullOrEmpty((string?)node.AxisParameters?.Address)
                    || node.GetIncomingConnectionType().ToString() != "Fixed")
                    throw new InvalidDataException("PARENT_MISMATCH");
                result.Add(id, node);
                continue;
            }
            string name = parent is null ? "Base" : node.AxisParameters?.Address ?? "Enclosure";
            if (name == "X" ? parent?.AxisParameters?.Address != "Y" :
                parent is not null && !ReferenceEquals(parent, machine.BaseNode))
                throw new InvalidDataException("PARENT_MISMATCH");
            result.Add(name, node);
        }
        var expected = new HashSet<string> { "Base", "Enclosure", "X", "Y", "Z" };
        if (parents != null) expected.UnionWith(parents.Keys);
        if (!expected.SetEquals(result.Keys))
            throw new InvalidDataException("NODE_MISMATCH");
        return result;
    }

}
