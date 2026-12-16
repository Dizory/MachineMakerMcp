using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using static MachineMakerMcp.KinematicSettings;

namespace MachineMakerMcp;

// Author overrides of the installed two-channel class. Its inherited branches, selectors,
// spindle roles and submachines must not be re-declared as generic TMachineAxis nodes.
internal static class KinematicSwiss
{
    private static readonly string[] AxisRoles = ["X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B"];
    private static readonly Dictionary<string, int> Groups = new()
    {
        ["LatheTools"] = 9, ["ODDriveTools"] = 9, ["AxialTools"] = 9, ["CounterTools"] = 9, ["SubTools"] = 5
    };

    internal static KinematicPlan Build(JsonElement definition, string id, Guid guid)
        => Build(definition, id, guid, out _);

    internal static KinematicPlan Build(JsonElement definition, string id, Guid guid, out KinematicTree tree)
    {
        var fields = KinematicTree.Fields(definition, "definition", "name", "swiss", "images", "toolChange", "collisionPairs", "floorCS", "leads", "drawingDimensions", "visual", "machineSettings");
        string name = KinematicTree.ReadText(fields["name"], "name");
        var swiss = KinematicTree.Fields(fields["swiss"], "swiss", "maxD", "maxZ", "axes", "bCenter", "thickness", "tools", "layout");
        string layout = KinematicTree.ReadText(swiss["layout"], "swiss.layout", "A");
        if (layout is not ("A" or "B" or "C" or "D" or "JSL"))
            throw new McpException("KINEMATIC_SWISS_LAYOUT: expected A, B, C, D or JSL");
        // JSL keeps the inherited element names and mounting order, but swaps
        // the names and addresses of the two physical slides on channel 1.
        string Address(string role) => (layout, role) switch
        {
            ("JSL", "X1") => "Y1",
            ("JSL", "Y1") => "X1",
            _ => role
        };
        double[]? LayoutDirection(string role) => (layout, role) switch
        {
            ("JSL", "Y1") or ("B" or "D" or "JSL", "X2") => [1,0,0],
            ("JSL", "X1") or ("C" or "D", "Y2") => [0,1,0],
            _ => null
        };
        var axes = KinematicTree.Fields(swiss["axes"], "swiss.axes", AxisRoles);
        bool Has(string key) => axes[key].ValueKind != JsonValueKind.Undefined;
        double Positive(string key)
        {
            double value = Number(swiss[key], "swiss." + key);
            return value > 0 ? value : throw new McpException("KINEMATIC_SWISS_DIMENSION: " + key);
        }
        var state = new XElement("MachineStateParameters");
        foreach (var role in AxisRoles)
        {
            string address = Address(role);
            if (!Has(address) && address is "B" or "Y2") continue;
            var options = KinematicTree.Fields(axes[address], "swiss.axes." + address,
                "min", "max", "home", "design", "control", "increment", "hasBrake");
            double Read(string key, double? fallback = null) =>
                options[key].ValueKind == JsonValueKind.Undefined && fallback.HasValue
                    ? fallback.Value : Number(options[key], address + "." + key);
            double min = Read("min"), max = Read("max"), home = Read("home", 0);
            if (min > max || home < min || home > max)
                throw new McpException("KINEMATIC_SWISS_LIMITS: " + address);
            var axis = new XElement("Axis" + role + "Pos", Value("Address", address),
                Value("Min", min), Value("Max", max), Value("InitialValue", home), Value("DesignTimeValue", Read("design", 0)));
            if (options["control"].ValueKind != JsonValueKind.Undefined)
                axis.Add(Value("AxisControl", KinematicTree.ReadText(options["control"], address + ".control") switch
                {
                    "Manual" => "Manual", "Indexed" => "Indexed", "CNC" => "Continues",
                    _ => throw new McpException("KINEMATIC_SWISS_CONTROL: " + address)
                }));
            if (options["increment"].ValueKind != JsonValueKind.Undefined)
            {
                double step = Read("increment");
                if (step <= 0) throw new McpException("KINEMATIC_SWISS_INCREMENT: " + address);
                axis.Add(Value("Incr", step));
            }
            if (options["hasBrake"].ValueKind != JsonValueKind.Undefined)
                axis.Add(Value("HasBrake", options["hasBrake"].ValueKind switch
                {
                    JsonValueKind.True => "True", JsonValueKind.False => "False",
                    _ => throw new McpException("KINEMATIC_SWISS_BRAKE: " + address)
                }));
            state.Add(axis);
        }
        if (Has("B") != (swiss["bCenter"].ValueKind != JsonValueKind.Undefined))
            throw new McpException("KINEMATIC_SWISS_B_CENTER");
        var b = Has("B") ? Point("BAxis", swiss["bCenter"], "Center") : new XElement("BAxis");
        b.AddFirst(Value("Enabled", Has("B").ToString()));
        var dimensions = new XElement("MachineDimensions", Value("MaxD", Positive("maxD")),
            Value("MaxZ", Positive("maxZ")), b, Value("Y2Axis", Has("Y2").ToString()));
        WriteTools(dimensions, swiss["tools"], Positive("thickness"));

        var schema = new XElement("Schema",
            new XElement("AxisZ1", new XElement("AxisC1")),
            new XElement("AxisY1", new XElement("AxisX1", Has("B") ? new XElement("AxisB") : null)),
            Has("Y2") ? new XElement("AxisY2") : null,
            new XElement("AxisX2", new XElement("AxisZ2", new XElement("AxisC2"))));
        var targets = schema.DescendantsAndSelf().ToDictionary(n => n.Name.LocalName);
        foreach (var axis in schema.Descendants().ToArray())
        {
            string role = axis.Name.LocalName[4..];
            string address = Address(role);
            if (address != role) axis.SetAttributeValue("Caption", address);
            if (LayoutDirection(role) is { } direction)
                axis.AddFirst(new XElement("Direction", "XYZ".Select((key, index) => Value(key.ToString(), direction[index]))));
        }
        XElement Meta(string key, string value) => new("SCType", new XAttribute("ID", key),
            new XAttribute("Type", "String"), new XAttribute("Enabled", "False"), new XAttribute("DefaultValue", value));
        schema.AddFirst(Meta("MechanismFamily", "CNCMachine"), Meta("MechanismType", "SwissType2FBMachine"),
            Meta("MechanismGuid", guid.ToString("D")));
        var bindings = new Dictionary<string, KinematicImage>();
        if (fields["images"].ValueKind != JsonValueKind.Undefined)
        {
            var images = KinematicTree.Fields(fields["images"], "images", targets.Keys.ToArray());
            foreach (var (key, input) in images)
            {
                if (input.ValueKind == JsonValueKind.Undefined) continue;
                var image = KinematicTree.ParseImage(input, "images." + key);
                if (image.Frame != "local") throw new McpException("KINEMATIC_SWISS_LOCAL_FRAME: " + key);
                bindings.Add(key, image);
                targets[key].Add(Value("ImageFile", $@"Images\{key}.osd"),
                    new XElement("VisualProperties", new XAttribute("Use3DModelColors", "True"), Value("Visible", "True")));
            }
        }
        // The parent class otherwise supplies a non-portable Images\AxisX.osd.
        if (!bindings.ContainsKey("AxisX1")) targets["AxisX1"].Add(Value("ImageFile", ""));
        const string type = "SwissLathe2ChannelTemplate";
        var machine = new XElement("SCType", new XAttribute("ID", id), new XAttribute("Type", type),
            new XAttribute("Enabled", "True"), new XAttribute("Caption", name), Value("GUID", guid.ToString("B")),
            Value("Name", name), Value("Group", "LatheMilling"), dimensions, state, schema);
        // Never inherit a default tool-change position outside the requested stroke.
        if (fields["toolChange"].ValueKind == JsonValueKind.Undefined)
            throw new McpException("KINEMATIC_SWISS_TOOL_CHANGE_REQUIRED");
        ToolChange(machine, fields["toolChange"]);
        KinematicFloor.Apply(machine, fields["floorCS"]);
        KinematicLeads.Apply(machine, fields["leads"]);
        KinematicDrawing.Apply(schema, fields["drawingDimensions"]);
        KinematicVisual.Apply(machine, fields["visual"], targets.Values.ToArray());
        KinematicCollisions.Apply(machine, definition);
        KinematicMachineSettings.Apply(machine, fields["machineSettings"]);
        tree = new KinematicTree(name, "Swiss", targets.Values.Select(Node).ToArray()) { NativeSwiss = true };
        KinematicNode Node(XElement element)
        {
            string key = element.Name.LocalName;
            if (key == "Schema")
                return new(key, null, "base", [0,0,0], [0,0,1], null, 0,0,0,0,"CNC",0,0,bindings.GetValueOrDefault(key));
            string role = key[4..];
            string address = Address(role);
            var axis = state.Element(key + "Pos")!;
            double Read(string property) => (double)axis.Element(property)!.Attribute("DefaultValue")!;
            double[] direction = LayoutDirection(role) ?? (role switch
            {
                "X1" or "Y2" or "B" => [1,0,0],
                "Y1" or "X2" => [0,1,0],
                "Z1" or "Z2" => [0,0,-1],
                _ => [0,0,1]
            });
            double[] center = address == "B" ? "XYZ".Select(c => (double)b.Element("Center" + c)!.Attribute("DefaultValue")!).ToArray() : [0,0,0];
            string control = (string?)axis.Element("AxisControl")?.Attribute("DefaultValue") ?? "Continues";
            return new(key, element.Parent!.Name.LocalName, address is "C1" or "C2" or "B" ? "rotary" : "linear",
                center, direction, address, Read("Min"), Read("Max"), Read("InitialValue"), Read("DesignTimeValue"),
                control == "Continues" ? "CNC" : control, address.EndsWith('2') ? 1 : 0, 0, bindings.GetValueOrDefault(key))
            { Scale = address == "C2" ? -1 : 1, Priority = Array.IndexOf(AxisRoles, role) + 1 };
        }
        var doc = new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));
        return new(doc, name, "Swiss", type, "LatheMilling", targets.Count, state.Elements().Count(), bindings, new());
    }

    private static void WriteTools(XElement dimensions, JsonElement input, double thickness)
    {
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() is 0 or > 41)
            throw new McpException("KINEMATIC_SWISS_TOOLS");
        var slots = new Dictionary<(string, int), XElement>();
        foreach (var (group, count) in Groups)
        {
            var section = new XElement(group);
            if (group == "AxialTools") section.Add(Value("Thickness", thickness));
            for (int i = 1; i <= count; i++)
            {
                var slot = new XElement("Tool" + i, Value("Enabled", "False"));
                section.Add(slot);
                slots.Add((group, i), slot);
            }
            dimensions.Add(section);
        }
        foreach (var entry in input.EnumerateArray())
        {
            var f = KinematicTree.Fields(entry, "swiss.tools", "group", "slot", "number", "origin");
            var group = KinematicTree.ReadText(f["group"], "swiss.tools.group");
            int Read(string key) => f[key].ValueKind == JsonValueKind.Number &&
                f[key].TryGetInt32(out int n) && n > 0 ? n : throw new McpException("KINEMATIC_SWISS_TOOL: " + key);
            if (!slots.Remove((group, Read("slot")), out var slot))
                throw new McpException("KINEMATIC_SWISS_SLOT: " + group);
            slot.ReplaceNodes(Value("Enabled", "True"), Value("N", Read("number")),
                Point("origin", f["origin"]).Elements());
        }
    }
}
