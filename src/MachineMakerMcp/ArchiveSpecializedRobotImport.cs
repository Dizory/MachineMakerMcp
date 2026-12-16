using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    private string ImportSpecializedRobot(XElement root, string type, CancellationToken token)
    {
        var ids = Objects(root);
        XElement Read(XElement? value) => Resolve(value, ids);
        XElement Member(XElement owner, string key) => Read(Child(owner, key));
        static bool Nil(XElement? element) => element == null || (bool?)element.Attribute(Instance + "nil") == true;
        var parts = Child(root, "Nodes")!.Elements().Select(Read).ToArray();
        bool pallet = type == "Palletizing";
        bool flexible = type == "Robot6AxesFlexibleHeavyDuty";
        int jointCount = pallet ? 4 : 6;
        var extras = pallet ? Child(root, "ExtraAxes")?.Elements().Select(Read).ToArray() ?? [] : [];
        if (extras.Length > 32 || parts.Length != jointCount + 3 + extras.Length || parts.Distinct().Count() != parts.Length ||
            Child(root, "m_ClonedNodes")?.HasElements == true)
            throw Error("SPECIALIZED_ROBOT_STRUCTURE");

        var keys = new Dictionary<XElement, string> { [parts[0]] = "Base" };
        for (int i = 1; i <= jointCount; i++) keys.Add(parts[i], "Joint" + i);
        var auxiliary1 = pallet ? Member(root, "HorizontalLock_J3") : parts[jointCount + 1];
        var auxiliary2 = pallet ? Member(root, "HorizontalLockYoke_J2") : parts[jointCount + 2];
        if (auxiliary1 == auxiliary2 || keys.ContainsKey(auxiliary1) || keys.ContainsKey(auxiliary2) ||
            !parts.Contains(auxiliary1) || !parts.Contains(auxiliary2)) throw Error("SPECIALIZED_ROBOT_STRUCTURE");
        keys.Add(auxiliary1, pallet ? "HorizontalLock_J3" : "Joint2_1");
        keys.Add(auxiliary2, pallet ? "HorizontalLockYoke_J2" : "Joint2_2");

        var extraNames = extras.Select((entry, index) => (Part: Member(entry, "Node"), Name: "ExtraAxis" + (index + 1))).ToArray();
        var references = new Dictionary<XElement, string>(keys) { [auxiliary1] = "Lock", [auxiliary2] = "Yoke" };
        var attachments = new Dictionary<XElement, XElement>();
        var driven = new HashSet<XElement> { auxiliary1, auxiliary2 };
        for (int i = 0; i < extras.Length; i++)
        {
            var (part, stem) = extraNames[i];
            if (!parts.Contains(part) || keys.ContainsKey(part)) throw Error("SPECIALIZED_ROBOT_EXTRAS");
            var record = extras[i];
            var parent = Member(record, "AttachedToNode");
            if (!keys.ContainsKey(parent)) throw Error("SPECIALIZED_ROBOT_EXTRAS");
            string? explicitSource = null;
            if (!Nil(Child(record, "CompensationNode")))
            {
                var source = Member(record, "CompensationNode");
                if (!references.TryGetValue(source, out explicitSource) || source == parts[0]) throw Error("SPECIALIZED_ROBOT_EXTRAS");
            }
            var ancestor = parent;
            while (attachments.TryGetValue(ancestor, out var next)) ancestor = next;
            bool compensated = explicitSource != null || ArchiveGraph.IsPalletizingMainJoint(keys[ancestor]);
            bool inverted = (bool?)Child(record, "InvertDirection") == true;
            if (inverted && !compensated) throw Error("SPECIALIZED_ROBOT_EXTRAS");
            if (compensated) driven.Add(part);
            keys.Add(part, stem + (explicitSource == null ? "" : "Comp" + explicitSource) + (inverted ? "Inverted" : ""));
            references.Add(part, "E" + (i + 1));
            attachments.Add(part, parent);
        }

        var partSet = parts.ToHashSet();
        var parents = new Dictionary<XElement, XElement>();
        var incoming = new Dictionary<XElement, XElement>();
        var frames = new Dictionary<XElement, double[]>();
        var ports = new Dictionary<XElement, XElement[]>();
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            if (Member(part, "Owner") != root || (bool?)Child(part, "Enabled") == false ||
                !string.IsNullOrWhiteSpace(Child(part, "LinkedAxisName")?.Value)) throw Error("TREE_UNSUPPORTED_NODE");
            ports.Add(part, Child(part, "ConnectionPlaces")?.Elements().Select(Read).ToArray() ?? []);
            foreach (var socket in ports[part])
            {
                var raw = Child(socket, "Connection");
                if (Nil(raw)) continue;
                var joint = Read(raw);
                if (Member(joint, "Child") != socket) continue;
                var parent = Member(Member(joint, "Parent"), "Owner");
                if (part == parts[0] || !partSet.Contains(parent) || !incoming.TryAdd(part, joint) ||
                    TypeName(joint) != "RotaryConnection") throw Error("SPECIALIZED_ROBOT_STRUCTURE");
                parents.Add(part, parent);
            }
        }
        if (parents.Count != parts.Length - 1 || attachments.Any(pair => parents[pair.Key] != pair.Value))
            throw Error("SPECIALIZED_ROBOT_STRUCTURE");
        for (int i = 1; i <= jointCount; i++)
        {
            var expected = i switch
            {
                3 when flexible => auxiliary1,
                4 when pallet => auxiliary1,
                _ => parts[i - 1]
            };
            if (parents[parts[i]] != expected) throw Error("SPECIALIZED_ROBOT_STRUCTURE");
        }
        if (parents[auxiliary1] != parts[pallet ? 3 : 2] || parents[auxiliary2] != (pallet ? parts[2] : flexible ? parts[1] : auxiliary1))
            throw Error("SPECIALIZED_ROBOT_STRUCTURE");

        var baseFrame = LocationOf(parts[0]);
        frames.Add(parts[0], ArchiveGraph.Identity());
        foreach (var part in parts.Skip(1)) Frame(part, []);
        double[] Frame(XElement part, HashSet<XElement> visiting)
        {
            if (frames.TryGetValue(part, out var frame)) return frame;
            if (!visiting.Add(part)) throw Error("TREE_PARENT_CYCLE");
            // The native robot's design chain composes node locations directly.
            frame = KinematicPoses.Multiply(Frame(parents[part], visiting), LocationOf(part));
            frames.Add(part, frame);
            return frame;
        }

        var nodes = new JsonArray();
        var sourceNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var assets = files.Where(pair => Asset(Key(pair.Key))).ToDictionary(pair => Key(pair.Key), pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var folder = StepImageDirectory.CreateKinematicDraft();
        int fileNumber = 0, connectorIndex = 0;
        try
        {
            foreach (var part in parts)
            {
                token.ThrowIfCancellationRequested();
                string id = keys[part];
                sourceNames[id] = Child(part, "Name")?.Value ?? id;
                var frame = frames[part];
                var node = new JsonObject { ["id"] = id, ["kind"] = id == "Base" ? "base" : "rotary" };
                if (id != "Base")
                {
                    var parent = parents[part];
                    node["parent"] = parent == parts[0] ? "RobotBase" : keys[parent];
                    node["origin"] = Difference(frame, frames[parent]);
                    node["direction"] = new JsonArray(frame[2], frame[6], frame[10]);
                    var link = incoming[part];
                    if (driven.Contains(part))
                    {
                        node["address"] = "Aux" + id;
                        node["unlimited"] = true;
                    }
                    else
                    {
                        var axis = Member(part, "AxisParameters");
                        node["address"] = Child(axis, "Address")?.Value;
                        node["scale"] = SignedScale(part);
                        node["channel"] = (int?)Child(axis, "Channel") ?? 1;
                        node["control"] = Child(axis, "Control")?.Value switch
                        {
                            "Continues" => "CNC", "Manual" => "Manual", "Indexed" => "Indexed", _ => throw Error("TREE_CONTROL")
                        };
                        if ((bool?)Child(link, "IsLimitsEnabled") == false) node["unlimited"] = true;
                        else { node["min"] = (double?)Child(link, "Min"); node["max"] = (double?)Child(link, "Max"); }
                        node["home"] = (double?)Child(link, "Home") ?? 0;
                        node["design"] = (double?)Child(link, "DesignTimeValue") ?? 0;
                    }
                }
                var visual = Member(part, "VisualModel");
                if (Child(visual, "FileName")?.Value is { Length: > 0 } asset)
                {
                    if (!asset.EndsWith(".osd", StringComparison.OrdinalIgnoreCase) || !assets.TryGetValue(Key(asset), out var bytes))
                        throw Error("UNRESOLVED_ASSET");
                    var rotation = frame.ToArray();
                    rotation[3] = rotation[7] = rotation[11] = 0;
                    bytes = OsdRigid.SetPose(bytes, KinematicPoses.Multiply(rotation, LocationOf(visual)), token);
                    var info = OsdExchange.Read(bytes, token, out _);
                    string filename = $"part-{++fileNumber:D4}.osd";
                    folder.Write(filename, bytes, info.sha256);
                    node["image"] = new JsonObject
                    {
                        ["path"] = Path.Combine(folder.Path, filename), ["sha256"] = info.sha256, ["allowEmptyAxis"] = info.metadataOnly
                    };
                }
                nodes.Add(node);
                if (id == "Base") nodes.Add(new JsonObject { ["id"] = "RobotBase", ["kind"] = "fixed", ["parent"] = "Base" });
                if (part == parts[jointCount])
                {
                    if (ports[part].Length < 2) throw Error("SPECIALIZED_ROBOT_FLANGE");
                    var flange = KinematicPoses.Multiply(frame, LocationOf(ports[part][1]));
                    nodes.Add(new JsonObject
                    {
                        ["id"] = "Flange", ["kind"] = "fixed", ["parent"] = id,
                        ["origin"] = Difference(flange, frame), ["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(flange))
                    });
                }
                foreach (var port in ports[part])
                {
                    var rawApp = Child(port, "ConnectorApplication");
                    if (Nil(rawApp)) continue;
                    var app = Read(rawApp);
                    if (Child(app, "Id")?.Value is not { Length: > 0 } appId || appId == "TDefaultHolderNode") continue;
                    var location = KinematicPoses.Multiply(frame, LocationOf(port));
                    bool workpiece = appId == "TWorkpieceHolderNode";
                    var connector = new JsonObject
                    {
                        ["id"] = "RobotPort" + ++connectorIndex, ["kind"] = workpiece ? "workpiece" : "tool", ["parent"] = id,
                        ["origin"] = Difference(location, frame), ["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(location)),
                        ["number"] = int.TryParse(Parameter(port, "ExternalToolNumber"), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number >= 1 ? number : connectorIndex
                    };
                    if (!workpiece)
                    {
                        if (appId is "TMillToolHolder" or "TLatheCutterHolder") connector["holderClass"] = appId;
                        else if (Child(app, "ToolTypes") is { HasElements: true } types)
                            connector["applications"] = JsonSerializer.SerializeToNode(types.Elements().Select(value => value.Value));
                        else throw Error("TREE_CONNECTOR");
                    }
                    nodes.Add(connector);
                }
            }

            double[]? heavyRatios = pallet ? null : new[] { auxiliary1, auxiliary2 }
                .Select(part => Scale(parts[flexible ? 2 : 3]) * SignedScale(part)).ToArray();
            var name = Child(root, "Caption")?.Value;
            var native = JsonSerializer.SerializeToElement(new { name = string.IsNullOrWhiteSpace(name) ? type : name, group = "Robot", nodes });
            var definition = KinematicRobotLayout.DrivenFromArchive(native, heavyRatios);
            _ = KinematicTree.ForPreview(definition);
            if (fileNumber == 0) folder.Cleanup();
            return JsonSerializer.Serialize(new
            {
                schema = "mm.mechanism-tree/1", sourceSha256 = digest, mechanismType = type, sourceNames, basePlacement = baseFrame,
                robotProfile = new { robotClass = type, brand = Child(root, "Brand")?.Value, robotType = Child(root, "RobotType")?.Value },
                draftArguments = new { definition }, projection = "nativeSpecializedMotionAndGeometry", nativeMetadataPreserved = false, editorVerified = false
            }, Json);
        }
        catch { folder.Cleanup(); throw; }

        double Scale(XElement part) => Nil(Child(part, "AxisParameters")) ? 1 : (double?)Child(Member(part, "AxisParameters"), "Scale") ?? 1;
        double SignedScale(XElement part) => Scale(part) * ((bool?)Child(incoming[part], "IsInverted") == true ? -1 : 1);
        static JsonArray Difference(double[] frame, double[] parent) => new(frame[3] - parent[3], frame[7] - parent[7], frame[11] - parent[11]);
    }
}
