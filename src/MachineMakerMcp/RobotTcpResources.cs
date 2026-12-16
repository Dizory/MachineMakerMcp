namespace MachineMakerMcp;

internal static partial class RobotTcpWorker
{
    internal enum NativeRotation { Ordered, Quaternion, RotationVector, NegativeRotationVector }

    internal sealed record NativeProfile(string Template, string Brand, string Format, string[] RotationFields,
        PoseRules? Rules, string MappingStatus = "Behaviour", NativeRotation Mode = NativeRotation.Ordered)
    {
        internal string RotationUnits => Format switch
        {
            "Quaternion" => "quaternion",
            "AxisAngleRad" => "rad",
            _ => "deg"
        };
    }

    // Axis and field numbers start at 1 for X/Y/Z and the first three panel fields.
    // The sign selects direction. A zero length-axis selects the orientation-specific default.
    internal sealed record PoseRules(int[] Position, (int Axis, int Field)[] Turns, double[] AdditionalRotation,
        int TemplateLengthAxis = 3, int DefaultLengthAxis = -3, int TurnedLengthAxis = -3,
        bool OrientationFirst = false, bool LengthBeforeRotation = false, bool ApplyAdditionalToVisual = true,
        double[]? Pivot = null, string OrderSource = "profile");

    private static readonly NativeProfile[] Profiles = BuildProfiles().OrderBy(item => item.Template, StringComparer.Ordinal).ToArray();

    // Reduced pose parameters derived from the MM19 ToolBlock conventions. Turns below
    // are in multiplication order for column vectors. No installation assets are read.
    private static NativeProfile[] BuildProfiles()
    {
        var abbArm = new PoseRules([1, 2, 3], [], [0, 0, 0], TemplateLengthAxis: 0, TurnedLengthAxis: -1, ApplyAdditionalToVisual: false, Pivot: [180, 0, -90]);
        var abbParallel = new PoseRules([2, 1, -3], [], [180, 0, 0], ApplyAdditionalToVisual: false, Pivot: [180, 0, -90]);
        var aim = new PoseRules([1, 2, 3], [(1, 1), (2, 2), (3, 3)], [0, 0, 0]);
        // The six heavy variants have no ToolBlock order. Preserve field order,
        // XYZ translation and the local -Z overhang even for turned tools.
        var noOrder = new PoseRules([1, 2, 3], [(1, 1), (2, 2), (3, 3)], [0, 0, 0], TemplateLengthAxis: 0, OrderSource: "defaultXYZ");
        // The STEP brand's ToolBlock maps its Rx field to Y and Ry to X.
        var stepArm = new PoseRules([2, 1, -3], [(2, 1), (1, 2), (3, 3)], [180, 0, 90]);
        var aitron = new PoseRules([2, 1, -3], [(3, -1), (1, 2), (2, 3)], [180, 0, -270]);
        var annin = new PoseRules([-2, -1, -3], [(2, -1), (1, -2), (3, -3)], [180, 0, -90]);
        var aubo = new PoseRules([1, -2, -3], [(3, -3), (2, -2), (1, 1)], [180, 0, 0]);
        var auctech = new PoseRules([-1, 2, -3], [(1, -1), (2, 2), (3, -3)], [0, 180, 0]);
        var kukaArm = new PoseRules([-2, -1, -3], [(3, -1), (1, -2), (2, -3)], [180, 0, -90]);
        var borunte = new PoseRules([2, 1, -3], [(3, -3), (1, -2), (2, -1)], [180, 0, -90]);
        var evs = new PoseRules([1, -2, -3], [(1, 1), (2, -2), (3, -3)], [180, 0, 0]);
        var doosan = new PoseRules([-2, -1, -3], [(3, -1), (1, -2), (3, -3)], [180, 0, -90]);
        var fanuc = new PoseRules([2, 1, -3], [(3, -3), (1, 2), (2, 1)], [180, 0, 90]);
        var estun = new PoseRules([-2, -1, -3], [(3, -3), (1, -2), (2, -1)], [180, 0, -90]);
        var dobot = new PoseRules([-1, 2, -3], [(3, -3), (2, 2), (1, -1)], [0, 180, 0]);
        var elite = new PoseRules([-1, 2, -3], [], [180, 0, -90]);
        var epson = new PoseRules([2, 1, -3], [(1, 1), (2, 2), (3, 3)], [180, 0, 90], LengthBeforeRotation: true);
        var ever = new PoseRules([2, 1, -3], [(3, -1), (1, 2), (3, -3)], [180, 0, 90]);
        var toshiba = new PoseRules([-2, -1, -3], [], [180, 0, -90]);
        var hiwin = new PoseRules([2, 1, -3], [(2, 1), (1, 2), (3, -3)], [180, 0, 90]);
        var scara = new PoseRules([2, 1, -3], [(3, -1), (1, 3), (2, 2)], [180, 0, -90]);
        var kukaPalletizing = new PoseRules([2, 1, -3], [], [180, 0, 0]);
        var kukaDelta = new PoseRules([2, 1, -3], [(3, -1), (1, 3), (2, 2)], [180, 0, 0]);
        var manutec = new PoseRules([1, -2, -3], [(1, -1), (2, -2), (3, -3)], [180, 0, -90]);
        var moka = new PoseRules([2, 1, -3], [(2, 1), (1, 2), (3, 3)], [180, 0, 90]);
        var panasonic = new PoseRules([-2, -1, -3], [(3, -1), (1, -2), (2, -3)], [0, 90, 90]);
        var uFactory = new PoseRules([1, 2, 3], [], [180, 0, -90], TemplateLengthAxis: -3, ApplyAdditionalToVisual: false, Pivot: [180, 0, -90]);
        var universal = new PoseRules([1, 2, 3], [], [180, 0, -90], TemplateLengthAxis: -3, OrientationFirst: true, ApplyAdditionalToVisual: false, Pivot: [180, 0, -90]);

        return
        [
            new("AbbRobotTemplate", "Abb", "Quaternion", ["RX", "RY", "RZ", "RW"], abbArm, Mode: NativeRotation.Quaternion),
            new("Abb_Palletizing_Template", "Abb", "Quaternion", ["RX", "RY", "RZ", "RW"], abbParallel, Mode: NativeRotation.Quaternion),
            new("Abb_Delta_Template", "Abb", "Quaternion", ["RX", "RY", "RZ", "RW"], abbParallel, Mode: NativeRotation.Quaternion),
            new("AIMRobotTemplate", "AIM", "EulerXYZ", ["A", "B", "C"], aim),
            new("AITRONRobotTemplate", "AITRON", "FixedXYZ", ["A", "B", "C"], aitron, MappingStatus: "Contradictory"),
            new("AnninRobotTemplate", "Annin", "EulerXYZ", ["Rx", "Ry", "Rz"], annin),
            new("Aubo_Cobot6Axes_Template", "Aubo", "FixedXYZ", ["A", "B", "C"], aubo),
            new("Auctech_Cobot6Axes_Template", "Auctech", "EulerXYZ", ["A", "B", "C"], auctech),
            new("AutonoxRobotTemplate", "Autonox", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("BaykalRobotTemplate", "Baykal", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("BorunteRobotTemplate", "Borunte", "FixedXYZ", ["U", "V", "W"], borunte, MappingStatus: "Contradictory"),
            new("CGXi_Cobot6Axes_Template", "CGXi", "EulerXYZ", ["A", "B", "C"], auctech),
            new("ChaifuRobotTemplate", "Chaifu", "EulerZYX", ["A", "B", "C"], evs, MappingStatus: "Contradictory"),
            new("CloosRobotTemplate", "Cloos", "EulerXYZ", ["A", "B", "C"], kukaArm, MappingStatus: "Contradictory"),
            new("ComauRobotTemplate", "Comau", "EulerZYZ", ["Rz1", "Ry", "Rz2"], doosan),
            new("CRPRobotTemplate", "CRP", "FixedXYZ", ["A", "B", "C"], fanuc),
            new("DensoRobotTemplate", "Denso", "FixedXYZ", ["Rx", "Ry", "Rz"], estun),
            new("DobotRobotTemplate", "Dobot", "FixedXYZ", ["Rx", "Ry", "Rz"], dobot),
            new("DoosanRobotTemplate", "Doosan", "EulerZYZ", ["Rx", "Ry", "Rz"], doosan, MappingStatus: "Contradictory"),
            new("EfortRobotTemplate", "Efort", "FixedXYZ", ["A", "B", "C"], dobot),
            new("EidosRobotTemplate", "Eidos", "EulerZYX", ["Rx", "Ry", "Rz"], fanuc),
            new("Elite_Cobot6Axes_Template", "Elite", "AxisAngleRad", ["Rx", "Ry", "Rz"], elite, MappingStatus: "Contradictory", Mode: NativeRotation.NegativeRotationVector),
            new("EpsonRobotTemplate", "Epson", "FixedZYX", ["Rx", "Ry", "Rz"], epson, MappingStatus: "Contradictory"),
            new("Estun_Robot6Axes_Template", "Estun", "FixedXYZ", ["A", "B", "C"], estun),
            new("Estun_Cobot6Axes_Template", "Estun", "FixedXYZ", ["A", "B", "C"], estun),
            new("Estun_Robot6AxesHeavyDuty_Template", "Estun", "FixedXYZ", ["A", "B", "C"], noOrder, MappingStatus: "Contradictory"),
            new("Estun_Robot6AxesFlexibleHeavyDuty_Template", "Estun", "FixedXYZ", ["A", "B", "C"], noOrder, MappingStatus: "Contradictory"),
            new("EverRobotTemplate", "Ever", "EulerZYZ", ["Rz1", "Ry", "Rz2"], ever),
            new("EVSRobotTemplate", "EVS", "EulerXYZ", ["A", "B", "C"], evs),
            new("FairinoRobotTemplate", "Fairino", "FixedXYZ", ["Rx", "Ry", "Rz"], dobot),
            new("FanucRobotTemplate", "Fanuc", "FixedXYZ", ["W", "P", "R"], fanuc),
            new("Fanuc_Cobot6Axes_Template", "Fanuc", "FixedXYZ", ["W", "P", "R"], fanuc),
            new("Fanuc_Palletizing_Template", "Fanuc", "FixedXYZ", ["W", "P", "R"], fanuc),
            new("Flexiv_Cobot7Axes_Template", "Flexiv", "Quaternion", ["RX", "RY", "RZ", "RW"], toshiba, MappingStatus: "Unmapped", Mode: NativeRotation.Quaternion),
            new("GSK_Robot6Axes_Template", "GSK", "FixedXYZ", ["W", "P", "R"], fanuc),
            new("GSK_Robot6AxesHeavyDuty_Template", "GSK", "FixedXYZ", ["W", "P", "R"], noOrder, MappingStatus: "Contradictory"),
            new("GSK_Robot6AxesFlexibleHeavyDuty_Template", "GSK", "FixedXYZ", ["W", "P", "R"], noOrder, MappingStatus: "Contradictory"),
            new("HansRobotTemplate", "Hans", "EulerXYZ", ["Rx", "Ry", "Rz"], evs),
            new("Hanwha_Cobot6Axes_Template", "Hanwha", "EulerZYX", ["Rx", "Ry", "Rz"], estun),
            new("HiwinRobotTemplate", "Hiwin", "FixedXYZ", ["A", "B", "C"], hiwin, MappingStatus: "Contradictory"),
            new("HSRRobotTemplate", "HSR", "EulerZYX", ["A", "B", "C"], evs, MappingStatus: "Contradictory"),
            new("HyundaiRobotTemplate", "Hyundai", "FixedXYZ", ["Rx", "Ry", "Rz"], estun),
            new("IIMTRobotTemplate", "IIMT", "FixedXYZ", ["Rx", "Ry", "Rz"], estun),
            new("JakaRobotTemplate", "Jaka", "FixedXYZ", ["Rx", "Ry", "Rz"], estun),
            new("JHYRobotTemplate", "JHY", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("INOVANCE_Robot6Axes_Template", "INOVANCE", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("INOVANCE_Scara4Axes_Template", "INOVANCE", "EulerZYX", ["A", "B", "C"], scara, MappingStatus: "Contradictory"),
            new("INOVANCE_Robot6AxesHeavyDuty_Template", "INOVANCE", "EulerZYX", ["A", "B", "C"], noOrder, MappingStatus: "Contradictory"),
            new("INOVANCE_Robot6AxesFlexibleHeavyDuty_Template", "INOVANCE", "EulerZYX", ["A", "B", "C"], noOrder, MappingStatus: "Contradictory"),
            new("KawasakiRobotTemplate", "Kawasaki", "EulerZYZ", ["O", "A", "T"], ever, MappingStatus: "Contradictory"),
            new("KukaRobotTemplate", "Kuka", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("Kuka_Cobot7Axes_Template", "Kuka", "EulerZYX", ["A", "B", "C"], kukaArm),
            new("Kuka_Palletizing_Template", "Kuka", "EulerZYX", ["A", "B", "C"], kukaPalletizing, MappingStatus: "Unmapped"),
            new("Kuka_Delta_Template", "Kuka", "EulerZYX", ["A", "B", "C"], kukaDelta, MappingStatus: "Contradictory"),
            new("LNCRobotTemplate", "LNC", "EulerXYZ", ["A", "B", "C"], aim),
            new("MABIRobotTemplate", "MABI", "NormalVector", ["A", "B", "C"], kukaArm, MappingStatus: "Contradictory"),
            new("ManutecRobotTemplate", "Manutec", "EulerZYX", ["Rx", "Ry", "Rz"], manutec, MappingStatus: "Contradictory"),
            new("Mitsubishi_v2_RobotTemplate", "Mitsubishi", "FixedXYZ", ["Rx", "Ry", "Rz"], estun),
            new("MotomanRobotTemplate", "Motoman", "FixedXYZ", ["Rx", "Ry", "Rz"], fanuc),
            new("MOKARobotTemplate", "MOKA", "EulerXYZ", ["Rx", "Ry", "Rz"], moka, MappingStatus: "Contradictory"),
            new("NachiRobotTemplate", "Nachi", "EulerZYX", ["A", "B", "C"], kukaArm, MappingStatus: "Contradictory"),
            new("Nachi_Scara4Axes_Template", "Nachi", "EulerZYX", ["A", "B", "C"], scara, MappingStatus: "Contradictory"),
            new("NewkerRobotTemplate", "Newker", "FixedXYZ", ["A", "B", "C"], fanuc),
            new("OmronRobotTemplate", "Omron", "FixedXYZ", ["Rx", "Ry", "Rz"], dobot),
            new("OTCDaihenRobotTemplate", "OTC_Daihen", "EulerZYX", ["A", "B", "C"], kukaArm, MappingStatus: "Contradictory"),
            new("PanasonicRobotTemplate", "Panasonic", "EulerXYZ", ["Rx", "Ry", "Rz"], panasonic, MappingStatus: "Contradictory"),
            new("Rainbow_Cobot6Axes_Template", "Rainbow", "EulerXYZ", ["Rx", "Ry", "Rz"], auctech),
            new("RegalRobotTemplate", "Regal", "EulerXYZ", ["Rx", "Ry", "Rz"], moka, MappingStatus: "Contradictory"),
            new("ROBOPRO_Cobot6Axes_Template", "ROBOPRO", "EulerXYZ", ["Rx", "Ry", "Rz"], auctech),
            new("ROKAERobotTemplate", "ROKAE", "EulerXYZ", ["Rx", "Ry", "Rz"], evs),
            new("Rozum_Cobot6Axes_Template", "Rozum", "EulerXYZ", ["Rx", "Ry", "Rz"], auctech),
            new("Siasun_Robot6Axes_Template", "Siasun", "FixedXYZ", ["Rx", "Ry", "Rz"], fanuc),
            new("SiasunRobotTemplate", "Siasun", "FixedXYZ", ["Rx", "Ry", "Rz"], fanuc),
            new("StaubliRobotTemplate", "Staubli", "EulerXYZ", ["Rx", "Ry", "Rz"], evs),
            new("STEPRobotTemplate", "STEP", "EulerXYZ", ["Rx", "Ry", "Rz"], stepArm, MappingStatus: "Contradictory"),
            new("SunLiFiaRobotTemplate", "SunLiFia", "FixedZXZ", ["A", "B", "C"], kukaArm, MappingStatus: "Contradictory"),
            new("TechmanRobotTemplate", "Techman", "FixedXYZ", ["Rx", "Ry", "Rz"], dobot),
            new("TormachRobotTemplate", "Tormach", "FixedXYZ", ["A", "B", "C"], fanuc),
            new("ToshibaRobotTemplate", "Toshiba", "Quaternion", ["Rx", "Ry", "Rz", "W"], toshiba, MappingStatus: "Contradictory", Mode: NativeRotation.Quaternion),
            new("TurinRobotTemplate", "Turin", "EulerZYX", ["Rx", "Ry", "Rz"], estun),
            new("uFactoryRobotTemplate", "uFactory", "AxisAngleDeg", ["Roll", "Pitch", "Jaw"], uFactory, Mode: NativeRotation.RotationVector),
            new("UniversalRobotTemplate", "Universal", "AxisAngleRad", ["Rx", "Ry", "Rz"], universal, Mode: NativeRotation.RotationVector),
        ];
    }
}
