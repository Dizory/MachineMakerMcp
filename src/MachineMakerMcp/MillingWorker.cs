using System.Xml.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace MachineMakerMcp;

// Keep a single assembly job in its own temporary directory.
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
            if (stream.Length is < 105 or > StepWorker.ImageLimit) throw new InvalidDataException();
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
        var guid = Guid.NewGuid();
        var nodes = new List<object>
        {
            new { id = "Base", kind = "base" },
            new { id = "Enclosure", parent = "Base", kind = "fixed" },
            new { id = "AxisZ", parent = "Base", kind = "linear", address = "Z", min = -500, max = 500,
                direction = new[] { 0,0,1 }, origin = new[] { 0,0,axisY == null ? MillingResources.AxisZOffsetMm : 0 } },
            new { id = "Tool", parent = "AxisZ", kind = "tool", number = 1 },
            new { id = "AxisY", parent = "Base", kind = "linear", address = "Y", min = -500, max = 500,
                direction = new[] { 0,-1,0 }, origin = axisY ?? [0,0,0] },
            new { id = "AxisX", parent = "AxisY", kind = "linear", address = "X", min = -500, max = 500,
                direction = new[] { -1,0,0 } },
            new { id = "Workpiece", parent = "AxisX", kind = "workpiece", number = 1 }
        };
        var parents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, image) in images)
            if (key != image.Target)
            {
                parents.Add(key, image.Target);
                nodes.Add(new { id = key, kind = "fixed", parent = "Axis" + image.Target });
            }
        var definition = JsonSerializer.SerializeToElement(new { name = id, nodes });
        var tree = KinematicTree.Parse(definition);
        var doc = KinematicXml.Build(tree, definition, id, guid);
        var machine = doc.Root!.Element("SCType")!;
        var schema = machine.Element("Schema")!;
        var owners = schema.Descendants().Where(OsdTools.IsBranchElement)
            .ToDictionary(KinematicCollisions.Id, StringComparer.Ordinal);
        var directory = Directory.CreateDirectory(Path.Combine(folder, "Images"));
        foreach (var (name, image) in images)
        {
            var owner = name == "Base" ? schema : owners[parents.ContainsKey(name) ? name : "Axis" + name];
            owner.Add(new XElement("ImageFile", new XAttribute("DefaultValue", $@"Images\{name}.osd")),
                new XElement("VisualProperties", new XAttribute("Use3DModelColors", "True"),
                    new XElement("Visible", new XAttribute("DefaultValue", "True"))));
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, name + ".osd"),
                MillingImage.WithPlacement(image.Bytes, image.Matrix));
        }
        if (preview != null)
        {
            machine.Add(new XElement("Image", new XAttribute("DefaultValue", MillingCard.Output)));
            await File.WriteAllBytesAsync(Path.Combine(folder, MillingCard.Output), preview.Bytes);
        }
        if (collisionPairs.Length != 0)
        {
            static XElement End(string tag, string node) =>
                new(tag, new XElement("NodeID", node), new XElement("WithChildren", "False"));
            machine.Add(new XElement("Simulation", new XElement("CDIgnoreList", new XElement("SCArray",
                collisionPairs.Select(p => new XElement("CollisionPair", End("Node1",p.Node1), End("Node2",p.Node2)))))));
        }
        string xml = Path.Combine(folder, id + ".xml");
        doc.Save(xml);
        var files = new MillingInventory.Capture(folder, id, images.Keys, preview != null);
        var restored = new XmlDocument { XmlResolver = null };
        using (var stream = new MemoryStream(await files.Read(id + ".xml"))) restored.Load(stream);
        var root = restored.SelectSingleNode($"/SCCollection/SCType[@Type='AbstractMachine' and @ID='{id}']");
        if (root?.SelectSingleNode("GUID/@DefaultValue")?.Value != guid.ToString("B") ||
            root.SelectSingleNode("Name/@DefaultValue")?.Value != id ||
            restored.SelectNodes("//ImageFile")!.Count != images.Count) throw new InvalidDataException("XML_MISMATCH");
        CheckTree(root, parents);
        if (axisY != null) CheckReferenceXml(root, axisY);
        if (collisionPairs.Length != 0)
        {
            MillingCollisionPairs.CheckTargets(root.SelectSingleNode("Schema")!, collisionPairs,
                images.Where(e => !e.Value.EmptyAxis).Select(e => e.Key + ".osd"));
            MillingCollisionPairs.CheckXml(root, collisionPairs);
        }
        if (preview != null && !(await files.Read(MillingCard.Output)).AsSpan().SequenceEqual(preview.Bytes))
            throw new InvalidDataException("CARD_READBACK_FAILED");
        foreach (var (name, image) in images)
        {
            var bytes = await files.Read($"Images/{name}.osd");
            MillingImage.Verify(image.Bytes, bytes, image.Matrix);
        }
        return new { id, guid = guid.ToString("B"), xml, imageCount = images.Count,
            readBack = true, editorVersion = (string?)null, inventory = files.Finish() };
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

}
