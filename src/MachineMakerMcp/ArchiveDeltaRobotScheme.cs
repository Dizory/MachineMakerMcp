using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_native_delta_scheme", ReadOnly = true, Idempotent = true),
     Description("Прочитать штатные узлы, клоны и осевые параметры Delta в закреплённом по SHA-256 XML.")]
    public static async Task<string> InspectNativeDeltaScheme(string path, string sourceSha256, CancellationToken cancellationToken)
    {
        var bytes = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        return JsonSerializer.Serialize(new
        {
            sourceSha256 = Hash(bytes), contentHash = SchemeDigest.Inspect(bytes).Status,
            delta = NativeDeltaScheme.Read(LoadDraftXml(bytes))
        }, JsonSerializerOptions.Web);
    }
}

internal sealed partial class AssemblyArchive
{
    internal static async Task<(JsonElement Draft, byte[] Xml)> WriteDeltaScheme(XElement container, XElement robot,
        IReadOnlyDictionary<string, byte[]> archiveAssets, bool generateCh, CancellationToken token)
    {
        var refs = Objects(container);
        XElement Read(XElement? value) => Resolve(value, refs);
        XElement Member(XElement parent, string key) => Read(Child(parent, key));
        if (TypeName(robot) != "Delta" || !Guid.TryParse(Child(robot, "GUID")?.Value, out var guid) || guid == Guid.Empty)
            throw Error("DELTA_SCHEME_MECHANISM");
        int armCount = (int?)Child(robot, "_armsCount") ?? 0;
        double width = (double?)Child(robot, "LowerArmWidth") ?? double.NaN;
        if (armCount is < 1 or > 5 || !float.IsFinite((float)width) || width < 0) throw Error("DELTA_SCHEME_SIZE");
        var basePart = Read(Child(robot, "Nodes")?.Elements().FirstOrDefault());
        var prototype = Member(robot, "_armPrototype_UpperArm");
        var lower = Member(robot, "_armPrototype_LowerArm");
        var attach = Member(robot, "_armPrototype_AttachPoint");
        var rod1 = Member(robot, "_armPrototype_Rod1");
        var rod2 = Member(robot, "_armPrototype_Rod2");
        var traveler = Member(robot, "_traveler");
        var platform = Member(robot, "_rAxis");
        var registry = Child(robot, "m_ClonedNodes")?.Elements().ToArray() ?? [];
        var upperRegistry = registry.SingleOrDefault(record => Member(record, "Key") == prototype);
        var clones = upperRegistry == null ? [] : Child(upperRegistry, "Value")?.Elements().Select(Read).ToArray() ?? [];
        if (clones.Length != armCount - 1 || clones.Distinct().Count() != clones.Length) throw Error("DELTA_SCHEME_CLONE_COUNT");

        string id = "MM_" + guid.ToString("N");
        string name = Child(robot, "Caption")?.Value is { Length: > 0 } caption ? caption : "Delta";
        string robotType = Child(robot, "RobotType")?.Value is { Length: > 0 } nativeType ? nativeType : "Generic";
        var state = new XElement("MachineStateParameters");
        var baseNode = NativeDeltaScheme.Node("Delta_Base", "TMachineNode", name);
        var type = NativeDeltaScheme.Property("RobotType", "String", robotType);
        type.SetAttributeValue("IsMainSelectedRobot", "True");
        if (robotType == "Generic") type.SetAttributeValue("RobotTemplate", "Generic_Delta_Template");
        baseNode.Add(NativeDeltaScheme.Property("MechanismFamily", "String", "ArticulatedRobot"),
            NativeDeltaScheme.Property("MechanismType", "String", "Delta"),
            NativeDeltaScheme.Property("MechanismBrand", "String", robotType == "Generic" ? Child(robot, "Brand")?.Value ?? "Generic" : robotType),
            NativeDeltaScheme.Property("MechanismGuid", "String", guid.ToString("D")), type,
            new XElement("SCType", new XAttribute("ID", "DeltaSize"), new XAttribute("Type", "ComplexType"),
                NativeDeltaScheme.Property("ArmsCount", "Double", armCount), NativeDeltaScheme.Property("LowerArmWidth", "Double", (float)width)));
        if ((bool?)Child(robot, "IsVisible") == false)
            baseNode.Add(NativeDeltaScheme.Property("MMVisibility", "String", "False"));
        var machine = NativeDeltaScheme.Node(id, "AbstractArticulatedRobot", name);
        machine.Add(new XElement("Schema", baseNode), new XElement("GUID", new XAttribute("DefaultValue", guid.ToString("B"))),
            NativeDeltaScheme.Value("Name", name), NativeDeltaScheme.Value("Group", "Robot"), state);
        var doc = new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));
        var assets = archiveAssets.Where(pair => Asset(Key(pair.Key))).ToDictionary(pair => Key(pair.Key), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var folder = StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            await Visual(baseNode, basePart);
            NativeDeltaScheme.SetMatrix(baseNode, LocationOf(basePart));
            var upperNode = await Structure(baseNode, prototype, "UpperArm", "DeltaIsArmPrototype", true);
            var lowerNode = await Structure(upperNode, lower, "LowerArm", "DeltaIsPassiveLowerArm", true);
            await Structure(lowerNode, attach, "AttachPoint", "DeltaIsAttachPoint", false);
            await Structure(upperNode, rod1, "Rod1", "DeltaIsRod1", false);
            await Structure(upperNode, rod2, "Rod2", "DeltaIsRod2", false);
            for (int i = 0; i < clones.Length; i++)
            {
                var part = clones[i];
                var node = new XElement(upperNode);
                node.SetAttributeValue("ID", "Delta_UpperArm_" + (i + 1));
                node.SetAttributeValue("Caption", "Delta_UpperArm_" + (i + 1));
                node.SetAttributeValue("IsClonedByNode", "Delta_UpperArm");
                node.Elements("Channel").Remove();
                AddChannel(node, part);
                NativeDeltaScheme.SetMatrix(node, LocationOf(part));
                baseNode.Add(node);
                AddAxis(node, part, i + 2);
            }
            var travelerNode = await Structure(baseNode, traveler, "Traveler", "DeltaIsTraveler", false);
            var platformNode = await Structure(travelerNode, platform, "RAxis", "DeltaIsRAxis", true);
            AddAxis(upperNode, prototype, 1);
            AddAxis(platformNode, platform, armCount + 1);

            // A standalone mechanism may have an authored tool socket on the platform.
            foreach (var socket in Child(platform, "ConnectionPlaces")?.Elements().Select(Read) ?? [])
            {
                var raw = Child(socket, "ConnectorApplication");
                if (raw == null || (bool?)raw.Attribute(Instance + "nil") == true || Child(Read(raw), "Id")?.Value != "TMillToolHolder") continue;
                var holder = NativeDeltaScheme.Node("Delta_TCP", "TMillToolHolder", Child(socket, "Caption")?.Value ?? "TCP");
                holder.Add(NativeDeltaScheme.Value("ExternalToolNumber", ParameterForScheme(socket, "ExternalToolNumber") ?? "1"));
                NativeDeltaScheme.SetMatrix(holder, LocationOf(socket));
                platformNode.Add(holder);
                break;
            }

            byte[] xml = KinematicEditor.SerializeForEditor(doc);
            if (SchemeDigest.Inspect(xml).Status != "match") throw Error("DELTA_SCHEME_READBACK");
            var restored = NativeDeltaScheme.Read(OsdTools.LoadDraftXml(xml));
            if (restored.ArmCount != armCount || restored.Axes.Length != armCount + 1 || (float)restored.RodSpacingMm != (float)width)
                throw Error("DELTA_SCHEME_READBACK");
            var sha256 = Hash(xml);
            string path = Path.Combine(folder.Path, id + ".xml");
            folder.Write(id + ".xml", xml, sha256);
            var archive = await KinematicArchive.Create(folder.Path, id, sha256, written, token);
            return (JsonSerializer.SerializeToElement(new
            {
                format = "mm.kinematic-draft/1", id, name, group = "Robot", xmlType = "AbstractArticulatedRobot", xmlGroup = "Robot",
                path, sourceSha256 = sha256, folder = folder.Path, axes = restored.Axes.Length, nodes = restored.Nodes.Length,
                delta = restored, archive, editorVerified = false, camVerified = false,
                editorRoundTrip = new { scope = "nativeDeltaXml", contentHashVerified = true, restoredNodes = restored.Nodes.Length }
            }, Json), xml);
        }
        catch { images?.Cleanup(); folder.Cleanup(); throw; }

        async Task<XElement> Structure(XElement parent, XElement part, string suffix, string marker, bool rotary)
        {
            var node = NativeDeltaScheme.Node("Delta_" + suffix, "TMachineAxis", "Delta_" + suffix);
            if (rotary) node.Add(NativeDeltaScheme.Value("AxisType", "Rotary"));
            AddChannel(node, part);
            node.Add(NativeDeltaScheme.Property(marker, "Boolean", "True"));
            NativeDeltaScheme.SetMatrix(node, LocationOf(part));
            await Visual(node, part);
            parent.Add(node);
            return node;
        }

        async Task Visual(XElement node, XElement part)
        {
            var visual = Member(part, "VisualModel");
            if (Child(visual, "FileName")?.Value is not { Length: > 0 } file) return;
            if (!file.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) || !assets.TryGetValue(Key(file), out var data))
                throw Error("DELTA_SCHEME_ASSET");
            token.ThrowIfCancellationRequested();
            var summary = OsdExchange.Read(data, token, out _);
            var pose = LocationOf(visual);
            bool moved = !summary.matrixRowMajor.SequenceEqual(pose);
            if (moved) data = OsdRigid.SetPose(data, pose, token);
            images ??= folder.CreateImagesFolder();
            string stem = (string)node.Attribute("ID")!;
            string name = stem + ".osd";
            string sha = Hash(data);
            images.Write(name, data, sha);
            written.Add("Images/" + name, sha);
            var link = NativeDeltaScheme.Value("ImageFile", "Images\\" + name);
            node.Add(link);
            string? existingHull = Child(visual, "CHFileName")?.Value;
            if (!summary.metadataOnly && !moved && existingHull is { Length: > 0 } && assets.TryGetValue(Key(existingHull), out byte[]? ch))
            {
                SwissHulls.Verify(ch, SwissHulls.ValidateOsd(data, token), token, preset: null, editorRoundoff: true);
                string hash = Hash(ch);
                images.Write(stem + ".ch", ch, hash);
                written.Add("Images/" + stem + ".ch", hash);
                link.SetAttributeValue("CHFileName", "Images\\" + stem + ".ch");
            }
            else if (!summary.metadataOnly && generateCh && summary.surfaceVertices >= 3)
            {
                var hull = (await SwissHulls.Generate(images, [stem], new Dictionary<string, byte[]> { [stem] = data }, token, 2, 1)).Single();
                written.Add(hull.Model, hull.Sha256);
                link.SetAttributeValue("CHFileName", "Images\\" + stem + ".ch");
            }
        }

        void AddChannel(XElement node, XElement part)
        {
            if (ArchiveAxis(part, refs) is { } axis && (int?)Child(axis, "Channel") is > 0 and var channel)
                node.AddFirst(NativeDeltaScheme.Value("Channel", channel));
        }

        void AddAxis(XElement node, XElement part, int order)
        {
            var links = Child(part, "ConnectionPlaces")?.Elements().Select(Read) ?? [];
            var joint = links.Where(socket => Child(socket, "Connection") is { } reference && (bool?)reference.Attribute(Instance + "nil") != true)
                .Select(socket => (Socket: socket, Joint: Member(socket, "Connection")))
                .Single(pair => Member(pair.Joint, "Child") == pair.Socket).Joint;
            var axis = ArchiveAxis(part, refs) ?? throw Error("DELTA_SCHEME_AXIS");
            string param = "AxisA" + order + "Pos";
            if (TypeName(joint) != "RotaryConnection" || Child(axis, "Address")?.Value != "A" + order) throw Error("DELTA_SCHEME_AXIS");
            node.Add(NativeDeltaScheme.Value("ParameterName", param), NativeDeltaScheme.Value("Scale",
                ((double?)Child(axis, "Scale") ?? 1) * ((bool?)Child(joint, "IsInverted") == true ? -1 : 1)));
            var entry = new XElement(param);
            var limited = (bool?)Child(joint, "IsLimitsEnabled") != false;
            if (limited)
            {
                foreach (string key in new[] { "Min", "Max" })
                {
                    float bound = (float?)Child(joint, key) ?? throw Error("DELTA_SCHEME_AXIS");
                    var value = NativeDeltaScheme.Value(key, bound);
                    if (order is 4 or 6) value.SetAttributeValue("RealLimitValue", bound);
                    entry.Add(value);
                }
            }
            if ((float?)Child(joint, "DesignTimeValue") is { } design && design != 0)
                entry.Add(NativeDeltaScheme.Value("DesignTimeValue", design));
            entry.Add(NativeDeltaScheme.Value("InitialValue", (float?)Child(joint, "Home") ?? 0), NativeDeltaScheme.Value("Group", "RotaryAxis"));
            state.Add(entry);
        }

        static string? ParameterForScheme(XElement item, string key) => (Child(item, "Parameters")?.Elements() ?? [])
            .Where(entry => Child(entry, "Key")?.Value == key).Select(entry => Child(Child(entry, "Value"), "Value")?.Value).FirstOrDefault();
    }
}

internal static class NativeDeltaScheme
{
    internal sealed record Axis(string Address, string Parameter, string Node, double? Min, double? Max, double Home, double DesignTime, double Scale, int Channel);
    internal sealed record Part(string Id, string? Parent, string? CloneOf, string? ImageFile, double[] LocalMatrix);
    internal sealed record Profile(int ArmCount, double RodSpacingMm, Axis[] Axes, Part[] Nodes);

    internal static XElement Node(string id, string type, string caption) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Type", type), new XAttribute("Caption", caption));
    internal static XElement Value(string name, object value) => new(name, new XAttribute("DefaultValue", value));
    internal static XElement Property(string id, string type, object value) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Type", type), new XAttribute("DefaultValue", value));

    internal static void SetMatrix(XElement node, double[] pose)
    {
        var angles = KinematicSolveBake.Euler(pose);
        var matrix = new XElement("Matrix");
        int i = 0;
        void Add(string type, double value)
        {
            if (Math.Abs(value) > 1e-12) matrix.Add(Property("T" + ++i, type, value));
        }
        for (int index = 0; index < 3; index++) Add("TRotate" + "XYZ"[index], angles[index]);
        for (int index = 0; index < 3; index++) Add("TTranslate" + "XYZ"[index], pose[4 * index + 3]);
        node.Elements("Matrix").Remove();
        if (matrix.HasElements) node.Add(matrix);
    }

    internal static Profile Read(XDocument doc)
    {
        static McpException Error(string message) => new("DELTA_SCHEME_INVALID: " + message);
        static string Id(XElement e) => (string?)e.Attribute("ID") ?? e.Name.LocalName;
        static XElement? Entry(XElement e, string key) => e.Elements().SingleOrDefault(item => Id(item) == key);
        static string? Scalar(XElement e, string key) => (string?)Entry(e, key)?.Attribute("DefaultValue");
        static double? Number(XElement e, string key)
        {
            string? value = Scalar(e, key);
            return value == null ? null : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? number : throw Error(key);
        }
        if (doc.Root?.Name != "SCCollection" || doc.Root.Elements("SCType").Where(e => e.Element("Schema") != null).ToArray() is not [var machine])
            throw Error("collection");
        var robots = machine.Element("Schema")!.Descendants().Where(node => Scalar(node, "MechanismType") == "Delta").ToArray();
        if (robots is not [var robot]) throw Error("expected one Delta mechanism");
        var size = Entry(robot, "DeltaSize") ?? throw Error("DeltaSize");
        double? count = Number(size, "ArmsCount");
        double? width = Number(size, "LowerArmWidth");
        if (count is not (1 or 2 or 3 or 4 or 5) || width is not >= 0) throw Error("DeltaSize");
        int arms = (int)count.Value;
        var upper = Marked(robot, "DeltaIsArmPrototype", clone: false);
        var traveler = Marked(robot, "DeltaIsTraveler");
        var platform = Marked(traveler, "DeltaIsRAxis");
        ValidateArm(upper);
        var clones = robot.Elements().Where(e => (string?)e.Attribute("IsClonedByNode") == Id(upper)).ToArray();
        if (clones.Length != arms - 1) throw Error("clone count");
        foreach (var clone in clones) ValidateArm(clone);
        var state = Entry(machine, "MachineStateParameters") ?? throw Error("machine state");
        var commanding = new[] { upper }.Concat(clones).Append(platform).ToArray();
        var axes = new Axis[arms + 1];
        for (int i = 0; i < axes.Length; i++)
        {
            string address = "A" + (i + 1);
            string parameter = "Axis" + address + "Pos";
            var selected = commanding.SingleOrDefault(e => Scalar(e, "ParameterName") == parameter);
            if (selected == null || Scalar(selected, "AxisType") != "Rotary" || (selected == platform) != (i == arms))
                throw Error(parameter);
            var axis = Entry(state, parameter) ?? throw Error(parameter);
            var min = Number(axis, "Min");
            var max = Number(axis, "Max");
            double home = Number(axis, "InitialValue") ?? 0, design = Number(axis, "DesignTimeValue") ?? 0;
            double scale = Number(selected, "Scale") ?? 1, channel = Number(selected, "Channel") ?? 1;
            if (min > max || scale == 0 || !double.IsInteger(channel) || channel < 1 || channel > int.MaxValue) throw Error(parameter);
            axes[i] = new(address, parameter, Id(selected), min, max, home, design, scale, (int)channel);
        }
        var branches = robot.DescendantsAndSelf().Where(e => (string?)e.Attribute("Type") is "TMachineNode" or "TMachineAxis").ToArray();
        return new(arms, width.Value, axes, branches.Select(e => new Part(Id(e), e == robot ? null : Id(e.Parent!),
            (string?)e.Attribute("IsClonedByNode"), Scalar(e, "ImageFile"), KinematicClones.Matrix(e))).ToArray());

        static XElement Marked(XElement parent, string marker, bool clone = false) => parent.Elements().SingleOrDefault(e =>
            (clone || e.Attribute("IsClonedByNode") == null) && string.Equals(Scalar(e, marker), "True", StringComparison.OrdinalIgnoreCase))
            ?? throw Error(marker);
        static void ValidateArm(XElement arm)
        {
            // Some editor saves omit nested clone declarations; the prototype supplies them.
            if (arm.Attribute("IsClonedByNode") != null && !arm.Elements("SCType").Any(e => (string?)e.Attribute("Type") == "TMachineAxis")) return;
            var lower = Marked(arm, "DeltaIsPassiveLowerArm");
            if (Scalar(lower, "ParameterName") != null) throw Error("passive lower arm parameter");
            _ = Marked(lower, "DeltaIsAttachPoint");
            _ = Marked(arm, "DeltaIsRod1");
            _ = Marked(arm, "DeltaIsRod2");
        }
    }
}
