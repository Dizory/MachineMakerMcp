using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicRobotAxisSpec
{
    internal static JsonObject Create(JsonElement specification)
    {
        var fields = KinematicTree.Fields(specification, "specification", "name", "class", "base", "joints", "flange",
            "tcp", "format", "version", "setup", "robotProfile", "robotInput", "controllerProfile");
        const string format = "explicit-robot-axis-spec";
        if (fields["format"].ValueKind != JsonValueKind.Undefined &&
                (fields["format"].ValueKind != JsonValueKind.String || fields["format"].GetString() != format) ||
            fields["version"].ValueKind != JsonValueKind.Undefined &&
                (fields["version"].ValueKind != JsonValueKind.Number || !fields["version"].TryGetInt32(out int version) || version != 1))
            throw new McpException("ROBOT_SPEC_INVALID: expected explicit-robot-axis-spec version 1");
        string name = KinematicTree.ReadText(fields["name"], "specification.name");
        string robotClass = KinematicTree.ReadText(fields["class"], "specification.class");
        object generated;
        if (robotClass is "Robot6AxesHeavyDuty" or "Robot6AxesFlexibleHeavyDuty" or "Palletizing")
        {
            if (new[] { "base", "joints", "flange", "tcp" }.Any(key => fields[key].ValueKind != JsonValueKind.Undefined))
                throw new McpException("ROBOT_SPEC_INVALID: place specialized layout fields inside setup");
            string? robotProfile = fields["robotProfile"].ValueKind == JsonValueKind.Undefined ? null :
                KinematicTree.ReadText(fields["robotProfile"], "specification.robotProfile");
            generated = KinematicRobotLayout.GenerateSpecialized(name, robotClass, fields["setup"], robotProfile);
        }
        else
        {
            if (fields["setup"].ValueKind != JsonValueKind.Undefined || fields["robotProfile"].ValueKind != JsonValueKind.Undefined)
                throw new McpException("ROBOT_SPEC_INVALID: setup and robotProfile are for specialized layouts");
            generated = CreateSerial(name, robotClass, fields);
        }

        var layout = JsonSerializer.SerializeToNode(generated)!.AsObject();
        var definition = JsonSerializer.SerializeToElement(layout["draftArguments"]!["definition"]);
        if (fields["robotInput"].ValueKind != JsonValueKind.Undefined)
        {
            var tree = KinematicTree.ForPreview(definition, out var xml);
            OsdTools.ValidateAutonomousRobotInput(tree, xml, fields["robotInput"]);
            layout["robotInput"] = JsonNode.Parse(fields["robotInput"].GetRawText());
        }

        if (fields["controllerProfile"].ValueKind != JsonValueKind.Undefined)
        {
            var controllerProfile = KinematicTree.Fields(fields["controllerProfile"], "specification.controllerProfile",
                "controller", "mapping");
            string controller = KinematicTree.ReadText(controllerProfile["controller"], "controllerProfile.controller");
            var inputMapping = controllerProfile["mapping"];
            if (inputMapping.ValueKind != JsonValueKind.Array || inputMapping.GetArrayLength() is < 1 or > 32)
                throw new McpException("ROBOT_SPEC_INVALID: expected 1 to 32 controller axis mappings");
            foreach (var axis in inputMapping.EnumerateArray())
                _ = KinematicTree.Fields(axis, "controllerProfile.mapping", "address", "command", "scale", "offset",
                    "couplings", "period", "principalMin");
            RobotControllerTools.AxisMapping[] mapping;
            try { mapping = inputMapping.Deserialize<RobotControllerTools.AxisMapping[]>(JsonSerializerOptions.Web)!; }
            catch (JsonException ex) { throw new McpException("ROBOT_SPEC_INVALID: " + ex.Message); }
            _ = RobotControllerTools.ValidateMapping(definition, controller, mapping);
            layout["controllerArguments"] = JsonNode.Parse(fields["controllerProfile"].GetRawText());
        }

        var exchange = JsonNode.Parse(specification.GetRawText())!.AsObject();
        exchange["format"] = format;
        exchange["version"] = 1;
        layout["specification"] = exchange;
        layout["requestedClass"] = robotClass;
        layout["outputFormat"] = "explicitTree";
        layout["nativeGenericRobotSpec"] = false;
        return layout;
    }

    private static object CreateSerial(string name, string robotClass, Dictionary<string, JsonElement> fields)
    {
        int expected = robotClass switch
        {
            "Robot4Axes" => 4,
            "Robot5Axes" => 5,
            _ => throw new McpException("ROBOT_SPEC_INVALID: explicitTree expects Robot4Axes or Robot5Axes")
        };
        var joints = fields["joints"];
        if (joints.ValueKind != JsonValueKind.Array || joints.GetArrayLength() != expected)
            throw new McpException($"ROBOT_SPEC_INVALID: {robotClass} expects {expected} joints");

        var mapped = new List<Dictionary<string, JsonElement>>(expected);
        foreach (var value in joints.EnumerateArray())
        {
            var joint = KinematicTree.Fields(value, "joint", "axis", "kind", "min", "max", "home", "designTime", "limits",
                "address", "image", "drive", "control", "channel", "increment", "hasBrake", "scale",
                "parameterId", "priority", "order", "rapidFeed", "supportShortestPathRotation");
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
        return KinematicRobotLayout.Generate(name, JsonSerializer.SerializeToElement(setup), "Internal");
    }
}
