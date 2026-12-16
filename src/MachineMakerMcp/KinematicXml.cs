using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

// The authoring frame has no rotation at design. SprutCAM rotates a joint around its
// local Z. Carry the change of basis into the next joint AND the local OSD, once.
internal static class KinematicXml
{
    internal static string Group(KinematicTree tree) => tree.Group is "Milling" or "Robot" or "WireEDM" ? tree.Group : "LatheMilling";

    internal static double[] Basis(KinematicNode node)
    {
        if (node.Kind != "rotary") return [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
        var d = node.Direction;
        // Choose a stable horizontal X for a tilt around Y, including a vertical spindle.
        double length = double.Hypot(d[0], d[2]);
        double x = length == 0 ? 1 : d[2] / length;
        double z = length == 0 ? 0 : -d[0] / length;
        return [x, d[1]*z, d[0], 0,
                0, d[2]*x-d[0]*z, d[1], 0,
                z, -d[1]*x, d[2], 0,
                0, 0, 0, 1];
    }

    internal static double[] InverseBasis(KinematicNode node)
    {
        var b = Basis(node);
        return [b[0],b[4],b[8],0, b[1],b[5],b[9],0, b[2],b[6],b[10],0, 0,0,0,1];
    }

    private static XElement Value(string name, object value) => new(name, new XAttribute("DefaultValue", value));
    private static XElement Item(string id, string type) =>
        new("SCType", new XAttribute("ID", id), new XAttribute("Type", type), new XAttribute("Caption", id));

    private static void Frame(XElement element, KinematicNode node, double[] parentInverse)
    {
        var frame = node.Kind == "rotary" ? Basis(node) : KinematicPoses.Orientation(node);
        for (int i = 0; i < 3; i++) frame[4*i+3] = node.Origin[i];
        var m = KinematicPoses.Multiply(parentInverse, frame);
        // Fixed XYZ, R = Rz * Ry * Rx. At gimbal lock fix Z = 0.
        double cosY = Math.Sqrt(m[0]*m[0] + m[4]*m[4]);
        double rx = cosY > 1e-12 ? Math.Atan2(m[9], m[10]) : Math.Atan2(-m[6], m[5]);
        double ry = Math.Atan2(-m[8], cosY);
        double rz = cosY > 1e-12 ? Math.Atan2(m[4], m[0]) : 0;
        var matrix = new XElement("Matrix");
        int index = 0;
        void Add(string type, double value, string? expression = null)
        {
            if (value != 0 || expression != null) matrix.Add(new XElement("SCType", new XAttribute("ID", "T" + ++index),
                new XAttribute("Type", type), new XAttribute("DefaultValue", (object?)expression ?? value)));
        }
        Add("TRotateX", rx * (180 / Math.PI));
        Add("TRotateY", ry * (180 / Math.PI));
        Add("TRotateZ", rz * (180 / Math.PI));
        Add("TTranslateX", m[3], node.OriginExpressions?[0]);
        Add("TTranslateY", m[7], node.OriginExpressions?[1]);
        Add("TTranslateZ", m[11], node.OriginExpressions?[2]);
        // Literal translations and their parametric counterparts commute.
        // Parametric frames use the author's basis, including under a tilted rotary.
        if (node.OriginExpressions != null && node.OriginOffset is { } offset)
            for (int i = 0; i < 3; i++)
                if (node.OriginExpressions[i] != null)
                    Add("TTranslate" + "XYZ"[i], offset[i]);
        if (matrix.HasElements) element.Add(matrix);
    }

    internal static XDocument Build(KinematicTree tree, JsonElement definition, string id, Guid guid, bool previewOnly = false,
        IDictionary<string, KinematicHarmonicApproximation>? approximations = null)
    {
        if (!previewOnly) tree = KinematicDriveExport.Expand(tree, approximations);
        var schema = new XElement("Schema");
        var machine = Item(id, "AbstractMachine");
        machine.SetAttributeValue("Caption", tree.Name);
        machine.SetAttributeValue("Enabled", "True");
        var state = new XElement("MachineStateParameters");
        machine.Add(schema, Value("GUID", guid.ToString("B")), Value("Name", tree.Name),
            Value("Group", Group(tree)), state);
        void Metadata(string key, string value) => schema.Add(new XElement("SCType",
            new XAttribute("ID", key), new XAttribute("Type", "String"),
            new XAttribute("DefaultValue", value), new XAttribute("Enabled", "False")));
        Metadata("MechanismFamily", "CNCMachine");
        // The editor also uses this field as the prefix for the saved OSD filenames.
        var label = new string(tree.Name.Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_')
            .Take(48).ToArray()).Trim();
        Metadata("MechanismBrand", label.Length == 0 ? id : label);
        // Plain AbstractMachine, as in multichannel CAM schemas. Forcing the editor's
        // LatheMillingMachine here makes the v19 loader reuse holder #1 for holder #2.
        if (tree.Group == "Milling") Metadata("MechanismType", "MillingMachine");
        Metadata("MechanismGuid", guid.ToString("D"));
        var elements = new Dictionary<string, XElement>();
        var byId = tree.Nodes.ToDictionary(n => n.Id);
        var driveRoots = tree.Nodes.Where(n => n.Drive != null).Select(n => n.Drive!.RootId).ToHashSet();
        int order = 0;
        foreach (var node in tree.Nodes)
        {
            var current = schema;
            if (node.Parent is { } parentId)
            {
                var parent = elements[parentId];
                var parentInverse = InverseBasis(byId[parentId]);
                // Keep parametric offsets in the author's frame, even when the XML
                // parent rotates around its local Z instead of the authored axis.
                if (node.OriginExpressions != null && byId[parentId] is { Kind: "rotary", Direction: not [0, 0, 1] })
                {
                    var adapter = Item(node.Id + "OriginFrame", "TMachineNode");
                    var neutral = node with { Kind = "fixed", Origin = [0,0,0], Rotation = [0,0,0], OriginExpressions = null };
                    Frame(adapter, neutral, parentInverse);
                    parent.Add(adapter);
                    parent = adapter;
                    parentInverse = InverseBasis(neutral);
                }
                current = Item(node.Id, node.Kind switch
                {
                    "tool" => node.HolderClass,
                    "workpiece" => "TWorkpieceHolderNode",
                    _ => "TMachineAxis"
                });
                if (node.MultiToolBlock) current.SetAttributeValue("IsMultiToolBlockNode", "True");
                if (node.ToolBlock) current.SetAttributeValue("IsToolBlockNode", "True");
                if (node.Kind == "workpiece")
                {
                    string? positionerTable = tree.Equipment.PositionerTable(node.Id);
                    var wrapper = Item(positionerTable == null ? node.Id + "WorkpieceWrapper" : "ConnectorBlock" + node.Id, "TMachineNode");
                    if (positionerTable != null)
                    {
                        var face = byId[parentId];
                        var frame = KinematicPoses.Orientation(face);
                        for (int i = 0; i < 3; i++) frame[4 * i + 3] = face.Origin[i];
                        parent = elements[positionerTable];
                        parentInverse = KinematicPoses.Multiply(InverseBasis(byId[positionerTable]), frame);
                    }
                    Frame(wrapper, node, parentInverse);
                    parent.Add(wrapper);
                    wrapper.Add(current);
                }
                else
                {
                    Frame(current, node, parentInverse);
                    parent.Add(current);
                }
            }
            elements.Add(node.Id, current);
            if (node.Kind is "linear" or "rotary")
            {
                string type = node.Kind == "linear" ? "Linear" : "Rotary";
                string parameter = node.ParameterId ?? node.Id + "Pos";
                current.Add(Value("Channel", node.Channel), Value("AxisType", type),
                    Value("ParameterName", parameter), Value("Scale", node.XmlScale));
                if (node.RapidFeed is { } feed) current.Add(Value("RapidFeed", feed));
                if (node.Kind == "linear")
                    current.Add(new XElement("Direction", Value("X", node.Direction[0]),
                        Value("Y", node.Direction[1]), Value("Z", node.Direction[2])));
                if (node.Drive == null)
                {
                    var axis = Item(parameter, "TMachineStateParameter");
                    axis.Add(Value("Address", node.Address!));
                    if (!node.Unlimited) axis.Add(Value("Min", node.Min), Value("Max", node.Max));
                    var group = Value("Group", node.ClampId.HasValue ? "Other" : type + "Axis");
                    if (node.ClampId is { } clampId)
                    {
                        group.SetAttributeValue("IsClamp", "True");
                        group.SetAttributeValue("DefaultClampID", clampId);
                    }
                    axis.Add(Value("InitialValue", node.Home), Value("DesignTimeValue", node.Design),
                        group, Value("Priority", node.Priority), Value("Order", node.Order ?? order + 1));
                    order++;
                    bool? shortestPath = node.Kind == "rotary" && driveRoots.Contains(node.Id) ? false : node.ShortestPath;
                    if (shortestPath is { } shortest) axis.Add(Value("SupportShortestPathRotation", shortest.ToString()));
                    if (node.Control != "CNC") axis.Add(Value("AxisControl", node.Control));
                    if (node.Increment.HasValue) axis.Add(Value("Incr", node.Increment.Value));
                    if (node.HasBrake) axis.Add(Value("HasBrake", "True"));
                    state.Add(axis);
                }
            }
            if (node.Kind is "tool" or "workpiece")
            {
                if (node.SpindleAxis != null) current.Add(Value("SpindleParamID",
                    byId[node.SpindleAxis].ParameterId ?? node.SpindleAxis + "Pos"));
                if (node.ToolAxis != null) current.Add(Value("ToolAxisID", node.ToolAxis == "Base" ? "Schema" : node.ToolAxis));
                if (node.ToolAxisValue is { } index) current.Add(Value("ToolAxisValue", index));
                foreach (var (key, reference) in node.FeedAxes)
                    current.Add(Value(char.ToUpperInvariant(key[0]) + "AxisID", reference));
                if (node.InverseRotation is { } inverse) current.Add(Value("InverseRotationDirection", inverse.ToString()));
                if (node.DefaultClampId is { } clamp) current.Add(Value("DefaultClampID", clamp));
                if (node.HolderType != null) current.Add(Value("HolderType", node.HolderType));
                if (node.Kind == "tool")
                {
                    // N belongs to the Swiss template. Generic workpiece holders have
                    // neither field; their channel is specified by the submachine.
                    if (node.Number > 0) current.Add(Value("ToolNumber", node.Number));
                    if (node.HolderClass != "TLatheCutterHolder" || node.ExplicitChannel)
                        current.Add(Value("Channel", node.Channel));
                    string tools = node.ToolType ?? tree.Group switch
                    {
                        "Milling" => "MillTool", "Turning" => "LatheCutter", _ => "Both"
                    };
                    if (node.Applications != null) KinematicApplications.Write(current, node.Applications);
                    else if (tree.Group == "WireEDM" && node.HolderClass == "TToolHolderNode" && node.ToolType == null)
                        KinematicApplications.Write(current, ["Wire"]);
                    else if (node.HolderClass == "TToolHolderNode") current.Add(new XElement("SupportedToolTypes",
                        Value("MillTool", (tools != "LatheCutter").ToString()),
                        Value("LatheCutter", (tools != "MillTool").ToString())));
                }
            }
            if (node.Image != null)
                current.Add(Value("ImageFile", $@"Images\{node.Id}.osd"),
                    new XElement("VisualProperties", new XAttribute("Use3DModelColors", "True"), Value("Visible", "True")));
            if (node.VisibleWithTool is { } visibleWith) KinematicApplications.Link(current, visibleWith);
        }
        KinematicDimensions.Append(machine, tree.Dimensions);
        KinematicSubmachines.Append(machine, tree, definition);
        KinematicCollisions.Apply(machine, definition, tree);
        tree.Equipment.Apply(elements, guid);
        if (definition.TryGetProperty("latheConnectors", out var connectors)) KinematicLatheConnectors.Apply(machine, connectors, allowSelector: true);
        if (definition.TryGetProperty("drawingDimensions", out var drawing)) KinematicDrawing.Apply(schema, drawing);
        if (definition.TryGetProperty("visual", out var visual)) KinematicVisual.Apply(machine, visual);
        if (definition.TryGetProperty("floorCS", out var floor)) KinematicFloor.Apply(machine, floor);
        if (definition.TryGetProperty("assembly", out var assembly)) KinematicAssembly.Apply(machine, assembly);
        if (definition.TryGetProperty("machineSettings", out var settings)) KinematicMachineSettings.Apply(machine, settings);
        if (definition.TryGetProperty("toolChange", out var change))
            KinematicSettings.ToolChange(machine, change, tree);
        var doc = new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));
        if (definition.TryGetProperty("leads", out var leads)) KinematicLeads.Apply(machine, leads);
        return doc;
    }
}
