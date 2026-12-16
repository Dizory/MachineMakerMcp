using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string AutonomousPrefix = "Autonomous/";
    private const string AutonomousSettingsSchema = "mm.autonomous-settings-profile/1";
    private static readonly JsonSerializerOptions AutonomousJson = JsonSerializerOptions.Web;

    private static bool IsAutonomous(string id) => id.StartsWith(AutonomousPrefix, StringComparison.Ordinal);

    private static object InspectAutonomous(string selection, string? name, JsonElement? setup,
        JsonElement? properties, JsonElement? parentProfile)
    {
        string id = selection[AutonomousPrefix.Length..];
        bool mill = id == "AbstractMillMachine" || IsMillingLayout(id);
        bool wire = id == "AbstractWireEDMMachine";
        bool swiss = id == "SwissLathe2ChannelTemplate";
        bool lathe = KinematicLatheLayouts.Ids.Contains(id, StringComparer.Ordinal);
        bool robot = id == "AbstractArticulatedRobot" || IsRobotLayout(id) ||
            RobotTcpWorker.ProfileIds.Contains(id, StringComparer.Ordinal);
        if (!mill && !wire && !swiss && !robot && !lathe)
            throw new McpException("KINEMATIC_STANDARD_ID");

        string family = robot ? "Robot" : mill ? "Milling" : wire ? "WireEDM" : lathe ? "MillTurn" : "Swiss";
        // These are authored defaults for the autonomous contracts. They carry
        // through a derived profile unless the caller overrides the same leaf.
        var defaults = JsonNode.Parse(family switch
        {
            "Robot" => """{"arcs":{"enabled":false},"toolFrame":{"format":"Quaternion"}}""",
            "Swiss" => """{"assembly":{"reordering":"SwissLathe"},"toolFrame":{"format":"NormalVector"}}""",
            "WireEDM" => """{"toolFrame":{"format":"NormalVector"}}""",
            _ => """{"toolFrame":{"format":"NormalVector"},"localCS":{"degrees":true}}"""
        })!.AsObject();
        JsonObject? definition = parentProfile is { } saved && IsTemplateProfile(saved)
            ? ReadTemplateProfile(saved, selection, family)
            : null;
        var inherited = defaults;
        if (definition != null)
        {
            if (definition["machineSettings"] is not JsonObject savedSettings)
                throw new McpException("Expected machineSettings in the autonomous template profile.");
            inherited = new JsonObject();
            MergeSettings(inherited, JsonSerializer.SerializeToElement(savedSettings));
        }
        else if (parentProfile.HasValue)
        {
            inherited = ReadSettingsProfile(parentProfile.Value, selection);
        }
        var resolved = inherited.DeepClone().AsObject();
        if (properties.HasValue) MergeSettings(resolved, properties.Value);
        string? profile = robot && id != "AbstractArticulatedRobot" ? id : null;

        JsonElement? robotInput = null;
        if (definition != null)
        {
            if (setup.HasValue) ApplyTemplateOverlay(definition, setup.Value);
            if (name != null) definition["name"] = name;
        }
        else if (robot && setup.HasValue)
        {
            var generated = JsonSerializer.SerializeToElement(
                KinematicRobotLayout.Generate(name ?? id, setup.Value, "Internal", profile), AutonomousJson);
            definition = JsonNode.Parse(generated.GetProperty("draftArguments").GetProperty("definition").GetRawText())!.AsObject();
            robotInput = generated.GetProperty("robotInput");
        }
        else if (lathe)
        {
            var generated = JsonSerializer.SerializeToElement(KinematicLatheLayouts.Generate(id, setup), AutonomousJson);
            definition = JsonNode.Parse(generated.GetProperty("definition").GetRawText())!.AsObject();
            if (name != null) definition["name"] = name;
        }
        else if (mill)
        {
            RejectSetup();
            string layout = id == "AbstractMillMachine" ? "MillMachine_3d_XYZ_Tool" : id;
            definition = MillingGeometryKinematics.Build(name ?? id, MillingGeometryProfile.Find(layout));
        }
        else if (wire)
        {
            RejectSetup();
            definition = AutonomousWire(name ?? id);
        }
        else if (swiss)
        {
            var generated = JsonSerializer.SerializeToElement(KinematicSplitSwiss.Generate(setup), AutonomousJson);
            definition = JsonNode.Parse(generated.GetProperty("definition").GetRawText())!.AsObject();
            if (name != null) definition["name"] = name;
        }

        string? sha256 = null;
        if (definition != null)
        {
            definition["machineSettings"] = resolved.DeepClone();
            var explicitInput = JsonSerializer.SerializeToElement(definition, AutonomousJson);
            var xml = KinematicXml.Build(KinematicTree.Parse(explicitInput), explicitInput, "Autonomous", Guid.Empty);
            sha256 = OsdTools.Hash(KinematicEditor.Bytes(xml));
        }
        else
        {
            KinematicMachineSettings.Apply(new System.Xml.Linq.XElement("Machine"),
                JsonSerializer.SerializeToElement(resolved));
        }
        return new
        {
            schema = "mm.autonomous-standard/1", id, selection, family, source = "mcpAutonomous",
            identity = "independentLayout", runtimeBaseType = "AbstractMachine", requiresInstalledDeclarations = false,
            needsMeasuredRobotSetup = robot && definition == null, robotProfile = profile, robotInput,
            inheritedProperties = inherited, effectiveProperties = resolved, definition, sha256,
            settingsProfile = new { schema = AutonomousSettingsSchema, selection, machineSettings = resolved },
            templateProfile = definition == null ? null : new { schema = AutonomousTemplateSchema, selection,
                definition = PortableDefinition(definition) },
            draftArguments = definition == null ? null : new { definition }
        };

        void RejectSetup()
        {
            if (setup.HasValue)
                throw new McpException("Use the specialized geometry generator to parameterize this machine's layout.");
        }
    }

    private static JsonObject ReadSettingsProfile(JsonElement profile, string selection)
    {
        if (profile.ValueKind != JsonValueKind.Object ||
            !profile.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String ||
            schema.GetString() != AutonomousSettingsSchema ||
            !profile.TryGetProperty("selection", out var baseSelection) || baseSelection.ValueKind != JsonValueKind.String ||
            baseSelection.GetString() != selection || !profile.TryGetProperty("machineSettings", out var settings))
            throw new McpException("Expected a settingsProfile snapshot for " + selection + ".");

        var inherited = new JsonObject();
        MergeSettings(inherited, settings);
        KinematicMachineSettings.Apply(new System.Xml.Linq.XElement("Machine"), JsonSerializer.SerializeToElement(inherited));
        return inherited;
    }

    private static void MergeSettings(JsonObject resolved, JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object)
            throw new McpException("Expected autonomous machineSettings as a JSON object.");
        foreach (var group in properties.EnumerateObject())
        {
            if (group.Name is "chucks" or "coolants" && group.Value.ValueKind == JsonValueKind.Array)
            {
                resolved[group.Name] = JsonNode.Parse(group.Value.GetRawText());
                continue;
            }
            if (group.Value.ValueKind != JsonValueKind.Object)
                throw new McpException("Expected an object for machineSettings." + group.Name);
            if (resolved[group.Name] is not JsonObject target)
            {
                target = new JsonObject();
                resolved[group.Name] = target;
            }
            foreach (var field in group.Value.EnumerateObject())
                target[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        }
    }

    private static JsonObject AutonomousWire(string name)
    {
        var nodes = new JsonArray();
        void Add(object spec) => nodes.Add(JsonSerializer.SerializeToNode(spec, AutonomousJson));
        void Axis(string address, string parent, int[] direction, int travel) =>
            Add(new { id = "Axis" + address, parent, kind = "linear", address, direction, min = -travel, max = travel });

        Add(new { id = "Base", kind = "base" });
        Axis("X", "Base", [1, 0, 0], 150);
        Axis("Y", "AxisX", [0, 1, 0], 100);
        Add(new { id = "Workpiece", parent = "AxisY", kind = "workpiece", number = 1, origin = new[] { 0, 0, 40 } });
        Add(new { id = "LowerGuide", parent = "Base", kind = "fixed" });
        Axis("U", "Base", [1, 0, 0], 25);
        Axis("V", "AxisU", [0, 1, 0], 25);
        Add(new { id = "UpperGuide", parent = "AxisV", kind = "fixed", origin = new[] { 0, 0, 150 } });
        Add(new { id = "WireHolder", parent = "UpperGuide", kind = "tool", number = 1 });
        return new JsonObject { ["name"] = name, ["group"] = "WireEDM", ["nodes"] = nodes };
    }
}
