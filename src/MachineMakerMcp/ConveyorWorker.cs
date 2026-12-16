using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static class ConveyorWorker
{
    internal const string InputError = "CONVEYOR_DEFINITION_INVALID";
    internal const string PayloadId = "McpConveyorDefinition";
    internal const string ScenarioId = "McpConveyorScenario";
    internal static readonly string[] MetadataOnly = ["drives", "zones", "sensors", "stations", "sources", "sinks"];

    internal sealed record Job(string Caption, JsonElement Definition,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? Scenario = null);

    internal static void Validate(Job job) => _ = ConveyorRoute.Read(job);

    internal static object Build(Job job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var route = ConveyorRoute.Read(job);
        var motion = job.Scenario.HasValue ? ConveyorMotionDraft.Read(job, route, token) : null;
        var guid = Guid.NewGuid();
        string id = "MM_" + guid.ToString("N");
        var output = StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        try
        {
            images = output.CreateImagesFolder();
            var nodes = new List<object>
            {
                new { id = "Base", kind = "base" },
                new { id = "Conveyor", kind = "fixed", parent = "Base" }
            };
            var files = new List<string>(route.Length);
            var sections = new List<object>(route.Length);
            int totalTriangles = 0;
            foreach (var section in route)
            {
                token.ThrowIfCancellationRequested();
                string nodeId = "ConveyorSection" + (files.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                string file = nodeId + ".osd";
                byte[] osd = ConveyorMesh.Build(section, ref totalTriangles, token);
                var geometry = OsdExchange.Read(osd, token, out _);
                if (geometry.surfaceVertices == 0) throw new InvalidDataException("CONVEYOR_GEOMETRY_INVALID");
                string sha256 = OsdTools.Hash(osd);
                images.Write(file, osd, sha256);
                files.Add(file);
                nodes.Add(new
                {
                    id = nodeId, kind = "fixed", parent = "Conveyor", origin = section.Position.Coordinates,
                    rotation = new[] { 0, 0, section.Yaw * (180 / Math.PI) },
                    image = new { path = Path.Combine(images.Path, file), sha256 }
                });
                var (end, endYaw) = section.Outlet;
                sections.Add(new
                {
                    section.Id, section.Name, section.Kind, section.InletId, section.OutletId,
                    pathLengthMm = section.PathLength, widthMm = section.Width, startMm = section.Position.Coordinates,
                    endMm = end.Coordinates, inletYawDeg = section.Yaw * (180 / Math.PI), outletYawDeg = endYaw * (180 / Math.PI),
                    nodeId, model = "Images/" + file, sha256
                });
            }

            motion?.WriteLoads(nodes, files, images, route, token);
            var definition = JsonSerializer.SerializeToElement(new { name = job.Caption, nodes },
                new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            var tree = KinematicTree.Parse(definition);
            var doc = KinematicXml.Build(tree, definition, id, guid);
            var schema = doc.Root!.Element("SCType")!.Element("Schema")!;
            // This is a fixed assembly. Avoid attaching a built-in milling or conveyor profile.
            schema.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "MechanismType").Remove();
            var conveyor = schema.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "Conveyor");
            conveyor.SetAttributeValue("Caption", job.Caption);
            conveyor.Add(Payload(PayloadId, job.Definition));
            if (job.Scenario is { } scenario) conveyor.Add(Payload(ScenarioId, scenario));
            int index = 0;
            foreach (var child in conveyor.Elements("SCType").Where(e => e.Element("ImageFile") != null))
                child.SetAttributeValue("Caption", route[index++].Name);

            byte[] xmlBytes = KinematicEditor.Bytes(doc);
            string xmlSha256 = OsdTools.Hash(xmlBytes);
            var restored = ConveyorTools.ReadEmbedded(OsdTools.LoadDraftXml(xmlBytes));
            if (restored.Caption != job.Caption || !JsonElement.DeepEquals(restored.Definition, job.Definition) ||
                restored.Scenario.HasValue != job.Scenario.HasValue ||
                (job.Scenario is { } expected && !JsonElement.DeepEquals(restored.Scenario!.Value, expected)))
                throw new InvalidDataException("CONVEYOR_READBACK_FAILED");
            token.ThrowIfCancellationRequested();
            string xml = id + ".xml";
            output.Write(xml, xmlBytes, xmlSha256);
            return new
            {
                directory = output.Path, xml = Path.Combine(output.Path, xml), id, editorVersion = (string?)null,
                sectionCount = route.Length, images = files, xmlSha256, readBack = true,
                readBackScope = motion == null ? "definitionOnly" : "definitionAndScenario",
                geometryRebuilt = false, editorVerified = false, motionChecked = false, intersectionsChecked = false,
                nativeProfile = false, scope = motion == null ? "staticAssembly" : "dynamicAssembly", creationArguments = job, sections,
                preservedWithoutSimulation = motion == null ? MetadataOnly : new[] { "sources", "sinks" },
                motion = motion?.Describe(token)
            };
        }
        catch
        {
            images?.Cleanup();
            output.Cleanup();
            throw;
        }
    }

    private static XElement Payload(string id, JsonElement value) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Type", "String"), new XAttribute("Enabled", "False"),
            new XAttribute("DefaultValue", Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value))));
}
