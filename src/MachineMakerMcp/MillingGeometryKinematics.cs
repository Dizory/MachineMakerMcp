using System.Text.Json;
using System.Text.Json.Nodes;

namespace MachineMakerMcp;

internal static class MillingGeometryKinematics
{
    internal static JsonObject Build(string name, MillingGeometryProfile.Layout layout)
    {
        var nodes = new JsonArray(new JsonObject { ["id"] = "Base", ["kind"] = "base" });
        var definition = new JsonObject { ["name"] = name, ["group"] = "Milling", ["nodes"] = nodes };
        double clearance = layout.ToolClearance;
        switch (layout.Name)
        {
            case "3d_Z_Tool_YX_Workpiece":
                Linear('Z', "Base", lift: clearance);
                Tool("AxisZ");
                Linear('Y', "Base", -1);
                Linear('X', "AxisY", -1);
                Workpiece("AxisX", [100, 100, 0]);
                break;
            case "3d_XYZ_Tool":
                Linear('X', "Base", lift: clearance);
                Linear('Y', "AxisX");
                Linear('Z', "AxisY");
                Tool("AxisZ");
                Workpiece("Base");
                break;
            case "3d_YZ_Tool_X_Workpiece":
                Linear('Y', "Base", lift: clearance);
                Linear('Z', "AxisY");
                Tool("AxisZ");
                Linear('X', "Base", -1);
                Workpiece("AxisX", [100, 100, 0]);
                break;
            case "3d_Y_Tool_ZX_Workpiece":
                Linear('Y', "Base", lift: clearance);
                Tool("AxisY");
                Linear('Z', "Base", -1);
                Linear('X', "AxisZ", -1);
                Workpiece("AxisX", [0, 100, 50]);
                break;
            case "4d_ZY_Tool_XB_Workpiece":
                Linear('Z', "Base", lift: clearance);
                Linear('Y', "AxisZ");
                Tool("AxisY");
                Linear('X', "Base", -1);
                Rotary('B', "AxisX", [0, 0, -150], [-90, 0, 0]);
                Workpiece("AxisB", [0, 100, -250]);
                break;
            case "4d_XY_Tool_ZB_Workpiece":
                Linear('X', "Base", lift: clearance);
                Linear('Y', "AxisX");
                Tool("AxisY");
                Linear('Z', "Base", -1);
                Rotary('B', "AxisZ", [-250, -500, -300], [-90, 0, 0]);
                Workpiece("AxisB", [0, 0, 100]);
                break;
            case "5d_Head_Head":
                Linear('Y', "Base", lift: clearance);
                Linear('X', "AxisY");
                Linear('Z', "AxisX");
                Rotary('C', "AxisZ");
                Rotary('A', "AxisC", [0, 0, -150], [0, 90, 0]);
                Tool("AxisA", [100, 0, 0], [0, -90, 0]);
                Workpiece("Base", [-150, 0, -150]);
                break;
            case "5d_Head_Table_ZB_Tool":
                Linear('Z', "Base", lift: clearance);
                Rotary('B', "AxisZ", [0, 250, 0], [90, 0, 0], -1);
                Tool("AxisB", [0, -250, 0], [-90, 0, 0]);
                Linear('X', "Base", -1);
                Linear('Y', "AxisX", -1);
                Rotary('C', "AxisY");
                Workpiece("AxisC", [0, 0, 150]);
                break;
            case "5d_Head_Table_XZB_Tool":
                Linear('X', "Base", lift: clearance);
                Linear('Z', "AxisX");
                Rotary('B', "AxisZ", [0, -250, 0], [-45, 0, 0], -1);
                Tool("AxisB", [0, 250, 0], [45, 0, 0]);
                Linear('Y', "Base", -1);
                Rotary('C', "AxisY", rotation: [0, 0, -250]);
                Workpiece("AxisC", [0, 0, 100]);
                break;
            case "5d_Table_Table_YZ_Tool":
                Linear('Y', "Base");
                Linear('Z', "AxisY");
                Tool("AxisZ");
                Linear('X', "Base", -1);
                Rotary('B', "AxisX", [0, -200, -550], [90, 0, 0]);
                Rotary('C', "AxisB", [0, 0, -200], [-90, 0, 0]);
                Workpiece("AxisC", [0, 0, 150]);
                break;
            case "5d_Table_Table_XYZ_Tool":
                Linear('X', "Base");
                Linear('Y', "AxisX");
                Linear('Z', "AxisY");
                Tool("AxisZ");
                TableRotaries("Base");
                break;
            case "5d_Table_Table_XZ_Tool":
                Linear('X', "Base");
                Linear('Z', "AxisX");
                Tool("AxisZ");
                Linear('Y', "Base", -1);
                TableRotaries("AxisY");
                break;
            default:
                throw new InvalidDataException(MillingGeometryProfile.LayoutError);
        }

        // The workpiece holder is aligned to the tool frame at the design pose.
        // Its parent carries the fixture location and retains the rotary motion.
        var poses = DesignPoses(definition);
        var alignment = KinematicPoses.Multiply(Inverse(poses["WPNode"]), poses["Tool"]);
        nodes.OfType<JsonObject>().Single(node => (string?)node["id"] == "Workpiece")["rotation"] =
            JsonSerializer.SerializeToNode(Euler(alignment));
        return definition;

        void Linear(char address, string parent, int sign = 1, double lift = 0)
        {
            var axis = Add("Axis" + address, parent, "linear", [0, 0, lift]);
            var direction = new double[3];
            direction[address - 'X'] = sign;
            AxisFields(axis, address, direction, 500);
        }

        void Rotary(char address, string parent, double[]? origin = null, double[]? rotation = null, int scale = 1)
        {
            string id = "Axis" + address;
            if (rotation != null)
            {
                string mountId = id + "Mount";
                Add(mountId, parent, "fixed", origin, rotation);
                parent = mountId;
                origin = null;
            }
            var axis = Add(id, parent, "rotary", origin);
            AxisFields(axis, address, [0, 0, 1], 180);
            if (scale != 1) axis["scale"] = scale;
        }

        void TableRotaries(string parent)
        {
            Rotary('B', parent, [-200, 0, -550], [0, 90, 0]);
            Rotary('C', "AxisB", [0, 0, 200], [0, -90, 0]);
            Workpiece("AxisC", [0, 0, 150]);
        }

        void Tool(string parent, double[]? origin = null, double[]? rotation = null)
        {
            Add("ToolMount", parent, "fixed", origin, rotation);
            var holder = Add("Tool", "ToolMount", "tool");
            holder["holderClass"] = "TMillToolHolder";
            holder["number"] = 1;
        }

        void Workpiece(string parent, double[]? origin = null)
        {
            Add("WPNode", parent, "fixed", origin);
            Add("Workpiece", "WPNode", "workpiece")["number"] = 1;
        }

        JsonObject Add(string id, string parent, string kind, double[]? origin = null, double[]? rotation = null)
        {
            var node = new JsonObject { ["id"] = id, ["parent"] = parent, ["kind"] = kind };
            if (origin != null) node["origin"] = JsonSerializer.SerializeToNode(origin);
            if (rotation != null) node["rotation"] = JsonSerializer.SerializeToNode(rotation);
            nodes.Add(node);
            return node;
        }
    }

    internal static Dictionary<string, double[]> DesignPoses(JsonObject definition)
    {
        var tree = KinematicTree.Parse(JsonSerializer.SerializeToElement(definition));
        return KinematicPoses.Solve(tree, null).ToDictionary(pose => pose.Node.Id, pose => pose.World, StringComparer.Ordinal);
    }

    internal static double[] Inverse(double[] matrix)
    {
        double[] inverse =
        [
            matrix[0], matrix[4], matrix[8], 0,
            matrix[1], matrix[5], matrix[9], 0,
            matrix[2], matrix[6], matrix[10], 0,
            0, 0, 0, 1
        ];
        for (int i = 0; i < 12; i += 4)
            inverse[i + 3] = -(inverse[i] * matrix[3] + inverse[i + 1] * matrix[7] + inverse[i + 2] * matrix[11]);
        return inverse;
    }

    private static double[] Euler(double[] matrix)
    {
        double cosineY = double.Hypot(matrix[0], matrix[4]);
        double x = cosineY > 1e-12 ? Math.Atan2(matrix[9], matrix[10]) : Math.Atan2(-matrix[6], matrix[5]);
        double y = Math.Atan2(-matrix[8], cosineY);
        double z = cosineY > 1e-12 ? Math.Atan2(matrix[4], matrix[0]) : 0;
        return [x * 180 / Math.PI, y * 180 / Math.PI, z * 180 / Math.PI];
    }

    private static void AxisFields(JsonObject node, char address, double[] direction, double limit)
    {
        node["address"] = address.ToString();
        node["direction"] = JsonSerializer.SerializeToNode(direction);
        node["min"] = -limit;
        node["max"] = limit;
    }
}
