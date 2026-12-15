using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using static MachineMakerMcp.MachineCoreHost;

namespace MachineMakerMcp;

internal static class KinematicEditor
{
    internal sealed record Job(JsonElement? Definition, Guid Guid, string[] Hulls, byte[]? NormalizedTemplate = null);
    internal sealed record Result(byte[] Xml, string Version, int RestoredNodes);
    private const string Changed = "KINEMATIC_EDITOR_DATA_LOSS";
    private const string Unsupported = "KINEMATIC_EDITOR_MECHANISM_UNSUPPORTED";
    internal static string ErrorCode(string message) => message is EditorBuild.Error or Changed or Unsupported
        or KinematicTemplateEditor.Error or "CAM_PATH_REQUIRED" ? message : "KINEMATIC_EDITOR_READBACK_FAILED";

    internal static byte[] Bytes(XDocument doc)
    {
        using var buffer = new MemoryStream();
        doc.Save(buffer);
        return buffer.ToArray();
    }

    internal static Task<Result> Save(JsonElement definition, Guid guid, XDocument doc, CancellationToken token)
    {
        NormalizeEmptySubmachineRefs(doc);
        if (definition.TryGetProperty("template", out _))
        {
            KinematicTemplateEditor.Validate(doc, "MM_" + guid.ToString("N"));
            return Save(new Job(null, guid, [], Bytes(doc)), doc, token);
        }
        SetMechanismType(doc);
        var hulls = doc.Descendants("ImageFile").Where(e => e.Attribute("CHFileName") != null)
            .Select(e => (string)e.Attribute("DefaultValue")!).ToArray();
        return Save(new Job(definition, guid, hulls), doc, token);
    }

    // MachineCore writes an unassigned optional submachine reference as an empty
    // element. Keep that element and normalize just the empty attribute before
    // saving, so the subsequent full XML comparison remains strict.
    private static void NormalizeEmptySubmachineRefs(XDocument doc)
    {
        foreach (var field in doc.Descendants("SubMachinesList").Elements().Elements())
            if (field.Name.LocalName is "XAxisID" or "YAxisID" or "ZAxisID" or "ToolAxisID" or "OriginG54BaseNode" &&
                !field.HasElements && field.Attribute("DefaultValue") is { Value.Length: 0 } value)
                value.Remove();
    }

    private static Task<Result> Save(Job job, XDocument doc, CancellationToken token) =>
        DraftProcess.Run(false, job, TimeSpan.FromSeconds(60), token,
            (text, _, _) =>
            {
                var result = JsonSerializer.Deserialize<Result>(text) ?? throw new McpException(Changed);
                if (result.RestoredNodes < 1 || result.Version is not ("19.0.0.5" or "20.0.1.7"))
                    throw new McpException(Unsupported);
                Verify(doc, result.Xml);
                return Task.FromResult(result);
            }, keepWorkspace: false);

    // MachineCore 19 can merge two workpiece holders under LatheMillingMachine.
    // Keep the generic loader in that case and verify each connector on its owner.
    private static void SetMechanismType(XDocument doc)
    {
        var machine = doc.Root!.Element("SCType")!;
        if ((string?)machine.Attribute("Type") != "AbstractMachine" ||
            (string?)machine.Element("Group")?.Attribute("DefaultValue") != "LatheMilling" ||
            machine.Descendants("SCType").Count(e => (string?)e.Attribute("Type") == "TWorkpieceHolderNode") > 1) return;
        var family = machine.Element("Schema")!.Elements("SCType").Single(e => (string?)e.Attribute("ID") == "MechanismFamily");
        family.AddAfterSelf(new XElement("SCType", new XAttribute("ID", "MechanismType"),
            new XAttribute("Type", "String"), new XAttribute("DefaultValue", "LatheMillingMachine"),
            new XAttribute("Enabled", "False")));
    }

    // Only the serializer's own version and content hash may be added. Preserve order,
    // including transformation sequences, as well as all attributes and leaf text.
    internal static void Verify(XDocument expected, byte[] bytes)
    {
        var actual = OsdTools.LoadDraftXml(bytes);
        if (actual.Root?.Elements("SCType").Where(x => (string?)x.Attribute("ID") == "SchemeContentHash")
                .ToArray() is not [var hash]) throw new McpException(Changed);
        hash.Remove();
        actual.Root.Elements("SCType").Elements("SCType")
            .Where(x => (string?)x.Attribute("ID") == EditorBuild.Node).Remove();
        static XElement Normalize(XElement e) => new(e.Name, e.Attributes().OrderBy(a => a.Name.LocalName, StringComparer.Ordinal),
            e.HasElements ? e.Elements().Select(Normalize) : e.Value.Length == 0 ? null : e.Value);
        if (!XNode.DeepEquals(Normalize(expected.Root!), Normalize(actual.Root)))
            throw new McpException(Changed);
    }

    internal static async Task Run()
    {
        var job = await JsonSerializer.DeserializeAsync<Job>(Console.OpenStandardInput()) ?? throw new InvalidDataException();
        // The worker rebuilds typed definitions or accepts a checked, standalone tree.
        // The editor never receives caller paths to source XML, OSD or CH files.
        string id = "MM_" + job.Guid.ToString("N");
        KinematicTree? tree = null;
        XElement? template = null;
        XDocument doc;
        bool swiss;
        if (job.NormalizedTemplate is { } normalized)
        {
            doc = OsdTools.LoadDraftXml(normalized);
            template = KinematicTemplateEditor.Validate(doc, id);
            swiss = KinematicTemplateEditor.Type(template) == "SwissLathe2ChannelTemplate";
        }
        else
        {
            var definition = job.Definition ?? throw new InvalidDataException(Changed);
            swiss = definition.TryGetProperty("swiss", out _);
            doc = swiss ? KinematicSwiss.Build(definition, id, job.Guid, out tree).Doc :
                KinematicXml.Build(tree = KinematicTree.Parse(definition), definition, id, job.Guid);
            SetMechanismType(doc);
            NormalizeEmptySubmachineRefs(doc);
            foreach (var image in doc.Descendants("ImageFile"))
            {
                string model = (string)image.Attribute("DefaultValue")!;
                if (job.Hulls.Contains(model)) image.SetAttributeValue("CHFileName", Path.ChangeExtension(model, ".ch"));
            }
        }
        var host = new MachineCoreHost(CamPath());
        string version = host.EditorVersion ?? throw new InvalidDataException(EditorBuild.Error);
        host.Register("ILogger");
        host.Register("ICAMUtilsProvider");
        host.Register("IGuidGenerator");
        host.Register("ILocalizationProvider");
        host.Assembly = host.New("Assembly.Assembly");
        dynamic load = host.Load = host.New("Assembly.AssemblyDeserializationSession");
        host.Register("IAssemblyProvider");
        var reader = host.Core(Scheme + "MachineSchemeDeserializer");
        var writer = host.Core(Scheme + "MachineSchemeSerializer");
        var folder = Directory.CreateTempSubdirectory("Editor-").FullName;
        var input = Path.Combine(folder, "new.xml");
        string path = Path.Combine(folder, id + ".xml");
        doc.Save(input);
        object enabled = Enum.Parse(host.Core(Model + "MachineScheme.SCTypeAttribute"), "Enabled");
        object yes = Activator.CreateInstance(host.Core(Model + "Data.Structures+AttributeUniversalValue"), [true])!;
        string caption = (string)doc.Root!.Element("SCType")!.Attribute("Caption")!;
        void SaveAs(string from, string to, bool first)
        {
            dynamic items = Call(reader, "LoadSCCollectionItemsFromPath", from, false);
            dynamic machine = items[0];
            if (machine.Id != id || !first && machine.Caption != id) throw new InvalidDataException(Changed);
            machine.Caption = first ? id : caption;
            machine.SetAttributeValue((dynamic)enabled, (dynamic)yes);
            if (first) Call(host.Core(Scheme + "MachineSchemeData.MachineMakerData"), "SetMachineMakerData",
                (object)machine, version, false);
            // The input collection also contains the previous save's hash.
            // Give MachineCore only the machine so the new file has exactly one hash.
            dynamic selected = Activator.CreateInstance(items.GetType())!;
            selected.Add(machine);
            if (!(bool)Call(writer, "SaveToPath", (object)selected, to)) throw new InvalidDataException(Changed);
            var xml = new XmlDocument { XmlResolver = null };
            xml.Load(to);
            if (!(bool)Call(writer, "CheckSchemeContentHash", xml)) throw new InvalidDataException(Changed);
            EditorBuild.VerifyXml(xml.SelectSingleNode("/SCCollection/SCType[@ID='" + id + "']")!, version);
        }
        string temporary = Path.Combine(folder, "first.xml");
        SaveAs(input, temporary, true);
        SaveAs(temporary, path, false);
        byte[] bytes = File.ReadAllBytes(path);
        Verify(doc, bytes);
        load.Start();
        load.SetSCCollectionItems(Call(reader, "LoadSCCollectionItemsFromPath", path, true), path);
        dynamic task = swiss
            ? Call(host.Core(Scheme + "MachineSchemeData.SwissTypeMachineData"), "LoadSwissTypeMachineFromXML", (object)load)
            : Call(host.Core(Scheme + "MachineSchemeDataConverter"), "LoadMechanismFromXML", (object)load.Schema, folder, true);
        await (Task)task;
        bool equipment = tree != null && doc.Descendants("SCType").Any(e =>
            (string?)e.Attribute("Type") == "TMachineEquipmentBaseNode");
        if (task.Result.Count < 1 || !equipment && task.Result.Count != 1) throw new InvalidDataException(Unsupported);
        dynamic mechanism = task.Result[0];
        int restored;
        if (template != null)
            restored = KinematicTemplateEditor.CheckRestored(template, (object)mechanism, swiss);
        else
        {
            var exported = KinematicDriveExport.Expand(tree!);
            if (equipment) CheckEquipment(exported, doc, ((System.Collections.IEnumerable)task.Result).Cast<object>().ToArray());
            else CheckRestored(exported, (object)mechanism);
            restored = exported.Nodes.Length;
        }
        VerifyLatheConnectors(host, doc.Root!.Element("SCType")!, (object)mechanism);
        Console.WriteLine(JsonSerializer.Serialize(new Result(bytes, version, restored)));
    }

    private static void CheckEquipment(KinematicTree tree, XDocument doc, object[] mechanisms)
    {
        var variants = doc.Descendants("SCType").Where(e => (string?)e.Attribute("Type") == "TMachineEquipmentBaseNode").ToArray();
        if (variants.Length + 1 != mechanisms.Length) throw new InvalidDataException(Unsupported);
        var connectors = variants.Select(e => KinematicCollisions.Id(e.Parent!.Parent!)).ToHashSet(StringComparer.Ordinal);
        var owners = new Dictionary<string, object>(StringComparer.Ordinal) { ["Base"] = mechanisms[0] };
        var parts = new Dictionary<string, List<KinematicNode>>(StringComparer.Ordinal) { ["Base"] = [] };
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var portOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variant in variants)
        {
            string id = KinematicCollisions.Id(variant);
            string guid = (string)variant.Elements("SCType").Single(e => KinematicCollisions.Id(e) == "MechanismGuid")
                .Attribute("DefaultValue")!;
            if (mechanisms.Skip(1).Where(m => (string)((dynamic)m).GUID == guid).ToArray() is not [var matched])
                throw new InvalidDataException(Unsupported);
            dynamic loaded = matched;
            bool active = (string?)variant.Parent!.Element("ActiveNode")?.Attribute("DefaultValue") == id;
            if ((bool)loaded.IsVisible != active || loaded.IncomingBaseConnectionPlace?.Connection?.Parent == null)
                throw new InvalidDataException(Unsupported);
            owners.Add(id, matched);
            parts.Add(id, []);
        }
        foreach (var node in tree.Nodes)
        {
            if (connectors.Contains(node.Id))
            {
                if (node.Parent == null || !selected.TryGetValue(node.Parent, out var partition))
                    throw new InvalidDataException(Unsupported);
                portOwner.Add(node.Id, partition);
                continue;
            }
            if (owners.ContainsKey(node.Id))
            {
                if (node.Parent != null)
                {
                    if (!portOwner.TryGetValue(node.Parent, out var owner)) throw new InvalidDataException(Unsupported);
                    dynamic parent = ((dynamic)owners[node.Id]).IncomingBaseConnectionPlace.Connection.Parent;
                    var parentId = tree.Nodes.Single(n => n.Id == node.Parent).Parent!;
                    if (!ReferenceEquals(parent.Owner.Owner, owners[owner]) ||
                        (parentId == owner ? !ReferenceEquals(parent.Owner, ((dynamic)owners[owner]).BaseNode) :
                            (string)parent.Owner.Name != parentId)) throw new InvalidDataException(Unsupported);
                }
                selected.Add(node.Id, node.Id);
                parts[node.Id].Add(node with { Parent = null, Kind = "base" });
                continue;
            }
            if (node.Parent == null || !selected.TryGetValue(node.Parent, out var key))
                throw new InvalidDataException(Unsupported);
            selected.Add(node.Id, key);
            parts[key].Add(node);
        }
        foreach (var (id, nodes) in parts)
        {
            if (nodes.Count == 0 || nodes.Any(n => n.Drive != null && selected.GetValueOrDefault(n.Drive.RootId) != id))
                throw new InvalidDataException(Unsupported);
            CheckRestored(tree with { Nodes = nodes.ToArray() }, owners[id]);
        }
    }

    private static void VerifyLatheConnectors(MachineCoreHost host, XElement machine, dynamic mechanism)
    {
        var schema = machine.Element("Schema")!;
        var ports = schema.Descendants().Where(KinematicLatheConnectors.IsNativeConnector).ToArray();
        if (ports.Length == 0) return;
        var parameter = host.Core(Model + "Connectors.ConnectionPlaceParameterName");
        dynamic idKey = Enum.Parse(parameter, "ConnectorSCTypeId");
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var port in ports)
        {
            string key = (string?)port.Attribute("IsChuckConnectorNode") == "True" ? "IsChuckConnector" : "IsTurretHeadConnector";
            dynamic flag = Enum.Parse(parameter, key);
            int matches = 0;
            foreach (dynamic place in mechanism.Connectors)
            {
                if (!place.HasParameter(flag) || (string)place.GetParameterValue(idKey) != KinematicCollisions.Id(port) ||
                    place.Caption != (string?)port.Attribute("Caption")) continue;
                if (port.Parent == schema ? !ReferenceEquals(place.Owner, mechanism.BaseNode) :
                    place.Owner.Name != (string?)port.Parent!.Attribute("Caption")) continue;
                if (!seen.Add((object)place)) throw new InvalidDataException(Unsupported);
                matches++;
            }
            if (matches != 1) throw new InvalidDataException(Unsupported);
        }
    }

    private static void CheckRestored(KinematicTree tree, dynamic mechanism)
    {
        var nodes = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (dynamic node in mechanism.Nodes)
        {
            string key = ReferenceEquals(node, mechanism.BaseNode) ? tree.Nodes[0].Id :
                tree.NativeSwiss ? "Axis" + mechanism.GetNodeTypeByNode(node).ToString() : node.Name;
            if (!nodes.TryAdd(key, node)) throw new InvalidDataException(Unsupported);
        }
        var expected = tree.Nodes.ToDictionary(n => n.Id);
        foreach (var item in tree.Nodes.Where(n => n.Kind is not ("tool" or "workpiece")))
        {
            if (!nodes.TryGetValue(item.Id, out object? match)) throw new InvalidDataException(Unsupported);
            dynamic node = match;
            string? address = item.Drive == null ? item.Address : expected[item.Drive.RootId].Address;
            if (address != null && address != node.AxisParameters?.Address)
                throw new InvalidDataException(Unsupported);
            if (item.Drive != null && Math.Abs((double)node.AxisParameters.Scale) != Math.Abs(item.XmlScale))
                throw new InvalidDataException(Unsupported);
            if (item.Parent != null && !ReferenceEquals(node.GetParent(), nodes[item.Parent]))
                throw new InvalidDataException(Unsupported);
            if (tree.NativeSwiss && item.Id is "AxisX1" or "AxisY1" or "AxisX2" or "AxisY2")
            {
                dynamic joint = node.GetIncomingMovableConnection() ?? throw new InvalidDataException(Unsupported);
                dynamic direction = joint.DirectionD;
                if (direction.X != item.Direction[0] || direction.Y != item.Direction[1] || direction.Z != item.Direction[2])
                    throw new InvalidDataException(Unsupported);
            }
        }
        if (tree.NativeSwiss) return;
        // MachineCore stores the holders as connection places on their owners.
        void CheckPlaces(string kind, System.Collections.IEnumerable places)
        {
            var owners = tree.Nodes.Where(n => n.Kind == kind).Select(n => nodes[n.Parent!]).ToList();
            foreach (dynamic place in places)
            {
                int index = owners.FindIndex(x => ReferenceEquals(x, place.Owner));
                if (index < 0) throw new InvalidDataException(Unsupported);
                owners.RemoveAt(index);
            }
            if (owners.Count != 0) throw new InvalidDataException(Unsupported);
        }
        CheckPlaces("tool", mechanism.ToolConnectors);
        CheckPlaces("workpiece", mechanism.WorkpieceConnectors);
    }
}
