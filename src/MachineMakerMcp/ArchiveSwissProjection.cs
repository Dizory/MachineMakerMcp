using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class ArchiveGraph
{
    internal static JsonElement ProjectSwissScheme(JsonElement definition)
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("swiss", out _))
            throw new McpException("MMM_SCHEME_SWISS: expected a parametric Swiss definition.");
        if (!definition.TryGetProperty("submachines", out var channels) ||
            channels.ValueKind != JsonValueKind.Array || channels.GetArrayLength() == 0)
            throw new McpException("MMM_SCHEME_SWISS: explicit projection requires a nonempty submachines list.");

        var nativeInput = SchemeInput(definition, out bool subAxial);
        var plan = KinematicSwiss.Build(nativeInput, "SwissProjection", Guid.Empty, out var tree);
        var machine = plan.Doc.Root!.Element("SCType")!;
        var dimensions = machine.Element("MachineDimensions")!;
        var state = machine.Element("MachineStateParameters")!;
        var axes = tree.Nodes.Where(node => node.IsMotion).ToDictionary(node => node.Id, StringComparer.Ordinal);
        var axisByAddress = axes.Values.ToDictionary(node => node.Address!, node => node.Id, StringComparer.Ordinal);
        var nodes = new JsonArray();

        var root = Add("Base", "base");
        BindImage(root, "Schema");
        foreach (var axis in tree.Nodes.Where(node => node.IsMotion))
        {
            var node = Add(axis.Id, axis.Kind, RootId(axis.Parent!));
            node["address"] = axis.Address;
            node["direction"] = Vector(axis.Direction);
            node["origin"] = Vector(axis.Origin);
            node["min"] = axis.Min;
            node["max"] = axis.Max;
            node["home"] = axis.Home;
            node["design"] = axis.Design;
            node["control"] = axis.Control;
            node["channel"] = axis.Channel + 1;
            node["scale"] = axis.Scale;
            node["priority"] = axis.Priority;
            var declaration = state.Element(axis.Id + "Pos")!;
            if (declaration.Element("Incr")?.Attribute("DefaultValue") is { } increment)
                node["increment"] = (double)increment;
            if (declaration.Element("HasBrake")?.Attribute("DefaultValue") is { } brake)
                node["hasBrake"] = (bool)brake;
            BindImage(node, axis.Id);
        }

        // Match CompleteSwiss's fixed mounting parts when the corresponding physical
        // motion is disabled. Neither placeholder accepts seats requiring that motion.
        if (!axes.ContainsKey("AxisB")) Add("AxisB", "fixed", "AxisX1");
        if (!axes.ContainsKey("AxisY2")) Add("AxisY2", "fixed", "Base");
        Spindle("MainSpindle", "AxisC1", "LeftLatheSpindle", 1);
        Spindle("SubSpindle", "AxisC2", "RightLatheSpindle", 2);

        ToolBlock("LatheTools", "ODTurnToolsBlock", "AxisX1", 1, "TLatheCutterHolder");
        ToolBlock("ODDriveTools", "ODDriveToolsBlock", "AxisX1", 1);
        ToolBlock("AxialTools", "MainAxialTools", "AxisB", 1, "TMillToolHolder", enabled: !subAxial);
        ToolBlock("AxialTools", "SubAxialTools", "AxisB", 2, "TMillToolHolder", enabled: subAxial);
        ToolBlock("CounterTools", "CounterToolsBlock", "AxisY2", 2);
        ToolBlock("SubTools", "SubSpindleTools", "AxisZ2", 2);

        var projected = new JsonObject
        {
            ["name"] = tree.Name,
            ["group"] = "Swiss",
            ["nodes"] = nodes,
            ["machineDimensions"] = new JsonObject
            {
                ["MaxD"] = Value(dimensions, "MaxD"),
                ["MaxZ"] = Value(dimensions, "MaxZ"),
                ["AxialToolsThickness"] = Value(dimensions.Element("AxialTools")!, "Thickness")
            },
            ["submachines"] = RemapLinks(channels, "toolNode", "workpieceNode", "xAxis", "yAxis", "zAxis", "uAxis",
                "r1Axis", "r2Axis", "toolAxis", "originG54BaseNode")
        };
        foreach (string field in new[] { "toolChange", "floorCS", "leads", "drawingDimensions", "visual", "machineSettings" })
            if (nativeInput.TryGetProperty(field, out var value)) projected[field] = Parse(value);
        if (nativeInput.TryGetProperty("collisionPairs", out var collisions))
            projected["collisionPairs"] = RemapLinks(collisions, "node1", "node2");

        var result = JsonSerializer.SerializeToElement(projected);
        _ = KinematicTree.ForPreview(result);
        return result;

        JsonObject Add(string id, string kind, string? parent = null)
        {
            var node = new JsonObject { ["id"] = id, ["kind"] = kind };
            if (parent != null) node["parent"] = parent;
            nodes.Add(node);
            return node;
        }

        void BindImage(JsonObject target, string id)
        {
            if (nativeInput.TryGetProperty("images", out var images) && images.TryGetProperty(id, out var image))
                target["image"] = Parse(image);
        }

        void Spindle(string id, string axis, string holderType, int channel)
        {
            var node = Add(id, "workpiece", axis);
            node["spindleAxis"] = axis;
            node["holderType"] = holderType;
            node["channel"] = channel;
            node["number"] = channel;
            node["defaultClampId"] = 1;
            node["inverseRotationDirection"] = true;
        }

        void ToolBlock(string group, string id, string axis, int channel, string? holderClass = null, bool enabled = true)
        {
            Add(id, "fixed", axis);
            if (!enabled) return;
            var slots = dimensions.Element(group)!.Elements().Where(slot =>
                (string?)slot.Element("Enabled")?.Attribute("DefaultValue") == "True").ToArray();
            if (slots.Length != 0 && (group == "AxialTools" || group == "CounterTools") && !axes.ContainsKey(axis))
                throw new McpException($"MMM_SWISS_TOOLS: {group} requires its authored axis");

            foreach (var slot in slots)
            {
                var tool = Add(group + slot.Name.LocalName, "tool", id);
                tool["origin"] = Vector(SwissSlotOrigin(slot, group, subAxial));
                tool["number"] = (int)slot.Element("N")!.Attribute("DefaultValue")!;
                tool["channel"] = channel;
                if (holderClass == null) continue;
                tool["holderClass"] = holderClass;
                tool["xAxis"] = axisByAddress["X1"];
                tool["yAxis"] = axisByAddress["Y1"];
                tool["zAxis"] = axisByAddress[group == "AxialTools" && subAxial ? "Z2" : "Z1"];
            }
        }

        static string RootId(string id) => id == "Schema" ? "Base" : id;
        static JsonNode? Parse(JsonElement value) => JsonNode.Parse(value.GetRawText(),
            documentOptions: new() { AllowDuplicateProperties = false });
        static JsonNode? Vector(double[] values) => JsonSerializer.SerializeToNode(values);
        static double Value(XElement element, string name) =>
            (double)element.Element(name)!.Attribute("DefaultValue")!;

        static JsonArray RemapLinks(JsonElement entries, params string[] keys)
        {
            var copy = Parse(entries)!.AsArray();
            foreach (var entry in copy.OfType<JsonObject>())
                foreach (string key in keys)
                    if (entry[key] is JsonValue value && value.TryGetValue<string>(out string? id) && id == "Schema")
                        entry[key] = "Base";
            return copy;
        }
    }
}
