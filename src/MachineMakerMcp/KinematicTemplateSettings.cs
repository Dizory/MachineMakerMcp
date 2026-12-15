using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private static void ApplyTemplateDimensions(XElement machine, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        UpdateDimensions(TemplateChild(machine, "MachineDimensions"), input, "machineDimensions");
    }

    private static void UpdateDimensions(XElement parent, JsonElement input, string path)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new McpException("KINEMATIC_TEMPLATE_DIMENSIONS: " + path);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input.EnumerateObject())
        {
            string key = path + "." + item.Name;
            if (!seen.Add(item.Name)) throw new McpException("KINEMATIC_TEMPLATE_DUPLICATE: " + key);
            var field = TemplateChild(parent, item.Name);
            if (item.Value.ValueKind == JsonValueKind.Object && field.HasElements)
            {
                UpdateDimensions(field, item.Value, key);
                continue;
            }
            string? old = (string?)field.Attribute("DefaultValue");
            string? type = TemplateXmlType(field)?.ToUpperInvariant();
            object value;
            if ((type is null or "BOOLEAN") && bool.TryParse(old, out _))
                value = TemplateBool(item.Value, key);
            else if ((type is null or "DOUBLE" or "FLOAT" or "SINGLE" or "INTEGER" or "INT32") &&
                double.TryParse(old, NumberStyles.Float, CultureInfo.InvariantCulture, out var previous) &&
                double.IsFinite(previous))
            {
                bool toolNumber = item.Name == "N" &&
                    Regex.IsMatch(KinematicCollisions.Id(parent), @"\ATool[0-9]+\z") &&
                    parent.Parent is { } group && KinematicCollisions.Id(group) is
                        "LatheTools" or "ODDriveTools" or "CounterTools" or "AxialTools" or "SubTools";
                if (toolNumber || type is "INTEGER" or "INT32")
                    value = TemplateInt(item.Value, key, toolNumber ? 1 : int.MinValue);
                else
                    value = TemplateNumber(item.Value, key);
            }
            else
                throw new McpException("KINEMATIC_TEMPLATE_DIMENSION: " + key);
            SetTemplateLiteral(field, value);
        }
    }

    private static bool IsTemplateAxis(XElement axis) =>
        TemplateXmlType(axis) is "TMachineStateParameter" or "TAxisXPosition" or "TAxisYPosition"
            or "TAxisZPosition" or "TAxisCPosition" ||
        axis.Name != "SCType" && axis.HasElements;

    private static void ApplyTemplateAxisSettings(XElement machine, XElement state, XElement axis,
        Dictionary<string, JsonElement> fields, bool canRename)
    {
        Set("control", "AxisControl", input =>
        {
            string mode = KinematicTree.ReadText(input, "axes.control");
            if (mode == "CNC") return "Continues";
            return mode is "Continues" or "Manual" or "Indexed" ? mode :
                throw new McpException("KINEMATIC_TEMPLATE_AXIS_CONTROL");
        });
        Set("increment", "Incr", input =>
        {
            var value = TemplateNumber(input, "axes.increment");
            return (float)value > 0 ? value : throw new McpException("KINEMATIC_TEMPLATE_AXIS_INCREMENT");
        });
        Set("hasBrake", "HasBrake", input => TemplateBool(input, "axes.hasBrake"));
        Set("priority", "Priority", input => TemplateInt(input, "axes.priority", int.MinValue));
        Set("order", "Order", input => TemplateInt(input, "axes.order", int.MinValue));
        if (fields["address"].ValueKind == JsonValueKind.Undefined) return;

        string address = KinematicTree.ReadText(fields["address"], "axes.address");
        var field = TemplateChild(axis, "Address");
        string? previous = (string?)field.Attribute("DefaultValue");
        if (address == previous) return;
        if (!canRename || !IsAxisAddress(address) || previous == null || !IsAxisAddress(previous) ||
            state.Elements().Where(e => e != axis).SelectMany(e => e.Elements("Address"))
                .Any(e => !IsAxisAddress((string?)e.Attribute("DefaultValue") ?? "") ||
                    string.Equals((string?)e.Attribute("DefaultValue"), address, StringComparison.OrdinalIgnoreCase)))
            throw new McpException("KINEMATIC_TEMPLATE_AXIS_ADDRESS: " + address);

        if (machine.Descendants().Any(e => (e.HasElements ||
                !string.IsNullOrWhiteSpace((string?)e.Attribute("DefaultValue")) ||
                !string.IsNullOrWhiteSpace(e.Value)) && KinematicCollisions.Id(e) is
                ("ToolChangeMachineState" or "ApproachRefPoints" or "ReturnRefPoints" or
                 "ApproachCommands" or "ReturnCommands" or "DetailedApproachRules" or "DetailedReturnRules")))
            throw new McpException("KINEMATIC_TEMPLATE_AXIS_RULE_REFERENCE: " + previous);

        foreach (var rule in machine.Descendants().Where(e =>
                     KinematicCollisions.Id(e) is "ApproachRule" or "ReturnRule"))
        {
            var value = (string?)rule.Attribute("DefaultValue");
            if (value == null || value.Contains('[') || value.Split(';', StringSplitOptions.TrimEntries)
                .Any(token => string.Equals(token, previous, StringComparison.OrdinalIgnoreCase) ||
                    ((previous is "X" or "Y") && token.Equals("XY", StringComparison.OrdinalIgnoreCase))))
                throw new McpException("KINEMATIC_TEMPLATE_AXIS_RULE_REFERENCE: " + previous);
        }
        SetTemplateLiteral(field, address);

        void Set(string key, string property, Func<JsonElement, object> parse)
        {
            if (fields[key].ValueKind == JsonValueKind.Undefined) return;
            object value = parse(fields[key]);
            var matches = axis.Elements().Where(e => KinematicCollisions.Id(e) == property).ToArray();
            if (matches.Length > 1) throw new McpException("KINEMATIC_TEMPLATE_AMBIGUOUS: " + property);
            if (matches.Length == 0) axis.Add(new XElement(property, new XAttribute("DefaultValue", value)));
            else SetTemplateLiteral(matches[0], value);
        }
    }

    private static void ApplyTemplateHolders(XElement schema, JsonElement entries)
    {
        if (entries.ValueKind == JsonValueKind.Undefined) return;
        foreach (var (node, fields) in TemplateItems(schema, entries, "holders",
                     "number", "channel", "holderType", "inverseRotationDirection", "applications"))
        {
            string? type = TemplateXmlType(node);
            bool tool = type is "TToolHolderNode" or "TMillToolHolder" or "TCutter6DToolHolder" or "TLatheCutterHolder";
            if (!tool && type != "TWorkpieceHolderNode")
                throw new McpException("KINEMATIC_TEMPLATE_HOLDER: " + KinematicCollisions.Id(node));
            if (!tool && (fields["number"].ValueKind != JsonValueKind.Undefined ||
                fields["channel"].ValueKind != JsonValueKind.Undefined))
                throw new McpException("KINEMATIC_TEMPLATE_HOLDER: " + KinematicCollisions.Id(node));
            if (KinematicApplications.Parse(fields["applications"], type) is { } applications)
                KinematicApplications.Write(node, applications);
            UpdateTemplateInt(node, fields["number"], "ToolNumber", 1, allowNew: true);
            UpdateTemplateInt(node, fields["channel"], "Channel", 0, allowNew: true);
            if (fields["holderType"].ValueKind != JsonValueKind.Undefined)
            {
                string holderType = KinematicTree.ReadText(fields["holderType"], "holders.holderType");
                if (holderType is not ("Unknown" or "LeftLatheSpindle" or "RightLatheSpindle"))
                    throw new McpException("KINEMATIC_TEMPLATE_HOLDER_TYPE");
                SetTemplateLiteral(TemplateChild(node, "HolderType"), holderType);
            }
            if (fields["inverseRotationDirection"].ValueKind != JsonValueKind.Undefined)
            {
                string inverse = TemplateBool(fields["inverseRotationDirection"], "holders.inverseRotationDirection");
                if (!node.Elements().Any(e => KinematicCollisions.Id(e) == "InverseRotationDirection"))
                    node.Add(KinematicSettings.Value("InverseRotationDirection", inverse));
                else SetTemplateLiteral(TemplateChild(node, "InverseRotationDirection"), inverse);
            }
        }
    }

    internal static void ApplyTemplateSubmachines(XElement machine, XElement schema, JsonElement entries)
    {
        if (entries.ValueKind == JsonValueKind.Undefined) return;
        if (entries.ValueKind != JsonValueKind.Array)
            throw new McpException("KINEMATIC_TEMPLATE_ARRAY: submachines");
        if (entries.GetArrayLength() == 0) return;

        var lists = machine.Elements().Where(e => KinematicCollisions.Id(e) == "SubMachinesList").ToArray();
        if (lists.Length > 1)
            throw new McpException("KINEMATIC_TEMPLATE_PROPERTY: SubMachinesList");
        var source = lists.SingleOrDefault();
        var list = source == null ? new XElement("SubMachinesList") : new XElement(source);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = schema.DescendantsAndSelf().Where(IsMachineNode).ToLookup(KinematicCollisions.Id, StringComparer.Ordinal);
        var addresses = machine.Elements("MachineStateParameters").SelectMany(e => e.Elements())
            .Where(IsTemplateAxis).Select(e => (string?)e.Element("Address")?.Attribute("DefaultValue"))
            .OfType<string>().Where(IsAxisAddress).ToHashSet(StringComparer.Ordinal);

        foreach (var input in entries.EnumerateArray())
        {
            var fields = KinematicTree.Fields(input, "submachines", "id", "operation", "type",
                "caption", "channel", "toolNode", "workpieceNode", "xAxis", "yAxis", "zAxis", "uAxis",
                "r1Axis", "r2Axis", "toolAxis", "originG54BaseNode", "approach", "retract", "inverseAutoLcs", "originG54");
            string id = KinematicTree.ReadText(fields["id"], "submachines.id");
            string operation = fields["operation"].ValueKind == JsonValueKind.Undefined ? "update" :
                KinematicTree.ReadText(fields["operation"], "submachines.operation");
            if (operation is not ("add" or "replace" or "remove" or "update"))
                throw new McpException("KINEMATIC_TEMPLATE_SUBMACHINE_OPERATION: " + operation);
            var targets = list.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), id,
                StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!seen.Add(id) || targets.Length != (operation == "add" ? 0 : 1) ||
                (targets.Length == 1 && (targets[0].Name != "SCType" || KinematicCollisions.Id(targets[0]) != id)))
                throw new McpException("KINEMATIC_TEMPLATE_TARGET: submachines." + id);

            switch (operation)
            {
                case "add":
                case "replace":
                    var pair = KinematicSubmachines.Build(input, "submachines." + id,
                        null, addresses, Resolve, template: true);
                    if (operation == "add") list.Add(pair);
                    else targets[0].ReplaceWith(pair);
                    break;
                case "remove":
                    if (input.EnumerateObject().Any(e => e.Name is not ("id" or "operation")))
                        throw new McpException("KINEMATIC_TEMPLATE_SUBMACHINE_REMOVE: " + id);
                    targets[0].Remove();
                    break;
                case "update":
                    if (fields["type"].ValueKind != JsonValueKind.Undefined)
                        throw new McpException("KINEMATIC_TEMPLATE_SUBMACHINE_TYPE: " + id);
                    Update(targets[0], fields);
                    break;
            }
        }

        if (source == null) machine.Add(list);
        else source.ReplaceWith(list);

        (string Id, string Kind)? Resolve(string id)
        {
            if (nodes[id].ToArray() is not [var target]) return null;
            return (id, AxisKind(target, "Linear") ? "linear" : AxisKind(target, "Rotary") ? "rotary" : "node");
        }

        void Update(XElement node, Dictionary<string, JsonElement> fields)
        {
            string? type = TemplateXmlType(node);
            if (type is not ("SubMachine" or "TrevisanSubMachine" or "SubMachine5x"))
                throw new McpException("KINEMATIC_TEMPLATE_SUBMACHINE: " + KinematicCollisions.Id(node));
            if (fields["caption"].ValueKind != JsonValueKind.Undefined)
                node.SetAttributeValue("Caption", KinematicTree.ReadText(fields["caption"], "submachines.caption"));

            UpdateTemplateInt(node, fields["channel"], "Channel", 0, allowNew: true);
            Reference("toolNode", "ToolNode", required: true);
            Reference("workpieceNode", "WrkNode", required: true);
            Reference("xAxis", "XAxisID", "linear");
            Reference("yAxis", "YAxisID", "linear");
            Reference("zAxis", "ZAxisID", "linear");
            Reference("uAxis", "UAxisID", "linear", type == "TrevisanSubMachine", required: true);
            Reference("r1Axis", "R1AxisID", "rotary", type == "SubMachine5x", required: true);
            Reference("r2Axis", "R2AxisID", "rotary", type == "SubMachine5x", required: true);
            if (type == "SubMachine5x" && (fields["r1Axis"].ValueKind != JsonValueKind.Undefined ||
                    fields["r2Axis"].ValueKind != JsonValueKind.Undefined) &&
                (string?)node.Element("R1AxisID")?.Attribute("DefaultValue") is { Length: > 0 } first &&
                first == (string?)node.Element("R2AxisID")?.Attribute("DefaultValue"))
                throw new McpException("KINEMATIC_TEMPLATE_NODE_REFERENCE: " + first);
            Reference("toolAxis", "ToolAxisID");
            Reference("originG54BaseNode", "OriginG54BaseNode");

            if (fields["inverseAutoLcs"].ValueKind != JsonValueKind.Undefined)
                Set("InverseAutoLCS", TemplateBool(fields["inverseAutoLcs"], "submachines.inverseAutoLcs"));
            if (fields["originG54"].ValueKind != JsonValueKind.Undefined)
            {
                var translation = KinematicSettings.Point("Translation", fields["originG54"]);
                if (!node.Elements().Any(e => KinematicCollisions.Id(e) == "OriginG54")) node.Add(new XElement("OriginG54", translation));
                else
                {
                    var origin = TemplateChild(node, "OriginG54");
                    var existing = TemplateChild(origin, "Translation");
                    foreach (var component in translation.Elements())
                    {
                        string name = component.Name.LocalName;
                        var value = component.Attribute("DefaultValue")!.Value;
                        if (!existing.Elements().Any(e => KinematicCollisions.Id(e) == name)) existing.Add(component);
                        else SetTemplateLiteral(TemplateChild(existing, name), value);
                    }
                }
            }
            Rule("approach", "ApproachRule");
            Rule("retract", "ReturnRule");

            void Reference(string key, string property, string? kind = null, bool supported = true, bool required = false)
            {
                if (fields[key].ValueKind == JsonValueKind.Undefined) return;
                var reference = fields[key].ValueKind == JsonValueKind.String ? fields[key].GetString() : null;
                if (!supported || reference == null ||
                    (reference.Length == 0 ? required :
                        Resolve(reference) is not { } target || kind != null && target.Kind != kind))
                    throw new McpException("KINEMATIC_TEMPLATE_NODE_REFERENCE: " + (reference ?? key));
                Set(property, reference);
            }

            void Rule(string key, string property)
            {
                if (fields[key].ValueKind != JsonValueKind.Undefined)
                    Set(property, KinematicSubmachines.BuildRule(fields[key], "submachines." + key, addresses));
            }

            void Set(string property, object value)
            {
                if (!node.Elements().Any(e => KinematicCollisions.Id(e) == property))
                    node.Add(KinematicSettings.Value(property, value));
                else
                {
                    var target = TemplateChild(node, property);
                    if (!target.HasElements && !target.HasAttributes && string.IsNullOrWhiteSpace(target.Value))
                        target.SetAttributeValue("DefaultValue", value);
                    else SetTemplateLiteral(target, value);
                }
            }
        }

        bool IsMachineNode(XElement element) => element == schema || IsBranchElement(element);

        static bool AxisKind(XElement element, string kind) =>
            TemplateXmlType(element) is "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" &&
            (string?)element.Element("AxisType")?.Attribute("DefaultValue") == kind;
    }

    private static IEnumerable<(XElement Node, Dictionary<string, JsonElement> Fields)> TemplateItems(
        XElement schema, JsonElement entries, string path, params string[] settings)
    {
        if (entries.ValueKind != JsonValueKind.Array)
            throw new McpException("KINEMATIC_TEMPLATE_ARRAY: " + path);
        var index = schema.Descendants("SCType").ToLookup(KinematicCollisions.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in entries.EnumerateArray())
        {
            var fields = KinematicTree.Fields(input, path, ["id", .. settings]);
            var id = KinematicTree.ReadText(fields["id"], path + ".id");
            var node = id.Contains('/') ? BranchAtPath(schema, id) :
                index[id].ToArray() is [var match] ? match : null;
            if (node == null || !seen.Add(string.Join('/', node.AncestorsAndSelf().Reverse().Select(KinematicCollisions.Id))))
                throw new McpException("KINEMATIC_TEMPLATE_TARGET: " + path + "." + id);
            yield return (node, fields);
        }
    }

    private static XElement TemplateChild(XElement parent, string name) =>
        parent.Elements().Where(e => KinematicCollisions.Id(e) == name).ToArray() is [var child]
            ? child : throw new McpException("KINEMATIC_TEMPLATE_PROPERTY: " + name);

    private static string? TemplateXmlType(XElement node)
    {
        string? value = (string?)node.Attribute("Type");
        string? alternate = (string?)node.Attribute("type");
        if (value != null && alternate != null && value != alternate)
            throw new McpException("KINEMATIC_TEMPLATE_AMBIGUOUS_TYPE: " + KinematicCollisions.Id(node));
        return value ?? alternate;
    }

    private static void UpdateTemplateInt(XElement node, JsonElement input, string property, int min, bool allowNew = false)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        int value = TemplateInt(input, property, min);
        if (allowNew && !node.Elements().Any(e => KinematicCollisions.Id(e) == property))
            node.Add(new XElement(property, new XAttribute("DefaultValue", value)));
        else
            SetTemplateLiteral(TemplateChild(node, property), value);
    }

    private static void SetTemplateLiteral(XElement field, object value)
    {
        if (field.HasElements || !string.IsNullOrWhiteSpace(field.Value) ||
            (string?)field.Attribute("DefaultValue") is not { } old || old.Contains('[') ||
            field.Attribute("DefaultValueExpression") != null)
            throw new McpException("KINEMATIC_TEMPLATE_LITERAL: " + KinematicCollisions.Id(field));
        field.SetAttributeValue("DefaultValue", value);
    }

    private static bool IsAxisAddress(string value) => Regex.IsMatch(value, @"\A[A-Za-z][A-Za-z0-9_]*\z");

    private static string TemplateBool(JsonElement input, string path) => input.ValueKind switch
    {
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        _ => throw new McpException("KINEMATIC_TEMPLATE_BOOLEAN: " + path)
    };

    private static int TemplateInt(JsonElement input, string path, int minimum) =>
        input.ValueKind == JsonValueKind.Number && input.TryGetInt32(out int value) && value >= minimum
            ? value : throw new McpException("KINEMATIC_TEMPLATE_INTEGER: " + path);

    private static double TemplateNumber(JsonElement input, string path) =>
        input.ValueKind == JsonValueKind.Number && input.TryGetDouble(out double value) && float.IsFinite((float)value)
            ? value : throw new McpException("KINEMATIC_TEMPLATE_NUMBER: " + path);
}
