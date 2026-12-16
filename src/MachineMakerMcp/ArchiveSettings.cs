using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    // Archive names belong to the AssemblySettings data contract. Several differ from the
    // corresponding machine scheme keys (notably origins, indexed compensation, and TCPM).
    private static readonly Dictionary<string, string> ArchiveSettingMembers = new(StringComparer.Ordinal)
    {
        ["assembly.developer"] = "AssemblyDeveloper",
        ["arcs.enabled"] = "UseArc",
        ["arcs.xy"] = "UseArcsInXYPlane",
        ["arcs.yz"] = "UseArcsInYZPlane",
        ["arcs.zx"] = "UseArcsInZXPlane",
        ["arcs.division"] = "CirclesDivision",
        ["arcs.minLengthMm"] = "MinArcLength",
        ["arcs.maxRadiusMm"] = "MaxArcRadius",
        ["arcs.spatial"] = "SpatialArcs",
        ["arcs.minDistanceMm"] = "MinDistance",
        ["arcs.reorientation"] = "ReorientationMode",
        ["interpolation.polar"] = "PolarAvailable",
        ["interpolation.cncPolar"] = "CNCSupPolar",
        ["interpolation.cylindrical"] = "CylindAvailable",
        ["interpolation.cncCylindrical"] = "CNCSupCylind",
        ["interpolation.rapidInside"] = "AllowRapidInsideCNCInterpolation",
        ["interpolation.startFromC0"] = "StartFromC0",
        ["indexed5Axis.toolTip"] = "IsToolTipCompensated",
        ["indexed5Axis.workpieceZero"] = "IsWorkpieceZeroCompensated",
        ["indexed5Axis.coordinateAxes"] = "IsCoordinateAxesCompensated",
        ["tcpm.available"] = "TCPMAvailable",
        ["tcpm.defaultOn"] = "TCPMDefaultState",
        ["tcpm.disableIfOverturn"] = "DisableTCPMIfOverturn",
        ["tcpm.toolTip"] = "IsTCPMToolTipCompensated",
        ["tcpm.workpieceZero"] = "IsTCPMWorkpieceZeroCompensated",
        ["tcpm.coordinateAxes"] = "IsTCPMCoordinateAxesCompensated",
        ["localCS.defaultState"] = "LocalCSOrigin",
        ["localCS.positioning"] = "LocalCSPositioningMode",
        ["localCS.spatial"] = "IsSpatial",
        ["localCS.sequence"] = "RotationSequence",
        ["localCS.movableAxes"] = "RotationsAroundMovableAxes",
        ["localCS.degrees"] = "AnglesInDegrees",
        ["localCS.moveWithTable"] = "MoveAutoLCSWithTable",
        ["localCS.rotationLaw"] = "AutoLCSRotationLaw",
        ["localCS.turningLaw"] = "TurnAutoLCSRotationLaw",
        ["localCS.rotatableWCS"] = "RotatableWorkpieceCS",
        ["origins.prefix"] = "OPPrefix",
        ["origins.first"] = "OPInitialNum",
        ["origins.step"] = "OPIncStep",
        ["origins.newForPart"] = "OPCreateNewOriginForPart",
        ["robot.moveWcsWithBase"] = "MoveWCSWithRobotBase",
        ["robot.redundantAxis"] = "RedundantAxis",
        ["robot.swapToolAndWorkpieceFrames"] = "SwapToolAndWorkpieceFrames",
        ["simulation.toolChange"] = "SimulateToolChange",
        ["simulation.revolutionBodies"] = "RevBodySim",
        ["simulation.resolution"] = "SimulationResolution"
    };

    private static readonly (string Key, string Member)[] ArchiveCouplings =
    [
        ("parallelJoints23", "IsFanucParallelJoints23"),
        ("connectedJoints34", "IsConnected34Joints"),
        ("connectedJoints46", "IsConnected46Joints"),
        ("connectedJoints56", "IsConnected56Joints")
    ];

    private static string[] ApplyArchiveSettings(XElement root, JsonElement definition, string[] schemeOnly)
    {
        var remaining = schemeOnly.Where(path => path is not ("floorCS" or "machineSettings" or "assembly")).ToList();
        var settings = root.Element(AssemblyNs + "AssemblySettings")!;
        bool settingsChanged = false;
        if (definition.TryGetProperty("assembly", out var assembly))
        {
            foreach (var (key, member) in ArchiveCouplings)
                if (assembly.TryGetProperty(key, out var value))
                    settings.SetElementValue(SettingsNs + member, value.GetBoolean());
            settingsChanged = true;
        }
        if (definition.TryGetProperty("machineSettings", out var input))
        {
            settingsChanged = true;
            var robot = input.TryGetProperty("robot", out var robotGroup) ? robotGroup : default;
            bool hasWcsAxis = robot.ValueKind == JsonValueKind.Object && robot.TryGetProperty("wcsAxis", out _);
            bool mappedWcs = false;
            if (hasWcsAxis)
            {
                string axis = robot.GetProperty("wcsAxis").GetString()!;
                // A scheme uses a node ID. The project configuration points to the node's GUID.
                var mechanism = root.Element(AssemblyNs + "Mechanisms")?.Elements().FirstOrDefault();
                var ids = Objects(root);
                var nodes = Child(mechanism, "Nodes")?.Elements()
                    .Select(node => Resolve(node, ids))
                    .Where(node => Child(node, "Name")?.Value == axis &&
                        Child(node, "AxisParameters") is { } axisParameters &&
                        Child(Resolve(axisParameters, ids), "Address") is not null).ToArray();
                if (nodes is [var match] && Guid.TryParse(Child(match, "GUID")?.Value, out var guid) && guid != Guid.Empty)
                {
                    settings.SetElementValue(SettingsNs + "RobotBaseAxisID", guid.ToString("D"));
                    settings.SetElementValue(SettingsNs + "MoveWCSWithRobotBase", true);
                    mappedWcs = true;
                }
            }

            foreach (var group in input.EnumerateObject())
            {
                if (group.Name == "coolants")
                {
                    ApplyArchiveCoolants(settings.Element(SettingsNs + "Coolants")!, group.Value);
                    continue;
                }
                if (group.Value.ValueKind != JsonValueKind.Object)
                {
                    remaining.Add("machineSettings." + group.Name);
                    continue;
                }
                foreach (var field in group.Value.EnumerateObject())
                {
                    string path = group.Name + "." + field.Name;
                    if (path == "robot.wcsAxis" && mappedWcs) continue;
                    if (path == "simulation.gougeToleranceMm")
                        settings.Element(SettingsNs + "GougeDetectionTolerance")!.SetElementValue(SettingsNs + "Value", field.Value.GetDouble());
                    else if (ArchiveSettingMembers.TryGetValue(path, out string? member) &&
                        !(path == "robot.moveWcsWithBase" && hasWcsAxis && !mappedWcs))
                        settings.SetElementValue(SettingsNs + member, field.Value.ValueKind == JsonValueKind.String
                            ? field.Value.GetString() : field.Value.GetRawText());
                    else remaining.Add("machineSettings." + path);
                }
            }
            if (root.Element(AssemblyNs + "Mode")?.Value == "RobotCellBuilding" &&
                input.TryGetProperty("indexed5Axis", out var compensation))
                ApplyIndexedRobotCompensation(settings, compensation);

        }

        if (settingsChanged) SortArchiveSettings(settings);

        if (definition.TryGetProperty("floorCS", out var floor))
            ApplyArchiveFloor(root, floor, remaining);
        return remaining.ToArray();
    }

    private static void ApplyIndexedRobotCompensation(XElement settings, JsonElement compensation)
    {
        bool hasWorkpiece = compensation.TryGetProperty("workpieceZero", out _);
        bool hasAxes = compensation.TryGetProperty("coordinateAxes", out _);
        // MM19's robot machine-scheme importer enables both components for
        // legacy profiles whose compensation group contains only the tool tip.
        if (!hasWorkpiece && !hasAxes && compensation.TryGetProperty("toolTip", out _))
        {
            settings.SetElementValue(SettingsNs + "IsWorkpieceZeroCompensated", true);
            settings.SetElementValue(SettingsNs + "IsCoordinateAxesCompensated", true);
        }
        else if (!hasWorkpiece && !hasAxes) return;

        settings.SetElementValue(SettingsNs + "SnapBaseToPositioner",
            (bool?)settings.Element(SettingsNs + "IsWorkpieceZeroCompensated") == true &&
            (bool?)settings.Element(SettingsNs + "IsCoordinateAxesCompensated") == true);
    }

    private static void SortArchiveSettings(XElement settings) =>
        settings.ReplaceNodes(settings.Elements().OrderBy(e => e.Name.LocalName, StringComparer.Ordinal).ToArray());

    private static void ApplyArchiveCoolants(XElement container, JsonElement coolants)
    {
        var selected = coolants.EnumerateArray().ToDictionary(tube => tube.GetProperty("number").GetInt32());
        for (int number = 1; number <= 20; number++)
        {
            bool supported = number <= 4;
            double switchTime = 1;
            string? name = null;
            if (selected.TryGetValue(number, out var tube))
            {
                if (tube.TryGetProperty("supported", out var field)) supported = field.GetBoolean();
                if (tube.TryGetProperty("switchTime", out field)) switchTime = field.GetDouble();
                if (tube.TryGetProperty("name", out field)) name = field.GetString();
            }
            container.Add(new XElement(SettingsNs + "CoolantTube", new XAttribute(References + "Id", $"coolant{number}"),
                new XElement(SettingsNs + "Number", number), new XElement(SettingsNs + "Supported", supported),
                new XElement(SettingsNs + "SwitchTime", switchTime), new XElement(SettingsNs + "TubeName",
                    name == null ? new XAttribute(Instance + "nil", true) : (object)name)));
        }
    }

    private static void ApplyArchiveFloor(XElement root, JsonElement floor, List<string> remaining)
    {
        if (floor.TryGetProperty("toolActivated", out var activated))
            root.SetElementValue(AssemblyNs + "FloorCSToolActivated", activated.GetBoolean());
        bool hasOrigin = floor.TryGetProperty("origin", out var origin);
        bool hasRotation = floor.TryGetProperty("rotation", out var rotation);
        if (!hasOrigin && !hasRotation) return;

        // The robot scheme expresses FloorCS relative to the selected robot's adjusted
        // base. The archive stores assembly coordinates and can contain several robots.
        if (root.Element(AssemblyNs + "Mode")?.Value == "RobotCellBuilding" &&
            root.Element(AssemblyNs + "Mechanisms")!.Elements().Any(e => Child(e,"RobotType") != null))
        {
            if (hasOrigin) remaining.Add("floorCS.origin");
            if (hasRotation) remaining.Add("floorCS.rotation");
            return;
        }
        var floorFrame = new KinematicNode("Floor", null, "fixed", Coordinates(origin), [0, 0, 1],
            null, 0, 0, 0, 0, "Continues", 0, 0, null)
        { Rotation = Coordinates(rotation) };
        var matrix = KinematicPoses.JointMatrix(floorFrame, 0, false);
        var floorElement = root.Element(AssemblyNs + "FloorCS")!;
        floorElement.ReplaceWith(Pose(floorElement.Name, matrix));
        if (!hasRotation) return;

        var directions = root.Element(AssemblyNs + "GizmoDirections")!;
        SetDirection("FrontDirection", 1);
        SetDirection("RightDirection", 0);
        SetDirection("UpDirection", 2);

        void SetDirection(string key, int column)
        {
            var direction = directions.Element(SettingsNs + key)!;
            direction.SetElementValue(Unity + "x", matrix[column]);
            direction.SetElementValue(Unity + "y", matrix[4 + column]);
            direction.SetElementValue(Unity + "z", matrix[8 + column]);
        }

        static double[] Coordinates(JsonElement vector) => vector.ValueKind == JsonValueKind.Undefined
            ? [0, 0, 0] : vector.EnumerateArray().Select(e => (double)e.GetSingle()).ToArray();
    }
}
