using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicSubmachines
{
    internal static void Append(XElement machine, KinematicTree tree, JsonElement definition)
    {
        if (!definition.TryGetProperty("submachines", out var entries))
            return;
        if (entries.ValueKind != JsonValueKind.Array)
            throw new McpException("submachines must be an array.");
        if (entries.GetArrayLength() == 0)
            return;

        var nodes = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var addresses = tree.Nodes.Where(n => n.Address != null).Select(n => n.Address!).ToHashSet(StringComparer.Ordinal);
        var hasXY = addresses.Contains("X") && addresses.Contains("Y");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new XElement("SubMachinesList");
        var index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            var path = $"submachines[{index++}]";
            if (entry.ValueKind != JsonValueKind.Object)
                throw new McpException($"{path} must be an object.");
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in entry.EnumerateObject())
            {
                if (field.Name is not ("id" or "type" or "caption" or "toolNode" or "workpieceNode" or "channel"
                    or "xAxis" or "yAxis" or "zAxis" or "uAxis" or "toolAxis" or "originG54BaseNode" or "approach" or "retract"
                    or "r1Axis" or "r2Axis" or "inverseAutoLcs" or "originG54"))
                    throw new McpException($"{path}.{field.Name} is not a supported property.");
                if (!fields.Add(field.Name))
                    throw new McpException($"{path}.{field.Name} must be specified once.");
            }

            var id = ReadString(entry, path, "id", required: true);
            try
            {
                XmlConvert.VerifyNCName(id);
            }
            catch (XmlException)
            {
                throw new McpException($"{path}.id must be a valid XML identifier.");
            }
            if (!ids.Add(id))
                throw new McpException($"{path}.id '{id}' is already used by another submachine.");
            if (!entry.TryGetProperty("channel", out var channelValue) || channelValue.ValueKind != JsonValueKind.Number
                || !channelValue.TryGetInt32(out var channel) || channel < 0)
                throw new McpException($"{path}.channel must be a nonnegative integer.");

            var type = fields.Contains("type") ? ReadString(entry, path, "type") : "SubMachine";
            if (type is not ("SubMachine" or "TrevisanSubMachine" or "SubMachine5x"))
                throw new McpException($"{path}.type must be 'SubMachine', 'SubMachine5x' or 'TrevisanSubMachine'.");
            if (type != "TrevisanSubMachine" && fields.Contains("uAxis"))
                throw new McpException($"{path}.uAxis is supported only for TrevisanSubMachine.");
            if (type != "SubMachine5x" && (fields.Contains("r1Axis") || fields.Contains("r2Axis")))
                throw new McpException($"{path}.r1Axis/r2Axis require SubMachine5x.");

            var caption = ReadString(entry, path, "caption");
            var submachine = new XElement("SCType", new XAttribute("ID", id), new XAttribute("Type", type));
            if (caption.Length > 0)
                submachine.Add(new XAttribute("Caption", caption));
            submachine.Add(
                Property("ToolNode", Reference("toolNode", required: true)),
                Property("WrkNode", Reference("workpieceNode", required: true)),
                Property("Channel", channel),
                Property("XAxisID", Reference("xAxis", linear: true)),
                Property("YAxisID", Reference("yAxis", linear: true)),
                Property("ZAxisID", Reference("zAxis", linear: true)),
                Property("ToolAxisID", Reference("toolAxis")));
            if (type == "TrevisanSubMachine")
                submachine.Add(Property("UAxisID", Reference("uAxis", required: true, linear: true)));
            if (type == "SubMachine5x")
            {
                string first = Reference("r1Axis", required: true), second = Reference("r2Axis", required: true);
                if (first == second || !Rotary(first) || !Rotary(second))
                    throw new McpException($"{path}.r1Axis/r2Axis must reference distinct rotary axes.");
                submachine.Add(Property("R1AxisID", first), Property("R2AxisID", second));
                bool Rotary(string key) => nodes.TryGetValue(key, out var n) && n.Kind == "rotary" && n.Stations == null;
            }
            submachine.Add(Property("OriginG54BaseNode", Reference("originG54BaseNode")));
            if (entry.TryGetProperty("inverseAutoLcs", out var inverse))
            {
                if (inverse.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new McpException($"{path}.inverseAutoLcs must be a Boolean.");
                submachine.Add(Property("InverseAutoLCS", inverse.GetBoolean().ToString()));
            }
            if (entry.TryGetProperty("originG54", out var origin))
                submachine.Add(new XElement("OriginG54", KinematicSettings.Point("Translation", origin)));
            AddRule("approach", "ApproachRule");
            AddRule("retract", "ReturnRule");
            list.Add(submachine);

            void AddRule(string key, string property)
            {
                if (!entry.TryGetProperty(key, out var rule)) return;
                if (rule.ValueKind != JsonValueKind.Array || rule.GetArrayLength() == 0)
                    throw new McpException($"{path}.{key} must be a nonempty array of axis addresses.");
                var sequence = new List<string>();
                foreach (var item in rule.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } address ||
                        !(address == "XY" ? hasXY : addresses.Contains(address)))
                        throw new McpException($"{path}.{key}[{sequence.Count}] must refer to an axis address or 'XY' when both X and Y exist.");
                    sequence.Add(address);
                }
                submachine.Add(Property(property, string.Join(';', sequence)));
            }

            string Reference(string name, bool required = false, bool linear = false)
            {
                var reference = ReadString(entry, path, name, required);
                if (reference.Length == 0)
                    return reference;
                if (!nodes.TryGetValue(reference, out var node))
                    throw new McpException($"{path}.{name} references unknown node '{reference}'.");
                if (linear && node.Kind != "linear")
                    throw new McpException($"{path}.{name} must reference a linear axis.");
                return node.Kind == "base" ? "Schema" : node.Id;
            }
        }

        machine.Add(list);
    }

    private static XElement Property(string name, object value) => new(name, new XAttribute("DefaultValue", value));

    private static string ReadString(JsonElement entry, string path, string name, bool required = false)
    {
        if (entry.TryGetProperty(name, out var value))
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new McpException($"{path}.{name} must be a string.");
            var text = value.GetString()!;
            if (!required || !string.IsNullOrWhiteSpace(text))
            {
                try { return XmlConvert.VerifyXmlChars(text); }
                catch (XmlException) { throw new McpException($"{path}.{name} contains invalid XML characters."); }
            }
        }
        else if (!required)
        {
            return "";
        }

        throw new McpException($"{path}.{name} is required.");
    }
}
