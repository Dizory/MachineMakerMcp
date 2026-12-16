using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private static McpException RoundtripError(string detail) => new("MMA_EDITOR_ROUNDTRIP_" + detail);

    internal static XElement EditorRoundtripMachine(byte[] bytes)
    {
        if (SchemeDigest.Inspect(bytes).Status is "invalid" or "mismatch") throw RoundtripError("CONTENT_HASH");
        return EditorTransferMachine(LoadDraftXml(bytes));
    }

    internal static void CheckRoundtripIdentity(XElement before, XElement after, Guid assembly)
    {
        static Guid GuidOf(XElement node, string key) =>
            Guid.TryParse(EditorTransferValue(node, key), out var id) ? id : Guid.Empty;

        Guid oldMachine = GuidOf(before, "GUID"), newMachine = GuidOf(after, "GUID");
        Guid oldMechanism = GuidOf(EditorTransferChild(before, "Schema", true)!, "MechanismGuid");
        Guid newMechanism = GuidOf(EditorTransferChild(after, "Schema", true)!, "MechanismGuid");
        // XML import can create a new mechanism GUID, while assembly export can use the assembly GUID.
        // Node and state IDs are checked independently below in all cases.
        if (oldMachine == Guid.Empty || oldMechanism == Guid.Empty ||
            !(newMachine == oldMachine || newMachine == assembly || newMechanism == oldMechanism))
            throw RoundtripError("IDENTITY");
    }

    private sealed record EditorBranch(XElement Node, XElement[] Wrappers, string? Parent);

    private static Dictionary<string, JsonObject> AuthoredEditorNodes(JsonObject input) =>
        input["nodes"]!.AsArray().Select(n => n!.AsObject()).ToDictionary(n => n["id"]!.GetValue<string>(), StringComparer.Ordinal);

    internal static void ValidateEditorRoundtripNodes(XElement before, JsonObject input)
    {
        _ = EditorRoundtripBranches(before, AuthoredEditorNodes(input));
    }

    private static bool RoundtripFloor(XElement node, XElement schema) => node.Parent == schema &&
        KinematicCollisions.Id(node) == "FloorNode" && TemplateXmlType(node) == "TMachineNode" &&
        string.Equals((string?)node.Attribute("IsFloor"), "True", StringComparison.OrdinalIgnoreCase) &&
        !node.Descendants().Any(IsBranchElement);

    private static Dictionary<string, EditorBranch> EditorRoundtripBranches(XElement machine,
        Dictionary<string, JsonObject> authored, Dictionary<string, string>? aliases = null)
    {
        var schema = EditorTransferChild(machine, "Schema", true)!;
        var root = authored.Single(n => (string?)n.Value["kind"] == "base").Key;
        if (aliases != null && (aliases.Count > authored.Count - 1 || aliases.Any(p =>
            !authored.ContainsKey(p.Key) || p.Key == root || string.IsNullOrWhiteSpace(p.Value) || p.Value.Length > 256)))
            throw RoundtripError("ALIASES");
        var supportedIds = authored.Keys.Concat(aliases?.Values.AsEnumerable() ?? []).ToHashSet(StringComparer.Ordinal);
        var all = schema.Descendants().Where(n => IsBranchElement(n) ||
            n.Name == "SCType" && supportedIds.Contains(KinematicCollisions.Id(n))).ToArray();
        var groups = all.ToLookup(KinematicCollisions.Id, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, EditorBranch>(StringComparer.Ordinal) { [root] = new(schema, [], null) };
        var states = EditorTransferChild(machine, "MachineStateParameters", true)!;
        var nodes = new Dictionary<string, XElement>(StringComparer.Ordinal) { [root] = schema };
        var mapped = new Dictionary<XElement, string> { [schema] = root };
        foreach (var (id, item) in authored.Where(p => p.Key != root))
        {
            string requested = aliases?.GetValueOrDefault(id) ?? id;
            var exact = groups[requested].Take(2).ToArray();
            if (exact is [] && aliases != null && requested == id && (string?)item["address"] is { } address)
            {
                // A native serializer can rename a joint and regenerate its state ID. The
                // address remains unique and is read through the actual ParameterName link.
                string kind = (string?)item["kind"] == "rotary" ? "Rotary" : "Linear";
                exact = all.Where(n => RoundtripMotionKind(n) == kind &&
                    RoundtripParameterId(n) is { } parameter &&
                    EditorTransferChild(states, parameter) is { } state &&
                    IsTemplateAxis(state) && EditorTransferValue(state, "Address") == address).Take(2).ToArray();
            }
            else if (exact is [var caseMatch] && KinematicCollisions.Id(caseMatch) != requested)
                throw RoundtripError("NODE_ID: " + id);
            if (exact is not [var node] || !mapped.TryAdd(node, id)) throw RoundtripError("NODE_ID: " + id);
            nodes.Add(id, node);
        }
        var consumed = new HashSet<XElement>();
        foreach (var (id, item) in authored.Where(p => p.Key != root))
        {
            var node = nodes[id];
            var parent = node.Parent;
            var wrappers = new List<XElement>(2);
            var kind = (string?)item["kind"];
            if (parent != null && IsWrapper(parent, node) && (kind == "workpiece" ||
                kind == "tool" && KinematicCollisions.Id(parent) == KinematicCollisions.Id(node) + "ToolWrapper"))
            {
                wrappers.Add(parent);
                consumed.Add(parent);
                parent = parent.Parent;
            }
            if (parent != null && item["origin"] is JsonArray origin && origin.Any(HasExpression) &&
                IsWrapper(parent, wrappers.Count == 0 ? node : wrappers[0]) &&
                (KinematicCollisions.Id(parent) == id + "OriginFrame" ||
                 KinematicCollisions.Id(parent) == KinematicCollisions.Id(node) + "OriginFrame"))
            {
                wrappers.Add(parent);
                consumed.Add(parent);
                parent = parent.Parent;
            }
            if (parent == null || !mapped.TryGetValue(parent, out var parentId)) throw RoundtripError("NODE_PARENT: " + id);
            result.Add(id, new(node, wrappers.ToArray(), parentId));
            consumed.Add(node);
        }
        if (all.Except(consumed).FirstOrDefault(node => !RoundtripFloor(node, schema)) is { } extra)
            throw RoundtripError("EXTRA_BRANCH: " + KinematicCollisions.Id(extra));
        return result;

        bool IsWrapper(XElement item, XElement child) => !mapped.ContainsKey(item) &&
            TemplateXmlType(item) is "TMachineNode" or "TMachineAxis" &&
            item.Elements().Where(IsBranchElement).ToArray() is [var member] && member == child &&
            EditorTransferChild(item, "ImageFile") == null && EditorTransferChild(item, "ParameterName") == null &&
            EditorTransferValue(item, "AxisType") is null or "Fixed";

        static bool HasExpression(JsonNode? component) => component is JsonValue value && value.TryGetValue<string>(out _);
    }

    private static readonly (string Key, string Xml, string Kind, string? Default)[] RoundtripAxisFields =
    [
        ("min", "Min", "number", null), ("max", "Max", "number", null),
        ("home", "InitialValue", "number", "0"), ("design", "DesignTimeValue", "number", "0"),
        ("control", "AxisControl", "control", "Continues"), ("increment", "Incr", "positive", "0.001"),
        ("hasBrake", "HasBrake", "boolean", "False"), ("priority", "Priority", "integer", "0"),
        ("order", "Order", "integer", null), ("supportShortestPathRotation", "SupportShortestPathRotation", "boolean", "False")
    ];

    internal static JsonObject ApplyEditorRoundtrip(XElement before, XElement after, JsonObject input,
        Dictionary<string, string> aliases, bool transferRotaryRoll, HashSet<string> markerNodes,
        bool transferAxisScheduling, CancellationToken token, out JsonArray diagnostics, out Dictionary<string,double[]> imageDeltas)
    {
        var authored = AuthoredEditorNodes(input);
        var oldNodes = EditorRoundtripBranches(before, authored);
        var newNodes = EditorRoundtripBranches(after, authored, aliases);
        var oldFrames = new TemplateFrames(before, token);
        var newFrames = new TemplateFrames(after, token);
        var oldState = EditorTransferChild(before, "MachineStateParameters", true)!;
        var newState = EditorTransferChild(after, "MachineStateParameters", true)!;
        var source = KinematicTree.ForPreview(JsonSerializer.SerializeToElement(input));
        oldFrames.SetRoundtripDimensions(source.Dimensions);
        newFrames.SetRoundtripDimensions(source.Dimensions);
        var kinematics = source.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        if (markerNodes.Any(id => !kinematics.TryGetValue(id, out var node) || node.Kind != "rotary"))
            throw RoundtripError("MARKER_NODES");
        var results = new JsonObject();
        var messages = new JsonArray();
        var images = new Dictionary<string,double[]>(StringComparer.Ordinal);
        diagnostics = messages;
        imageDeltas = images;
        var afterSchema = EditorTransferChild(after, "Schema", true)!;
        if (afterSchema.Elements().Any(n => RoundtripFloor(n, afterSchema))) messages.Add("EDITOR_FLOOR_FROM_ORIGINAL");
        foreach (var (id, branch) in newNodes.Where(p => p.Value.Parent != null && p.Key != KinematicCollisions.Id(p.Value.Node)))
            messages.Add(new JsonObject { ["code"] = "EDITOR_NODE_ID_MAPPED", ["node"] = id, ["editorId"] = KinematicCollisions.Id(branch.Node) });
        if (EditorTransferValue(before, "Group") != EditorTransferValue(after, "Group"))
            messages.Add("EDITOR_GROUP_FROM_ORIGINAL");
        if (!SameEditorTree(EditorTransferChild(before, "SubMachinesList"), EditorTransferChild(after, "SubMachinesList")))
            messages.Add("EDITOR_CHANNELS_FROM_ORIGINAL");
        if (!SameEditorTree(EditorTransferChild(before, "MachineDimensions"), EditorTransferChild(after, "MachineDimensions")))
            messages.Add("EDITOR_DIMENSIONS_FROM_ORIGINAL");
        if (oldNodes.Keys.Any(id => !SameEditorTree(EditorTransferChild(oldNodes[id].Node,"ImageFile"),
                                                   EditorTransferChild(newNodes[id].Node,"ImageFile"))))
            messages.Add("EDITOR_GEOMETRY_FROM_ORIGINAL");

        var completed = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (string id in authored.Keys) Visit(id);
        return results;

        double[] Visit(string id)
        {
            token.ThrowIfCancellationRequested();
            if (completed.TryGetValue(id, out var found)) return found;
            if (!kinematics.TryGetValue(id, out var expected)) throw RoundtripError("SOURCE_NODE: " + id);
            var previous = oldNodes[id];
            var current = newNodes[id];
            var patch = new JsonObject();
            if (previous.Parent != expected.Parent) throw RoundtripError("BASELINE_PARENT: " + id);
            if (expected.Kind == "base")
            {
                if (!Near(oldFrames.RoundtripFrame(previous, id), newFrames.RoundtripFrame(current, id)))
                    throw RoundtripError("BASE_FRAME");
                completed.Add(id, Identity);
                return Identity;
            }

            string parent = current.Parent!;
            var newParentBasis = Visit(parent);
            var oldParent = kinematics[expected.Parent!];
            if (parent != expected.Parent) patch["parent"] = parent;
            var oldLocal = oldFrames.RoundtripFrame(previous, id);
            var newLocal = newFrames.RoundtripFrame(current, id);
            if (markerNodes.Contains(id)) newLocal = RotaryMarkerLocal(id, oldLocal, newLocal);
            var oldFrame = KinematicPoses.Multiply(KinematicXml.Basis(oldParent), oldLocal);
            var newFrame = KinematicPoses.Multiply(newParentBasis, newLocal);
            var oldPosition = new[] { oldFrame[3], oldFrame[7], oldFrame[11] };
            var newPosition = new[] { newFrame[3], newFrame[7], newFrame[11] };
            if (!Near(oldPosition, newPosition))
            {
                for (int i = 0; i < 3; i++)
                    if (RoundtripNumberEquals(oldPosition[i], newPosition[i])) newPosition[i] = expected.Origin[i];
                SetEditorOrigin(expected, authored[id], patch, newPosition);
            }

            double[] childBasis = Identity;
            if (expected.IsMotion)
            {
                ReadRoundtripAxis(previous.Node, current.Node, oldState, newState, expected, patch, messages, transferAxisScheduling);
                if (expected.Kind == "rotary")
                {
                    double[] direction = [newFrame[2], newFrame[6], newFrame[10]];
                    var rotated = expected with { Direction = direction };
                    if (!Near(expected.Direction, direction))
                        patch["direction"] = JsonSerializer.SerializeToNode(direction);
                    childBasis = KinematicXml.Basis(rotated);
                    if (!SameOrientation(newFrame, childBasis))
                    {
                        var residual = KinematicPoses.Multiply(KinematicXml.InverseBasis(rotated), newFrame);
                        messages.Add(new JsonObject { ["code"] = transferRotaryRoll ? "EDITOR_ROTARY_ROLL_IN_CHILD_FRAMES" : "EDITOR_ROTARY_ROLL_IGNORED",
                            ["node"] = id, ["degrees"] = Math.Atan2(residual[4], residual[0]) * (180 / Math.PI) });
                        // Rz(q) commutes with the residual rotation around local Z. Carry the
                        // residual into the children to preserve their poses for every command.
                        if (transferRotaryRoll)
                        {
                            childBasis = (double[])newFrame.Clone();
                            childBasis[3] = childBasis[7] = childBasis[11] = 0;
                            if (expected.Image is { } image)
                            {
                                if (image.Frame != "local") throw RoundtripError("ROTARY_IMAGE_ROLL_FRAME: " + id + " " + image.Frame);
                                // Keep the original joint-local OSD matrix. Compiling the
                                // new authored matrix will apply the new inverse basis once.
                                images.Add(id, KinematicPoses.Multiply(childBasis, KinematicXml.InverseBasis(expected)));
                                messages.Add(new JsonObject { ["code"] = "EDITOR_ROTARY_ROLL_IN_LOCAL_OSD", ["node"] = id });
                            }
                        }
                    }
                }
                else if (!SameOrientation(oldFrame, newFrame)) throw RoundtripError("LINEAR_FRAME: " + id);
            }
            else
            {
                CheckRoundtripKind(previous.Node, current.Node, expected);
                if (!SameOrientation(oldFrame, newFrame))
                    patch["rotation"] = JsonSerializer.SerializeToNode(KinematicSolveBake.Euler(newFrame));
                if (expected.Kind == "tool")
                {
                    var number = EditorTransferValue(current.Node, "ToolNumber");
                    var external = EditorTransferValue(current.Node, "ExtToolNumber");
                    if (number != null && external != null && number != external) throw RoundtripError("TOOL_NUMBER: " + id);
                    if ((number ?? external) is { } text)
                    {
                        int next = (int)EditorTransferScalar(text, "integer", "ToolNumber");
                        if (next != expected.Number) patch["number"] = next;
                    }
                    else if (expected.Number > 0)
                        messages.Add(new JsonObject { ["code"] = "EDITOR_FIELD_OMITTED", ["node"] = id, ["field"] = "ToolNumber" });
                }
            }

            if (patch.Count != 0)
            {
                foreach (var (name, value) in patch) authored[id][name] = value?.DeepClone();
                results.Add(id, patch);
            }
            completed.Add(id, childBasis);
            return childBasis;
        }

        // The MM19 kinematics panel keeps fixed and linear joint markers in the
        // preceding rotary marker's frame. When writing a new center it records
        // the marker-relative pose, which the XML exporter then writes verbatim.
        double[] RotaryMarkerLocal(string id, double[] oldLocal, double[] fromMarker)
        {
            string? parent = oldNodes[id].Parent;
            if (parent != newNodes[id].Parent) throw RoundtripError("MARKER_PARENT: " + id);
            var markerToParent = Identity;
            while (parent != null && kinematics[parent].Kind is "fixed" or "linear")
            {
                var previous = oldNodes[parent];
                var current = newNodes[parent];
                var oldFrame = oldFrames.RoundtripFrame(previous, parent);
                var newFrame = newFrames.RoundtripFrame(current, parent);
                if (previous.Parent != current.Parent || !Near(oldFrame, newFrame))
                    throw RoundtripError("MARKER_PARENT: " + parent);
                markerToParent = KinematicPoses.Multiply(newFrame, markerToParent);
                parent = previous.Parent;
            }
            var inParent = KinematicPoses.Multiply(MillingGeometryKinematics.Inverse(markerToParent), fromMarker);
            if (!SameOrientation(oldLocal, inParent)) throw RoundtripError("MARKER_ORIENTATION: " + id);
            messages.Add(new JsonObject { ["code"] = "EDITOR_ROTARY_CENTER_FROM_MARKER", ["node"] = id, ["marker"] = parent,
                ["fromMarkerMm"] = new JsonArray(fromMarker[3],fromMarker[7],fromMarker[11]),
                ["parentLocalMm"] = new JsonArray(inParent[3],inParent[7],inParent[11]) });
            return inParent;
        }
    }

    private static void SetEditorOrigin(KinematicNode node, JsonObject authored, JsonObject patch, double[] position)
    {
        if (node.OriginExpressions == null)
        {
            patch["origin"] = JsonSerializer.SerializeToNode(position);
            return;
        }

        var origin = authored["origin"]!.DeepClone().AsArray();
        var previousOffset = node.OriginOffset ?? new double[3];
        var offset = (double[])previousOffset.Clone();
        for (int i = 0; i < 3; i++)
        {
            if (RoundtripNumberEquals(node.Origin[i], position[i])) continue;
            if (node.OriginExpressions[i] != null) offset[i] += position[i] - node.Origin[i];
            else origin[i] = position[i] - offset[i];
        }
        if (!JsonNode.DeepEquals(origin, authored["origin"])) patch["origin"] = origin;
        if (!offset.AsSpan().SequenceEqual(previousOffset)) patch["originOffset"] = JsonSerializer.SerializeToNode(offset);
    }

    internal static async Task ApplyEditorRoundtripImages(JsonObject input, JsonObject patches, Dictionary<string,double[]> deltas,
        StepImageDirectory folder, CancellationToken token)
    {
        if (deltas.Count == 0) return;
        var authored = AuthoredEditorNodes(input);
        int serial = 0;
        foreach (var (id, delta) in deltas)
        {
            var image = authored[id]["image"]!.AsObject();
            var bytes = await Snapshot(image["path"]!.GetValue<string>(), image["sha256"]!.GetValue<string>(), token);
            var revised = OsdRigid.Apply(bytes, delta, token);
            string sha = Hash(revised);
            string name = $"editor-roll-{++serial:D4}.osd";
            folder.Write(name, revised, sha);
            image["path"] = Path.Combine(folder.Path, name);
            image["sha256"] = sha;
            patches[id] ??= new JsonObject();
            patches[id]!["image"] = new JsonObject { ["frame"] = "local", ["sha256"] = sha };
        }
    }

    private static bool RoundtripNumberEquals(double a, double b) => Math.Abs(a - b) <= 1e-7 + 2e-7 * Math.Max(Math.Abs(a), Math.Abs(b));
    private static bool Near(double[] a, double[] b) => a.Zip(b).All(p => RoundtripNumberEquals(p.First, p.Second));
    private static bool SameOrientation(double[] a, double[] b) =>
        RoundtripRotationIndices.All(i => RoundtripNumberEquals(a[i], b[i]));
    private static readonly int[] RoundtripRotationIndices = [0,1,2,4,5,6,8,9,10];

    private static void CheckRoundtripKind(XElement before, XElement after, KinematicNode expected)
    {
        bool Valid(XElement node) => expected.Kind switch
        {
            "workpiece" => TemplateXmlType(node) == "TWorkpieceHolderNode",
            "tool" => TemplateXmlType(node) == expected.HolderClass || TemplateXmlType(node) is
                "TToolHolderNode" or "TCustomHolderNode" or "TMillToolHolder" or "TLatheCutterHolder" or "TCutter6DToolHolder",
            _ => TemplateXmlType(node) is "TMachineNode" or "TMachineAxis" &&
                EditorTransferValue(node, "ParameterName") == null && EditorTransferValue(node, "AxisType") is null or "Fixed"
        };
        if (!Valid(before) || !Valid(after)) throw RoundtripError("NODE_TYPE: " + expected.Id);
    }

    private static void ReadRoundtripAxis(XElement before, XElement after, XElement oldState, XElement newState,
        KinematicNode expected, JsonObject patch, JsonArray messages, bool transferScheduling)
    {
        string id = expected.ParameterId ?? expected.Id + "Pos";
        string expectedType = expected.Kind == "rotary" ? "Rotary" : "Linear";
        var oldAxis = EditorTransferChild(oldState, id, true)!;
        var newId = RoundtripParameterId(after) ?? throw RoundtripError("AXIS_IDENTITY: " + expected.Id);
        var newAxis = EditorTransferChild(newState, newId, true)!;
        bool Match(XElement node, XElement axis) => RoundtripMotionKind(node) == expectedType &&
            IsTemplateAxis(axis) && EditorTransferValue(axis, "Address") == expected.Address;
        if (EditorTransferValue(before, "ParameterName") != id || !Match(before, oldAxis) || !Match(after, newAxis) ||
            newState.Elements().Where(IsTemplateAxis).Count(e => EditorTransferValue(e,"Address") == expected.Address) != 1)
            throw RoundtripError("AXIS_IDENTITY: " + expected.Id);
        if (newId != id)
            messages.Add(new JsonObject { ["code"] = "EDITOR_PARAMETER_ID_MAPPED", ["node"] = expected.Id, ["editorId"] = newId });

        double Scalar(XElement node, string field, double fallback) => EditorTransferValue(node, field) is { } text
            ? (double)EditorTransferScalar(text, "number", field) : fallback;
        if (EditorTransferValue(after, "Channel") != null &&
            Scalar(before, "Channel", expected.Channel) != Scalar(after, "Channel", expected.Channel))
            throw RoundtripError("AXIS_CHANNEL: " + id);
        if (EditorTransferValue(after, "Scale") != null &&
            (float)Scalar(before, "Scale", expected.XmlScale) != (float)Scalar(after, "Scale", expected.XmlScale))
            patch["scale"] = Scalar(after, "Scale", expected.XmlScale);

        if (expected.Kind == "linear")
        {
            double[] Direction(XElement node)
            {
                if (EditorTransferChild(node, "Direction") is { } d) return [Scalar(d, "X", 0), Scalar(d, "Y", 0), Scalar(d, "Z", 0)];
                var type = TemplateXmlType(node);
                if (type is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ")
                {
                    double[] vector = [0,0,0];
                    vector[type[^1] - 'X'] = 1;
                    return vector;
                }
                throw RoundtripError("AXIS_DIRECTION: " + id);
            }
            var direction = Direction(after);
            if (!Near(Direction(before), direction)) patch["direction"] = JsonSerializer.SerializeToNode(direction);
        }

        foreach (var (key, field, kind, fallback) in RoundtripAxisFields)
        {
            if (key == "supportShortestPathRotation" && expected.Kind != "rotary") continue;
            var old = EditorTransferValue(oldAxis, field);
            var revised = EditorTransferValue(newAxis, field);
            if (old == revised) continue;
            if (revised == null)
            {
                messages.Add(new JsonObject { ["code"] = "EDITOR_FIELD_OMITTED", ["node"] = expected.Id, ["field"] = field });
                continue;
            }
            var next = EditorTransferScalar(revised, kind, field);
            if ((old ?? fallback) is { } text)
            {
                var previous = EditorTransferScalar(text, kind, field);
                if (Equals(previous, next) || previous is double a && next is double b && (float)a == (float)b) continue;
            }
            if (!transferScheduling && key is "priority" or "order")
            {
                messages.Add(new JsonObject { ["code"] = "EDITOR_AXIS_SCHEDULING_FROM_ORIGINAL", ["node"] = expected.Id,
                    ["field"] = field, ["editorValue"] = JsonSerializer.SerializeToNode(next) });
                continue;
            }
            patch[key] = JsonSerializer.SerializeToNode(next is "Continues" ? "CNC" : next);
        }
        if (expected.Unlimited && (patch.ContainsKey("min") || patch.ContainsKey("max")))
        {
            if (!patch.ContainsKey("min") || !patch.ContainsKey("max")) throw RoundtripError("AXIS_LIMIT_PAIR: " + id);
            patch["unlimited"] = false;
        }
    }

    private static string? RoundtripMotionKind(XElement node) => TemplateXmlType(node) switch
    {
        "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" => EditorTransferValue(node, "AxisType") ?? "Linear",
        "TMachineAxis" => EditorTransferValue(node, "AxisType"),
        _ => null
    };

    private static string? RoundtripParameterId(XElement node) => EditorTransferValue(node, "ParameterName") ??
        (TemplateXmlType(node) is "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" ? "Axis" + TemplateXmlType(node)![^1] + "Pos" : null);

    private sealed partial class TemplateFrames
    {
        internal void SetRoundtripDimensions(IReadOnlyDictionary<string,double> authored)
        {
            foreach (var (key, value) in authored) dimensions.Add(key, value);
        }

        internal double[] RoundtripFrame(EditorBranch branch, string id)
        {
            var frame = Frame(branch.Node, id);
            foreach (var wrapper in branch.Wrappers) frame = KinematicPoses.Multiply(Frame(wrapper, id), frame);
            return frame;
        }
    }
}
