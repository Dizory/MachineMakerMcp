using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string RobotInputContract =
        "Для команд панели робота укажите {model:Robot6Axes|FanucCobot6|Palletizing,addresses?:[A1,A2,...]} с адресами в порядке суставов. " +
        "Для внутренних координат XML используйте {model:Internal}. Принимает углы в градусах. " +
        "Сочленения задаются через assembly или явные couplings:{j23?,j34?,j46?,j56?}, которые заменяют поправки assembly. " +
        "В преобразовании команд MM19 флаг connectedJoints34 не меняет углы.";

    internal static (double J23, double J34, double J46, double J56) ReadRobotCouplings(JsonElement input, int count)
    {
        var fields = KinematicTree.Fields(input, "robotInput.couplings", "j23", "j34", "j46", "j56");
        double Read(string key)
        {
            var value = fields[key];
            if (value.ValueKind == JsonValueKind.Undefined) return 0;
            if (key != "j23" && count < 6)
                throw PreviewError("only j23 is supported for Palletizing");
            return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double coefficient) &&
                float.IsFinite((float)coefficient) ? coefficient : throw PreviewError("invalid coefficient " + key);
        }
        return (Read("j23"), Read("j34"), Read("j46"), Read("j56"));
    }

    private static bool IsInternalInput(JsonElement input) =>
        input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Count() == 1 &&
        input.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String &&
        model.GetString() == "Internal";

    // Joint corrections are linear in the commands. Mapping both endpoints before
    // interpolation therefore also maps all intermediate poses along that segment.
    private sealed class RobotCommands
    {
        private readonly TemplateFrames? frames;
        private readonly JsonElement? input;
        internal object? Report { get; private set; }

        internal RobotCommands(KinematicTree tree, XDocument xml, JsonElement? robotInput)
        {
            if (robotInput == null && tree.Group != "Robot") return;
            if (tree.Group != "Robot") throw PreviewError("robotInput requires group Robot");
            var machine = xml.Root!.Element("SCType")!;
            if (robotInput == null || IsInternalInput(robotInput.Value))
            {
                var settings = KinematicAssembly.Describe(machine);
                if (settings != null || robotInput != null)
                    Report = new { model = "Internal", scope = "xmlCoordinates", conversionApplied = false, settings };
                return;
            }
            if (tree.Nodes.Any(n => n.Drive != null))
                throw PreviewError("panel conversion requires a robot tree without additional drives");
            input = robotInput;
            frames = new TemplateFrames(machine, default);
        }

        internal JsonElement? Convert(JsonElement? positions, bool path = false)
        {
            if (frames == null) return positions;
            var mapped = frames.CommandsForPose(positions, input, path);
            Report ??= mapped.Report;
            return JsonSerializer.SerializeToElement(mapped.Commands);
        }
    }

    private sealed partial class TemplateFrames
    {
        private object ConvertRobotInput(JsonElement input, Dictionary<string,double> commands, Dictionary<string,bool> flags, bool path)
        {
            if (!isRobot) throw PreviewError("robotInput requires group Robot");
            var fields = KinematicTree.Fields(input, "robotInput", "model", "addresses", "couplings");
            var model = KinematicTree.ReadText(fields["model"], "robotInput.model");
            var list = fields["addresses"];
            var explicitCouplings = fields["couplings"];
            if (model == "Internal" && list.ValueKind == JsonValueKind.Undefined &&
                explicitCouplings.ValueKind == JsonValueKind.Undefined)
                return new { model, scope = "xmlCoordinates", conversionApplied = false, settings = flags };
            int count = model switch
            {
                "Robot6Axes" or "FanucCobot6" => 6,
                "Palletizing" => 3,
                _ => throw PreviewError("invalid robotInput.model or addresses")
            };
            var names = list.ValueKind == JsonValueKind.Undefined
                ? Enumerable.Range(1, count).Select(i => "A" + i).ToArray()
                : list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == count
                    ? list.EnumerateArray().Select(e => KinematicTree.ReadText(e, "robotInput.addresses")).ToArray()
                    : throw PreviewError("robotInput.addresses requires " + count + " joint addresses");
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != count)
                throw PreviewError("repeated joint address");

            var joints = new KinematicNode[count];
            var elements = new XElement[count];
            for (int i = 0; i < count; i++)
            {
                var joint = nodes.Where(n => string.Equals(n.Node.Address, names[i], StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (joint.Length != 1 || !joint[0].Active || joint[0].Node.Kind != "rotary" || joint[0].Node.Stations != null)
                    throw PreviewError("expected one active non-indexed rotary joint for " + names[i]);
                joints[i] = joint[0].Node;
                elements[i] = joint[0].Source;
                if (i == 0) continue;
                var parent = elements[i].Parent;
                while (parent != null && parent != elements[i-1])
                {
                    if (Text(parent, "AxisType") is "Linear" or "Rotary")
                        throw PreviewError("another moving joint precedes " + names[i]);
                    parent = parent.Parent;
                }
                if (parent == null) throw PreviewError("joint addresses must follow one serial chain");
            }

            // MechanismAxesValuesConverter converts panel angles to internal coordinates.
            // Signed Scale in the XML encodes both inversion and the positive gear ratio.
            double j23 = 0, j34 = 0, j46 = 0, j56 = 0;
            if (explicitCouplings.ValueKind != JsonValueKind.Undefined)
                (j23, j34, j46, j56) = ReadRobotCouplings(explicitCouplings, count);
            else if (model == "Palletizing" || flags.GetValueOrDefault("parallelJoints23"))
            {
                j23 = Math.Sign(joints[2].Scale);
                if (model == "FanucCobot6")
                {
                    // Relative direction of +Z of joint 3 in joint 2's frame.
                    // Rotation about either joint does not change this dot product.
                    var relative = Identity;
                    foreach (var e in elements[2].AncestorsAndSelf().TakeWhile(e => e != elements[1]).Reverse())
                        relative = KinematicPoses.Multiply(relative, Frame(e, KinematicCollisions.Id(e)));
                    double dot = relative[10];
                    if (Math.Abs(dot) >= 0.999999)
                    {
                        double ratio = -Math.Sign(dot) * joints[1].Scale / joints[2].Scale;
                        if (double.IsFinite(ratio)) j23 = ratio;
                    }
                }
            }
            if (count == 6 && explicitCouplings.ValueKind == JsonValueKind.Undefined)
            {
                if (flags.GetValueOrDefault("connectedJoints46")) j46 = Math.Sign(joints[5].Scale);
                if (flags.GetValueOrDefault("connectedJoints56")) j56 = Math.Sign(joints[5].Scale);
            }
            var panel = names.ToDictionary(id => id, id => commands[id], StringComparer.OrdinalIgnoreCase);
            void Apply(int from, int to, double ratio)
            {
                if (ratio != 0) commands[names[to]] += panel[names[from]] * ratio;
            }
            Apply(1, 2, j23);
            Apply(2, 3, j34);
            Apply(3, 5, j46);
            Apply(4, 5, j56);
            for (int i = 0; i < count; i++)
            {
                double position = commands[names[i]];
                if (!double.IsFinite(position) || position < joints[i].Min || position > joints[i].Max)
                    throw PreviewError("converted position outside limits at " + names[i]);
            }
            return new
            {
                model, scope = "machineMakerPanelToInternal", conversionApplied = true, addresses = names,
                panelPositions = path ? null : panel,
                coefficients = new { j23, j34, j46, j56 }, settings = flags,
                metadataOnly = flags.Where(e => e.Value && (explicitCouplings.ValueKind != JsonValueKind.Undefined ||
                    e.Key == "connectedJoints34" || count == 3))
                    .Select(e => e.Key).ToArray()
            };
        }
    }
}
