using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const string AutonomousPrefix = "Autonomous/";
    private const string TwoAxisWireId = "WireEDM/XY";
    private const string AutonomousSettingsSchema = "mm.autonomous-settings-profile/1";
    private static readonly JsonSerializerOptions AutonomousJson = JsonSerializerOptions.Web;

    private static bool IsAutonomous(string id) => id.StartsWith(AutonomousPrefix, StringComparison.Ordinal);

    private static object InspectAutonomous(string selection, string? name, JsonElement? setup,
        JsonElement? properties, JsonElement? parentProfile, JsonElement? commands)
    {
        string id = selection[AutonomousPrefix.Length..];
        bool generic = id == "AbstractMachine";
        bool explicitSwiss = IsExplicitSwiss(id);
        bool configuredSwiss = id == ConfiguredSwissId;
        bool multiToolMill = id == MultiToolMillId;
        bool mill = id == "AbstractMillMachine" || multiToolMill || IsMillingLayout(id);
        bool wire = id is "AbstractWireEDMMachine" or TwoAxisWireId;
        bool swiss = id == "SwissLathe2ChannelTemplate";
        bool lathe = KinematicLatheLayouts.Ids.Contains(id, StringComparer.Ordinal);
        bool robot = id == "AbstractArticulatedRobot" || IsRobotLayout(id) ||
            RobotTcpWorker.ProfileIds.Contains(id, StringComparer.Ordinal);
        if (!generic && !explicitSwiss && !configuredSwiss && !mill && !wire && !swiss && !robot && !lathe)
            throw new McpException("KINEMATIC_STANDARD_ID");

        string family = robot ? "Robot" : mill ? "Milling" : wire ? "WireEDM" : lathe ? "MillTurn" : generic ? "Generic" : "Swiss";
        // These are authored defaults for the autonomous contracts. They carry
        // through a derived profile unless the caller overrides the same leaf.
        var defaults = JsonNode.Parse(family switch
        {
            "Robot" => """{"arcs":{"enabled":false},"toolFrame":{"format":"Quaternion"}}""",
            "Swiss" => """{"assembly":{"reordering":"SwissLathe"},"toolFrame":{"format":"NormalVector"}}""",
            "WireEDM" => """{"toolFrame":{"format":"NormalVector"}}""",
            _ => """{"toolFrame":{"format":"NormalVector"},"localCS":{"degrees":true}}"""
        })!.AsObject();
        JsonElement? robotInput = null;
        JsonObject? definition = parentProfile is { } saved && (IsTemplateProfile(saved) || IsTemplateHierarchy(saved))
            ? ReadTemplateProfile(saved, selection, family, out robotInput)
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
        JsonObject? geometryArguments = null;

        if (definition != null)
        {
            if (setup.HasValue) ApplyTemplateOverlay(definition, setup.Value);
            if (name != null) definition["name"] = name;
        }
        else if (generic)
        {
            definition = BuildGenericAutonomous(name ?? id, setup);
        }
        else if (explicitSwiss)
        {
            definition = BuildExplicitSwiss(id[AutonomousSwissPrefix.Length..], name ?? id);
            if (setup.HasValue) ApplyTemplateOverlay(definition, setup.Value);
        }
        else if (configuredSwiss)
        {
            definition = BuildConfiguredSwiss(name ?? id, setup);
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
        else if (multiToolMill)
        {
            if (setup.HasValue) definition = BuildMultiToolMill(name ?? "Multi Tool Template", setup.Value, out geometryArguments);
        }
        else if (mill)
        {
            string layout = id == "AbstractMillMachine" ? "MillMachine_3d_XYZ_Tool" : id;
            definition = MillingGeometryKinematics.Build(name ?? id, MillingGeometryProfile.Find(layout));
            if (setup.HasValue) ApplyTemplateOverlay(definition, setup.Value);
        }
        else if (wire)
        {
            definition = AutonomousWire(name ?? id, taperAxes: id != TwoAxisWireId);
            if (setup.HasValue) ApplyTemplateOverlay(definition, setup.Value);
        }
        else if (swiss)
        {
            var generated = JsonSerializer.SerializeToElement(KinematicSplitSwiss.Generate(setup), AutonomousJson);
            definition = JsonNode.Parse(generated.GetProperty("definition").GetRawText())!.AsObject();
            if (name != null) definition["name"] = name;
        }

        if (commands.HasValue)
        {
            if (definition == null)
                throw new McpException("robotInput requires a measured or inherited robot definition.");
            robotInput = commands.Value.ValueKind == JsonValueKind.Null ? null : commands;
        }
        string? sha256 = null;
        string? templateProfileSha256 = null;
        JsonObject? portable = null;
        if (definition != null)
        {
            definition["machineSettings"] = resolved.DeepClone();
            if (geometryArguments != null) geometryArguments["definition"]!["machineSettings"] = resolved.DeepClone();
            var explicitInput = JsonSerializer.SerializeToElement(definition, AutonomousJson);
            var tree = KinematicTree.Parse(explicitInput);
            var xml = KinematicXml.Build(tree, explicitInput, "Autonomous", Guid.Empty);
            OsdTools.ValidateAutonomousRobotInput(tree, xml, robotInput);
            sha256 = OsdTools.Hash(KinematicEditor.Bytes(xml));
            portable = PortableDefinition(definition);
            templateProfileSha256 = sha256;
            if (tree.Nodes.Any(node => node.Image != null))
            {
                var portableInput = JsonSerializer.SerializeToElement(portable, AutonomousJson);
                var portableXml = KinematicXml.Build(KinematicTree.Parse(portableInput), portableInput, "Autonomous", Guid.Empty);
                templateProfileSha256 = OsdTools.Hash(KinematicEditor.Bytes(portableXml));
            }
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
            multiToolMillingSetup = multiToolMill ? MultiToolMillSetup() : null,
            geometryArguments,
            needsMeasuredRobotSetup = robot && definition == null, robotProfile = profile, robotInput,
            inheritedProperties = inherited, effectiveProperties = resolved, definition, sha256,
            settingsProfile = new { schema = AutonomousSettingsSchema, selection, machineSettings = resolved },
            templateProfileSha256,
            templateProfile = portable == null ? null : new { schema = AutonomousTemplateSchema, selection, definition = portable, robotInput },
            draftArguments = definition == null ? null : new { definition }
        };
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

    private static JsonObject AutonomousWire(string name, bool taperAxes)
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
        if (taperAxes)
        {
            Axis("U", "Base", [1, 0, 0], 25);
            Axis("V", "AxisU", [0, 1, 0], 25);
        }
        Add(new { id = "UpperGuide", parent = taperAxes ? "AxisV" : "Base", kind = "fixed", origin = new[] { 0, 0, 150 } });
        Add(new { id = "WireHolder", parent = "UpperGuide", kind = "tool", number = 1 });
        return new JsonObject { ["name"] = name, ["group"] = "WireEDM", ["nodes"] = nodes };
    }
}
