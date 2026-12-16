using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string ConfiguredSwissId = "SwissConfigured";

    private static JsonObject BuildConfiguredSwiss(string name, JsonElement? setup)
    {
        var empty = JsonSerializer.SerializeToElement(new { });
        var options = KinematicTree.Fields(setup ?? empty, "setup", "layout", "axes", "includeY2", "toolGroups", "spindles", "overlay");
        string layout = KinematicTree.ReadText(options["layout"], "setup.layout", "A");
        if (!KinematicBuiltin.SwissLayouts.Contains(layout, StringComparer.Ordinal))
            throw new McpException("KINEMATIC_SWISS_LAYOUT: expected A, B, C, D or JSL");

        var axes = ObjectFields(options["axes"], "setup.axes", "X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B");
        bool hasB = axes["B"].ValueKind != JsonValueKind.Undefined;
        bool hasY2 = options["includeY2"].ValueKind switch
        {
            JsonValueKind.Undefined => layout is "C" or "D" || axes["Y2"].ValueKind != JsonValueKind.Undefined,
            JsonValueKind.True => true,
            JsonValueKind.False when axes["Y2"].ValueKind == JsonValueKind.Undefined => false,
            _ => throw new McpException("setup.includeY2 must be a Boolean and cannot disable an axis supplied in setup.axes.Y2.")
        };
        var nodes = SwissAxisNodes(layout, hasY2, firstChannel: 0);
        if (hasB)
        {
            var tilt = AddNode("AxisB", "AxisX1", "rotary");
            tilt["address"] = "B";
            tilt["channel"] = 0;
            tilt["direction"] = new JsonArray(1, 0, 0);
            tilt["min"] = -90;
            tilt["max"] = 90;
        }
        foreach (var node in nodes.Select(item => item!.AsObject()))
        {
            if (node["address"]?.GetValue<string>() is not { } address || axes[address].ValueKind == JsonValueKind.Undefined)
                continue;
            string path = "setup.axes." + address;
            string[] fields = ["min", "max", "home", "design", "control", "increment", "hasBrake", "origin", "image"];
            var axis = KinematicTree.Fields(axes[address], path, fields);
            if (address == "B" && axis["origin"].ValueKind == JsonValueKind.Undefined)
                throw new McpException(path + ".origin must specify the B rotation center in the parent frame.");
            Copy(node, axis, fields);
        }

        var spindles = ObjectFields(options["spindles"], "setup.spindles", "MainSpindle", "SubSpindle");
        AddSpindle("MainSpindle", main: true);
        AddSpindle("SubSpindle", main: false);

        var groups = ObjectFields(options["toolGroups"], "setup.toolGroups", "LatheTools", "ODDriveTools", "MainAxialTools",
            "SubAxialTools", "CounterTools", "SubTools");
        string x1 = "Axis" + SwissFirstAddress(layout, "X1");
        string y1 = "Axis" + SwissFirstAddress(layout, "Y1");
        string axial = hasB ? "AxisB" : "AxisX1";
        bool x2AlongX = SwissX2MovesAlongX(layout);
        string? x2 = x2AlongX ? "AxisX2" : hasY2 && layout == "A" ? "AxisY2" : null;
        string? y2 = hasY2 && layout is ("C" or "D") ? "AxisY2" : !x2AlongX ? "AxisX2" : null;
        AddNode("ODTools", "AxisX1", "fixed");
        ToolGroup("LatheTools", "ODTools", 9, 0, x1, y1, "AxisZ1", "TLatheCutterHolder");
        ToolGroup("ODDriveTools", "ODTools", 9, 0, x1, y1, "AxisZ1", "TMillToolHolder");
        ToolGroup("MainAxialTools", axial, 9, 0, x1, y1, "AxisZ1", "TToolHolderNode");
        ToolGroup("SubAxialTools", axial, 9, 1, x1, y1, "AxisZ2", "TToolHolderNode");
        ToolGroup("CounterTools", hasY2 ? "AxisY2" : "Base", 9, 1, x2, y2, "AxisZ2", "TToolHolderNode");
        ToolGroup("SubTools", "AxisZ2", 5, 1, x2, y2, "AxisZ1", "TToolHolderNode");

        var submachines = new JsonArray(
            Route("MainSub", 0, "ODTools", "MainSpindle", x1, y1, "AxisZ1"),
            Route("AxialMain", 0, "MainAxialTools", "MainSpindle", x1, y1, "AxisZ1"),
            Route("TakeoverSub", 1, "SubSpindle", "MainSpindle", x2AlongX ? "AxisX2" : null,
                x2AlongX ? null : "AxisX2", "AxisZ2", originG54: "AxisZ1"),
            Route("CounterSub", 1, "CounterTools", "SubSpindle", x2, y2, "AxisZ2"),
            Route("AxialSub", 1, "SubAxialTools", "SubSpindle", x1, y1, "AxisZ2"));
        var definition = new JsonObject { ["name"] = name, ["group"] = "Swiss", ["nodes"] = nodes, ["submachines"] = submachines };
        if (options["overlay"].ValueKind != JsonValueKind.Undefined) ApplyTemplateOverlay(definition, options["overlay"]);
        return definition;

        Dictionary<string, JsonElement> ObjectFields(JsonElement source, string path, params string[] keys) =>
            KinematicTree.Fields(source.ValueKind == JsonValueKind.Undefined ? empty : source, path, keys);

        JsonObject AddNode(string id, string parent, string kind)
        {
            var node = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
            nodes.Add(node);
            return node;
        }

        void AddSpindle(string id, bool main)
        {
            var spindle = SwissSpindle(main ? 0 : 1, main);
            var fields = ObjectFields(spindles[id], "setup.spindles." + id, "origin", "rotation", "defaultClampId", "inverseRotationDirection");
            Copy(spindle, fields, "origin", "rotation", "defaultClampId", "inverseRotationDirection");
            nodes.Add(spindle);
        }

        void ToolGroup(string id, string parent, int capacity, int channel, string? x, string? y, string z, string holderClass)
        {
            string path = "setup.toolGroups." + id;
            var group = ObjectFields(groups[id], path, "origin", "rotation", "image", "sockets");
            var plate = AddNode(id, parent, "fixed");
            Copy(plate, group, "origin", "rotation", "image");
            var sockets = group["sockets"];
            if (sockets.ValueKind == JsonValueKind.Undefined) return;
            if (sockets.ValueKind != JsonValueKind.Array || sockets.GetArrayLength() > capacity)
                throw new McpException($"{path}.sockets requires an array of up to {capacity} sockets.");
            var slots = new HashSet<int>();
            var numbers = new HashSet<int>();
            foreach (var socket in sockets.EnumerateArray())
            {
                var fields = KinematicTree.Fields(socket, path + ".sockets", "slot", "number", "origin", "rotation", "holderClass", "toolType", "applications");
                int slot = ReadPositive(fields["slot"], path + ".sockets.slot");
                if (slot > capacity || !slots.Add(slot))
                    throw new McpException($"{path}.sockets.slot must be unique and in the range 1–{capacity}.");
                int number = ReadPositive(fields["number"], path + ".sockets.number");
                if (!numbers.Add(number)) throw new McpException(path + ".sockets.number must be unique within the tool group.");
                if (fields["origin"].ValueKind == JsonValueKind.Undefined || fields["rotation"].ValueKind == JsonValueKind.Undefined)
                    throw new McpException(path + ".sockets must supply the measured origin and rotation of each holder.");
                var holder = AddNode(id + "Tool" + slot, id, "tool");
                holder["channel"] = channel;
                holder["number"] = number;
                holder["holderClass"] = holderClass;
                FeedAxes(holder, x, y, z);
                Copy(holder, fields, "origin", "rotation", "holderClass", "toolType", "applications");
            }
        }
    }

    private static void Copy(JsonObject target, Dictionary<string, JsonElement> fields, params string[] keys)
    {
        foreach (string key in keys)
            if (fields[key].ValueKind != JsonValueKind.Undefined)
                target[key] = JsonNode.Parse(fields[key].GetRawText());
    }

    private static int ReadPositive(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed) && parsed > 0
            ? parsed : throw new McpException(path + " must be a positive integer.");

    private static void FeedAxes(JsonObject target, string? x, string? y, string z)
    {
        if (x != null) target["xAxis"] = x;
        if (y != null) target["yAxis"] = y;
        target["zAxis"] = z;
    }

    private static JsonObject Route(string id, int channel, string tool, string workpiece, string? x, string? y, string z,
        string? originG54 = null)
    {
        var route = new JsonObject
        {
            ["id"] = id, ["channel"] = channel, ["toolNode"] = tool, ["workpieceNode"] = workpiece,
            ["originG54BaseNode"] = originG54 ?? z
        };
        FeedAxes(route, x, y, z);
        return route;
    }
}
