using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicRobotAxisSpec
{
    internal static string Create(JsonElement specification)
    {
        var fields = KinematicTree.Fields(specification, "specification", "name", "class", "base", "joints", "flange", "tcp", "format", "version");
        const string format = "explicit-robot-axis-spec";
        if (fields["format"].ValueKind != JsonValueKind.Undefined &&
                (fields["format"].ValueKind != JsonValueKind.String || fields["format"].GetString() != format) ||
            fields["version"].ValueKind != JsonValueKind.Undefined &&
                (fields["version"].ValueKind != JsonValueKind.Number || !fields["version"].TryGetInt32(out int version) || version != 1))
            throw new McpException("ROBOT_SPEC_INVALID: expected explicit-robot-axis-spec version 1");
        string name = KinematicTree.ReadText(fields["name"], "specification.name");
        string robotClass = KinematicTree.ReadText(fields["class"], "specification.class");
        int expected = robotClass switch
        {
            "Robot4Axes" => 4,
            "Robot5Axes" => 5,
            _ => throw new McpException("ROBOT_SPEC_INVALID: explicitTree expects Robot4Axes or Robot5Axes")
        };
        var joints = fields["joints"];
        if (joints.ValueKind != JsonValueKind.Array || joints.GetArrayLength() != expected)
            throw new McpException($"ROBOT_SPEC_INVALID: {robotClass} expects {expected} rotary joints");

        var mapped = new List<Dictionary<string, JsonElement>>(expected);
        foreach (var value in joints.EnumerateArray())
        {
            var joint = KinematicTree.Fields(value, "joint", "axis", "min", "max", "home", "designTime", "limits", "address", "image", "drive");
            var axis = KinematicTree.Fields(joint["axis"], "joint.axis", "point", "direction");
            var item = joint.Where(entry => entry.Value.ValueKind != JsonValueKind.Undefined &&
                entry.Key is not ("axis" or "designTime" or "limits"))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            item.Add("point", axis["point"]);
            if (axis["direction"].ValueKind == JsonValueKind.Undefined)
                throw new McpException("ROBOT_SPEC_INVALID: joint.axis.direction is required");
            item.Add("direction", axis["direction"]);
            if (joint["designTime"].ValueKind != JsonValueKind.Undefined)
                item.Add("design", joint["designTime"]);
            if (joint["limits"].ValueKind == JsonValueKind.False)
            {
                item.Remove("min");
                item.Remove("max");
                item.Add("unlimited", JsonSerializer.SerializeToElement(true));
            }
            else if (joint["limits"].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True))
                throw new McpException("ROBOT_SPEC_INVALID: joint.limits must be a Boolean");
            // Report the missing field before serializing JsonElement.Undefined.
            if (axis["point"].ValueKind == JsonValueKind.Undefined)
                throw new McpException("ROBOT_SPEC_INVALID: joint.axis.point is required");
            mapped.Add(item);
        }

        var setup = fields.Where(entry => entry.Value.ValueKind != JsonValueKind.Undefined &&
            entry.Key is ("base" or "flange" or "tcp"))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        setup.Add("joints", JsonSerializer.SerializeToElement(mapped));
        var layout = JsonSerializer.SerializeToNode(
            KinematicRobotLayout.Generate(name, JsonSerializer.SerializeToElement(setup), "Internal"))!.AsObject();
        var exchange = JsonNode.Parse(specification.GetRawText())!.AsObject();
        exchange["format"] = format;
        exchange["version"] = 1;
        layout["specification"] = exchange;
        layout["requestedClass"] = robotClass;
        layout["outputFormat"] = "explicitTree";
        layout["nativeGenericRobotSpec"] = false;
        return layout.ToJsonString();
    }
}
