using System.Runtime.Serialization;
using System.Xml.Linq;

namespace MachineMakerMcp;

// Write-only wire contracts. No type resolution or deserialization of an input archive.
internal static partial class ArchiveGraph
{
    internal const string Prefix = "http://schemas.datacontract.org/2004/07/";
    internal static string[]? NativeChoices(XElement field) => field.Name.LocalName switch
    {
        "HolderConnectorApplicationSet.MachiningApplication" => Enum.GetNames<Use>(),
        "HolderType" => Enum.GetNames<SwissHolderType>(),
        "CurrentKinematicType" => Enum.GetNames<ScaraMotion>(),
        _ when field.Parent?.Name.LocalName == "ToolTypes" => Enum.GetNames<Use>(),
        _ => null
    };
    internal static void WritePose(Stream output, double[] frame) =>
        new DataContractSerializer(typeof(Pose)).WriteObject(output, new Pose(frame));
    internal const string Model = Prefix + "Assets.Scripts.Model";
    internal const string Mechanisms = Model + ".Mechanisms";
    private const string Connectors = Model + ".Connectors", Engine = Prefix + "UnityEngine";
    internal static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    [DataContract(Name = "Vector3", Namespace = Engine)]
    private sealed class Vector(double[] v)
    {
        [DataMember] public double x = v[0];
        [DataMember] public double y = v[1];
        [DataMember] public double z = v[2];
    }

    [DataContract(Name = "Matrix4x4", Namespace = Engine)]
    private sealed class Frame(double[] m)
    {
        [DataMember] public double m00 = m[0];
        [DataMember] public double m01 = m[1];
        [DataMember] public double m02 = m[2];
        [DataMember] public double m03 = m[3];
        [DataMember] public double m10 = m[4];
        [DataMember] public double m11 = m[5];
        [DataMember] public double m12 = m[6];
        [DataMember] public double m13 = m[7];
        [DataMember] public double m20 = m[8];
        [DataMember] public double m21 = m[9];
        [DataMember] public double m22 = m[10];
        [DataMember] public double m23 = m[11];
        [DataMember] public double m30 = m[12];
        [DataMember] public double m31 = m[13];
        [DataMember] public double m32 = m[14];
        [DataMember] public double m33 = m[15];
    }

    [DataContract(Name = "Quaternion", Namespace = Engine)]
    private sealed class Rotation
    {
        [DataMember] public double x;
        [DataMember] public double y;
        [DataMember] public double z;
        [DataMember] public double w;
        public Rotation(double[] m)
        {
            // Recover a unit quaternion, including half turns where the trace is -1.
            double[] t = [1 + m[0] - m[5] - m[10], 1 - m[0] + m[5] - m[10], 1 - m[0] - m[5] + m[10], 1 + m[0] + m[5] + m[10]];
            int p = Array.IndexOf(t, t.Max());
            double s = Math.Sqrt(t[p]) * 2;
            (x, y, z, w) = p switch
            {
                0 => (s / 4, (m[1] + m[4]) / s, (m[2] + m[8]) / s, (m[9] - m[6]) / s),
                1 => ((m[1] + m[4]) / s, s / 4, (m[6] + m[9]) / s, (m[2] - m[8]) / s),
                2 => ((m[2] + m[8]) / s, (m[6] + m[9]) / s, s / 4, (m[4] - m[1]) / s),
                _ => ((m[9] - m[6]) / s, (m[2] - m[8]) / s, (m[4] - m[1]) / s, s / 4)
            };
        }
    }

    [DataContract(Name = "Location", Namespace = Model)]
    private sealed class Pose(double[] m)
    {
        internal double[] Values { get; } = m;
        [DataMember] public Frame Matrix = new(m);
        [DataMember] public Vector Position = new([m[3], m[7], m[11]]);
        [DataMember] public Rotation Rotation = new(m);
        [DataMember] public Vector Scale = new([1, 1, 1]);
    }

    [DataContract(Name = "Color", Namespace = Engine)]
    private sealed class Tint
    {
        [DataMember] public float r = .76f;
        [DataMember] public float g = .79f;
        [DataMember] public float b = .82f;
        [DataMember] public float a = 1;
    }

    [DataContract(Name = "VisualModel", Namespace = Model + ".VisualModels", IsReference = true)]
    private sealed class Image
    {
        [DataMember] public Pose Location = new(Identity());
        [DataMember] public string FileName = "";
        [DataMember] public string CHFileName = "";
        [DataMember] public Tint SkinColor = new();
        [DataMember] public bool m_Visibility = true;
        [DataMember] public double m_Transparence = 0;
        [DataMember] public bool ClickThrough = false;
    }

    [DataContract(Name = "AxisParameters", Namespace = Model, IsReference = true)]
    private sealed class Axis(KinematicNode n, int index)
    {
        [DataMember] public int Id = index;
        [DataMember] public string Address = n.Address!;
        [DataMember] public string CustomAxisName = "";
        [DataMember] public int ClampId = n.ClampId ?? 1;
        [DataMember] public int Channel = n.Channel;
        [DataMember] public string Control = n.Control == "CNC" ? "Continues" : n.Control;
        [DataMember] public bool HasBrake = n.HasBrake;
        [DataMember] public bool SupportShortestPathRotation = n.ShortestPath ?? false;
        [DataMember] public double Scale = n.Scale;
        [DataMember] public double Increment = n.Increment ?? .001;
    }

    [DataContract(Name = "Structures.AttributeUniversalValue", Namespace = Model + ".Data")]
    private readonly struct Label(string text)
    {
        [DataMember] public readonly string Value = text;
    }

    [DataContract(Name = "NodeParameterName", Namespace = Model)]
    private enum PartKey
    {
        [EnumMember] NodeSCTypeId,
        [EnumMember] IsClonable,
        [EnumMember] IsDeltaAttachPoint,
        [EnumMember] IsVisModelNotNecessary
    }

    [DataContract(Name = "ConnectionPlaceParameterName", Namespace = Connectors)]
    private enum SocketKey { [EnumMember] ConnectorSCTypeId, [EnumMember] ExternalToolNumber }

    [DataContract(Name = "Node", Namespace = Model, IsReference = true)]
    [KnownType(typeof(SwissSocket)), KnownType(typeof(SwissToolBlock)), KnownType(typeof(SwissTool)), KnownType(typeof(SwissWorkpiece))]
    private class Part(Unit owner, KinematicNode n)
    {
        [DataMember] public Unit Owner = owner;
        [DataMember] public string GUID = Guid.NewGuid().ToString();
        [DataMember] public string Name = n.Id;
        [DataMember] public bool Enabled = true;
        [DataMember] public Axis? AxisParameters;
        [DataMember] public string LinkedAxisName = "";
        [DataMember] public Pose CloneDuplicationCenter = new(Identity());
        [DataMember] public Pose Location = new(KinematicPoses.JointMatrix(n, 0, false));
        [DataMember] public List<Socket> ConnectionPlaces = [];
        [DataMember] public Image VisualModel = new();
        [DataMember] public Dictionary<PartKey, Label> Parameters = new() { [PartKey.NodeSCTypeId] = new(n.Id) };
    }

    [DataContract(Name = "HolderConnectorApplicationSet.MachiningApplication", Namespace = Mechanisms)]
    private enum Use
    {
        [EnumMember] MillTool, [EnumMember] JetCutter, [EnumMember] Cutter6D, [EnumMember] Welder,
        [EnumMember] AdditiveTool, [EnumMember] LatheCutter, [EnumMember] Gripper,
        [EnumMember] HeatTreatment, [EnumMember] Painter, [EnumMember] Wire
    }

    [DataContract(Name = "HolderConnectorApplication", Namespace = Mechanisms, IsReference = true)]
    private sealed class Application(string id, Use[] uses)
    {
        [DataMember] public string Id = id;
        [DataMember] public string Caption = id;
        [DataMember] public Use[] ToolTypes = uses;
    }

    [DataContract(Name = "ConnectionPlace", Namespace = Connectors, IsReference = true)]
    private sealed class Socket(Part part, string caption)
    {
        [DataMember] public string GUID = Guid.NewGuid().ToString();
        [DataMember] public string Caption = caption;
        [DataMember] public Part Owner = part;
        [DataMember] public Pose Location = new(Identity());
        [DataMember] public Joint? Connection;
        [DataMember] public Application? ConnectorApplication;
        [DataMember] public Dictionary<SocketKey, Label> Parameters = [];
    }

    [DataContract(Name = "Connection", Namespace = Connectors, IsReference = true)]
    [KnownType(typeof(Slide)), KnownType(typeof(Turn)), KnownType(typeof(Rigid))]
    private abstract class Joint(Socket parent, Socket child)
    {
        [DataMember] public Socket Parent = parent;
        [DataMember] public Socket Child = child;
    }

    [DataContract(Name = "MovableConnection", Namespace = Connectors, IsReference = true)]
    private abstract class Movement(Socket a, Socket b, KinematicNode n) : Joint(a, b)
    {
        [DataMember] public Vector Direction = new(n.Direction);
        [DataMember] public bool HasEngine = true;
        [DataMember] public float Min = (float)n.Min;
        [DataMember] public float Max = (float)n.Max;
        [DataMember] public float Home = (float)n.Home;
        [DataMember] public float DesignTimeValue = (float)n.Design;
        [DataMember] public bool IsLimitsEnabled = !n.Unlimited;
        [DataMember] public bool IsInverted = false;
    }

    [DataContract(Name = "LinearConnection", Namespace = Connectors, IsReference = true)]
    private sealed class Slide(Socket a, Socket b, KinematicNode n) : Movement(a, b, n);
    [DataContract(Name = "RotaryConnection", Namespace = Connectors, IsReference = true)]
    private sealed class Turn(Socket a, Socket b, KinematicNode n) : Movement(a, b, n);
    [DataContract(Name = "FixedConnection", Namespace = Connectors, IsReference = true)]
    private sealed class Rigid(Socket a, Socket b) : Joint(a, b);

    [DataContract(Name = "ImportedFilesData", Namespace = Mechanisms)]
    private sealed class Import
    {
        [DataMember] public Frame SavedMatrix = new(Identity());
        [DataMember] public bool NeedCopyCADFilesToSchemeDir = false;
    }

    [DataContract(Name = "Mechanism", Namespace = Mechanisms, IsReference = true)]
    [KnownType(typeof(Mill)), KnownType(typeof(Lathe)), KnownType(typeof(Body)), KnownType(typeof(Arm))]
    [KnownType(typeof(Swiss))]
    private abstract class Unit
    {
        [DataMember] public int Id = 1;
        [DataMember] public int Version = 0;
        [DataMember] public string GUID = Guid.NewGuid().ToString();
        [DataMember] public string Caption = "";
        [DataMember] public string Brand = "";
        [DataMember] public List<Part> Nodes = [];
        [DataMember] public Dictionary<Part, Vector> JointsDirections = [];
        [DataMember] public bool IsVisible = true;
        [DataMember] public bool NeedCalculateInitPosition = true;
        [DataMember] public Import ImportedFilesDataObject = new();
        [DataMember] public Socket IncomingBaseConnectionPlace = null!;
        [DataMember] public List<string> AdditionalData = [];
        [DataMember] public List<string> Parameters = [];
        [DataMember] public List<string> ToolWorkpieceSocketsData = [];
        [DataMember] public Dictionary<Part, List<Part>> m_ClonedNodes = [];
    }
    [DataContract(Name = "AbstractMachine", Namespace = Mechanisms, IsReference = true)]
    private abstract class Machine : Unit
    {
        [DataMember] public List<Socket> Connectors = [];
    }
    [DataContract(Name = "MillingMachine", Namespace = Mechanisms, IsReference = true)]
    private sealed class Mill : Machine;
    [DataContract(Name = "LatheMillingMachine", Namespace = Mechanisms, IsReference = true)]
    private sealed class Lathe : Machine;
    [DataContract(Name = "FixedObject", Namespace = Mechanisms, IsReference = true)]
    private sealed class Body : Unit;

    [DataContract(Name = "Robot", Namespace = Mechanisms, IsReference = true)]
    private abstract class Robot : Unit
    {
        [DataMember] public string RobotType = "Generic";
        [DataMember] public string RobotTemplateName = "";
        [DataMember] public string Name = "";
        [DataMember] public Vector AditionalToolTransform = new([0, 0, 0]);
    }

    [DataContract(Name = "Robot6Axes", Namespace = Mechanisms, IsReference = true)]
    private class Arm : Robot
    {
        [DataMember] public Part Joint1 { get => Nodes[1]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint2 { get => Nodes[2]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint3 { get => Nodes[3]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint4 { get => Nodes[4]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint5 { get => Nodes[5]; set => throw new NotSupportedException(); }
        [DataMember] public Part Joint6 { get => Nodes[6]; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA1 { get => Joint1.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA2 { get => Joint2.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA3 { get => Joint3.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA4 { get => Joint4.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA5 { get => Joint5.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
        [DataMember] public Joint ConnectionA6 { get => Joint6.ConnectionPlaces[0].Connection!; set => throw new NotSupportedException(); }
    }
}
