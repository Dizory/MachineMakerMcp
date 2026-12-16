using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_specialized_robot_layout", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Построить HeavyDuty, FlexibleHeavyDuty или Palletizing с дополнительными звеньями. " +
        "archiveArguments передаются в create_mmm_mechanism или create_mma_project, draftArguments — в create_kinematic_draft.")]
    public static string GenerateSpecializedRobotLayout(string name,
        [Description("Robot6AxesHeavyDuty, Robot6AxesFlexibleHeavyDuty или Palletizing.")] string robotClass,
        [Description("base, joints, flange и tcp как в generate_robot_layout. Все суставы вращательные. " +
            "links задаёт точки вспомогательных шарниров в системе базы в позе design. " +
            "Для HeavyDuty и FlexibleHeavyDuty это {joint21:{point,image?},joint22:{point,image?}}. " +
            "Для Palletizing это {horizontalLock:{point,image?},horizontalYoke:{point,image?}}. " +
            "Оси J2 и J3 сонаправлены, оси вспомогательных шарниров используют то же направление. " +
            "Palletizing extraAxes: attachTo, point, compensation?, invertDirection?, image?. Крепление к RobotBase, Joint1–Joint4, HorizontalLockYoke_J2, HorizontalLock_J3 или предыдущей ExtraAxisN. " +
            "Для независимой оси укажите direction,min,max и при необходимости address,home,design. " +
            "compensation задаёт явный источник Joint1–Joint4, HorizontalLockYoke_J2, HorizontalLock_J3 или предыдущую ExtraAxisN.")]
        JsonElement setup,
        [Description("ID встроенного или авторского профиля для setup.nativeTcp.")] string? robotProfile = null) =>
        JsonSerializer.Serialize(KinematicRobotLayout.GenerateSpecialized(name, robotClass, setup, robotProfile), JsonSerializerOptions.Web);
}

internal static partial class KinematicRobotLayout
{
    internal static object GenerateSpecialized(string name, string robotClass, JsonElement setup, string? robotProfile = null)
    {
        bool pallet = robotClass == "Palletizing";
        bool flexible = robotClass == "Robot6AxesFlexibleHeavyDuty";
        if (!pallet && !flexible && robotClass != "Robot6AxesHeavyDuty")
            throw Error("robotClass", "expected Robot6AxesHeavyDuty, Robot6AxesFlexibleHeavyDuty or Palletizing");
        var fields = KinematicTree.Fields(setup, "setup", "base", "joints", "flange", "tcp", "nativeTcp", "links", "extraAxes");
        var serialSetup = JsonNode.Parse(setup.GetRawText())!.AsObject();
        serialSetup.Remove("links");
        serialSetup.Remove("extraAxes");
        var serial = JsonSerializer.SerializeToElement(Generate(name, JsonSerializer.SerializeToElement(serialSetup), "Internal", robotProfile));
        var definition = serial.GetProperty("draftArguments").GetProperty("definition");
        var tree = KinematicTree.ForPreview(definition);
        var joints = tree.Nodes.Where(node => node.IsMotion).ToArray();
        if (joints.Length != (pallet ? 4 : 6) ||
            joints.Any(n => n.Kind != "rotary" || n.Drive != null || n.Address is null))
            throw Error("setup.joints", "expected independent rotary joints in class order");
        var j2 = joints[1];
        var j3 = joints[2];
        if (j2.Direction.Zip(j3.Direction, (a, b) => a * b).Sum() < 1 - 1e-10)
            throw Error("setup.joints", "J2 and J3 must have the same direction");

        string firstField = pallet ? "horizontalYoke" : "joint21";
        string secondField = pallet ? "horizontalLock" : "joint22";
        var links = KinematicTree.Fields(fields["links"], "setup.links", firstField, secondField);
        var first = KinematicTree.Fields(links[firstField], firstField, "point", "image");
        var second = KinematicTree.Fields(links[secondField], secondField, "point", "image");
        double[] firstPoint = Point(first["point"], firstField + ".point");
        double[] secondPoint = Point(second["point"], secondField + ".point");
        double[] joint1Point = Point(fields["joints"][0].GetProperty("point"), "joint1.point");
        double[] joint2Point = Point(fields["joints"][1].GetProperty("point"), "joint2.point");
        double[] joint3Point = Point(fields["joints"][2].GetProperty("point"), "joint3.point");
        double[] joint4Point = Point(fields["joints"][3].GetProperty("point"), "joint4.point");

        var result = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var byId = nodes.ToDictionary(node => node!["id"]!.GetValue<string>(), node => node!.AsObject());

        void Auxiliary(string id, string parent, double[] point, double[] parentPoint, JsonElement image)
        {
            var node = new JsonObject
            {
                ["id"] = id, ["kind"] = "rotary", ["parent"] = parent,
                ["origin"] = JsonSerializer.SerializeToNode(Offset(point, parentPoint, id)),
                ["direction"] = JsonSerializer.SerializeToNode(j2.Direction),
                ["address"] = "Aux" + id, ["unlimited"] = true
            };
            if (image.ValueKind != JsonValueKind.Undefined) node["image"] = JsonNode.Parse(image.GetRawText());
            nodes.Add(node);
        }

        void Reparent(string id, string parent, double[] point, double[] parentPoint)
        {
            byId[id]["parent"] = parent;
            byId[id]["origin"] = JsonSerializer.SerializeToNode(Offset(point, parentPoint, id));
        }

        if (pallet)
        {
            Auxiliary("HorizontalLockYoke_J2", "Joint2", firstPoint, joint2Point, first["image"]);
            Auxiliary("HorizontalLock_J3", "Joint3", secondPoint, joint3Point, second["image"]);
            Reparent("Joint4", "HorizontalLock_J3", joint4Point, secondPoint);
        }
        else
        {
            Auxiliary("Joint2_1", "Joint2", firstPoint, joint2Point, first["image"]);
            Auxiliary("Joint2_2", flexible ? "Joint1" : "Joint2_1", secondPoint,
                flexible ? joint1Point : firstPoint, second["image"]);
            if (flexible) Reparent("Joint3", "Joint2_1", joint3Point, firstPoint);
        }

        if (fields["extraAxes"].ValueKind != JsonValueKind.Undefined)
        {
            if (!pallet || fields["extraAxes"].ValueKind != JsonValueKind.Array ||
                fields["extraAxes"].GetArrayLength() > 32)
                throw Error("setup.extraAxes", "expected up to 32 Palletizing extra axes");
            var points = new Dictionary<string, double[]>(StringComparer.Ordinal)
            {
                ["RobotBase"] = [0, 0, 0],
                ["HorizontalLockYoke_J2"] = firstPoint,
                ["HorizontalLock_J3"] = secondPoint
            };
            for (int i = 0; i < joints.Length; i++)
                points[joints[i].Id] = Point(fields["joints"][i].GetProperty("point"), joints[i].Id);

            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            var extraParents = new Dictionary<string, string>(StringComparer.Ordinal);
            var directions = joints.ToDictionary(node => node.Id, node => node.Direction, StringComparer.Ordinal);
            directions.Add("HorizontalLockYoke_J2", j2.Direction);
            directions.Add("HorizontalLock_J3", j2.Direction);
            int index = 0;
            foreach (var item in fields["extraAxes"].EnumerateArray())
            {
                string context = $"setup.extraAxes[{index}]";
                var extra = KinematicTree.Fields(item, context, "attachTo", "compensation", "point", "direction",
                    "invertDirection", "address", "min", "max", "home", "design", "image");
                string attachment = KinematicTree.ReadText(extra["attachTo"], context + ".attachTo");
                string parent = aliases.GetValueOrDefault(attachment, attachment);
                if (!points.TryGetValue(parent, out var parentPoint))
                    throw Error(context + ".attachTo", "expected a main or horizontal joint, RobotBase or a preceding ExtraAxisN");

                string? explicitSource = extra["compensation"].ValueKind == JsonValueKind.Undefined ? null :
                    KinematicTree.ReadText(extra["compensation"], context + ".compensation");
                string? encodedSource = explicitSource switch
                {
                    null => null,
                    "HorizontalLockYoke_J2" => "Yoke",
                    "HorizontalLock_J3" => "Lock",
                    _ when ArchiveGraph.IsPalletizingMainJoint(explicitSource) => explicitSource,
                    _ when aliases.ContainsKey(explicitSource) => "E" + explicitSource["ExtraAxis".Length..],
                    _ => throw Error(context + ".compensation", "expected a main or horizontal joint or a preceding ExtraAxisN")
                };
                string ancestor = parent;
                while (extraParents.TryGetValue(ancestor, out string? next)) ancestor = next;
                string? source = explicitSource == null ? (ArchiveGraph.IsPalletizingMainJoint(ancestor) ? ancestor : null) :
                    aliases.GetValueOrDefault(explicitSource, explicitSource);
                bool independent = source == null;
                var invert = extra["invertDirection"];
                if (invert.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False) ||
                    independent && invert.ValueKind == JsonValueKind.True)
                    throw Error(context + ".invertDirection", "only a compensated axis can invert its direction");

                string alias = FormattableString.Invariant($"ExtraAxis{++index}");
                string id = alias + (encodedSource == null ? "" : "Comp" + encodedSource) +
                    (invert.ValueKind == JsonValueKind.True ? "Inverted" : "");
                var axis = new Dictionary<string, object?>();
                Copy(axis, extra, "attachTo", "compensation", "invertDirection");
                if (independent)
                {
                    if (!axis.ContainsKey("direction"))
                        throw Error(context + ".direction", "an independent extra axis needs a direction");
                }
                else
                {
                    if (axis.Keys.Any(key => key is not ("point" or "image")))
                        throw Error(context, "a compensated axis derives its direction, address and positions from its source");
                    axis["direction"] = directions[source!];
                    axis["unlimited"] = true;
                }
                var authored = new List<Dictionary<string, object?>>();
                points[id] = AddAxis(authored, JsonSerializer.SerializeToElement(axis), context, id,
                    independent ? "E" + index : "Aux" + id, parent, parentPoint, "rotary");
                nodes.Add(JsonSerializer.SerializeToNode(authored[0]));
                directions.Add(id, Point(JsonSerializer.SerializeToElement(axis["direction"]), context + ".direction"));
                aliases.Add(alias, id);
                extraParents.Add(id, parent);
            }
        }

        var archiveDefinition = JsonSerializer.SerializeToElement(result);
        var draftDefinition = DrivenFromArchive(archiveDefinition);
        KinematicTree.ForPreview(draftDefinition);
        return new
        {
            schema = "mm.specialized-robot-layout/1", robotClass,
            draftArguments = new { definition = draftDefinition },
            archiveArguments = new { definition = archiveDefinition, includeScheme = true },
            robotInput = new { model = "Internal" },
            nativeVerified = false
        };
    }

    internal static JsonElement DrivenFromArchive(JsonElement definition, double[]? nativeHeavyRatios = null)
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("group", out var group) ||
            group.ValueKind != JsonValueKind.String || group.GetString() != "Robot")
            return definition;

        var tree = KinematicTree.Parse(definition);
        if (!ArchiveGraph.IsSpecializedRobot(tree)) return definition;

        var parsed = tree.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        bool IsAuxiliary(string id) => parsed.TryGetValue(id, out var node) && node.Address == "Aux" + id;
        bool pallet = IsAuxiliary("HorizontalLockYoke_J2") && IsAuxiliary("HorizontalLock_J3");
        bool heavy = IsAuxiliary("Joint2_1") && IsAuxiliary("Joint2_2");
        if (!pallet && !heavy) return definition;
        if (pallet && heavy ||
            !parsed.TryGetValue("Joint2", out var j2) || !parsed.TryGetValue("Joint3", out var j3))
            throw Error("definition.nodes", "invalid specialized robot archive");

        var result = JsonNode.Parse(definition.GetRawText())!.AsObject();
        var nodes = result["nodes"]!.AsArray();
        var byId = nodes.ToDictionary(node => node!["id"]!.GetValue<string>(), node => node!.AsObject());

        static void SetDrive(JsonObject node, KinematicNode source, double ratio)
        {
            if (source.Unlimited)
                throw Error(source.Id, "provide finite limits on source joints for the driven XML scheme");
            double a = source.Min * ratio;
            double b = source.Max * ratio;
            node.Remove("address");
            node.Remove("unlimited");
            node["min"] = Math.Min(a, b);
            node["max"] = Math.Max(a, b);
            node["drive"] = JsonSerializer.SerializeToNode(new { source = source.Id, ratio });
        }

        void AddDrive(string id, string parent, double[] origin, KinematicNode source, double ratio, double[]? direction = null)
        {
            var node = new JsonObject
            {
                ["id"] = id, ["kind"] = "rotary", ["parent"] = parent,
                ["origin"] = JsonSerializer.SerializeToNode(origin),
                ["direction"] = JsonSerializer.SerializeToNode(direction ?? source.Direction)
            };
            SetDrive(node, source, ratio);
            nodes.Add(node);
        }

        void Reparent(string id, string parent)
        {
            byId[id]["parent"] = parent;
            byId[id]["origin"] = JsonSerializer.SerializeToNode(new[] { 0, 0, 0 });
        }

        static void MakeFixed(JsonObject node)
        {
            node["kind"] = "fixed";
            node.Remove("address");
            node.Remove("direction");
            node.Remove("unlimited");
        }

        if (pallet)
        {
            var yoke = parsed["HorizontalLockYoke_J2"];
            var horizontalLock = parsed["HorizontalLock_J3"];
            if (j3.Parent != "Joint2" || yoke.Parent != "Joint2" || horizontalLock.Parent != "Joint3")
                throw Error("definition.nodes", "invalid Palletizing archive parentage");

            SetDrive(byId[yoke.Id], j2, -j2.Scale);
            // J3 and the yoke originally share J2's design frame. The yoke
            // transports J3's pivot, then the added joint restores J2's rotation
            // at that pivot without rotating the yoke or shifting the pivot.
            AddDrive("RestoreJ2AtJ3", yoke.Id, Offset(j3.Origin, yoke.Origin, j3.Id), j2, j2.Scale);
            Reparent(j3.Id, "RestoreJ2AtJ3");
            AddDrive("CancelJ2AtLock", j3.Id, horizontalLock.Origin, j2, -j2.Scale, horizontalLock.Direction);
            Reparent(horizontalLock.Id, "CancelJ2AtLock");
            SetDrive(byId[horizontalLock.Id], j3, -j3.Scale);
            var visual = new Dictionary<string, (KinematicNode Source, double Ratio)[]>(StringComparer.Ordinal)
            {
                [yoke.Id] = [(j2, -j2.Scale)],
                [horizontalLock.Id] = [(j2, -j2.Scale), (j3, -j3.Scale)]
            };
            foreach (var extra in tree.Nodes.Where(node => ArchiveGraph.IsPalletizingExtraAxis(node.Id)))
            {
                string? compensation = ArchiveGraph.PalletizingCompensation(extra, parsed);
                if (compensation == null)
                {
                    visual[extra.Id] = [(extra, extra.Scale)];
                    continue;
                }

                if (extra.Address != "Aux" + extra.Id)
                    throw Error(extra.Id, "unsupported Palletizing extra-axis compensation");
                var parent = parsed[compensation];
                bool invert = extra.Id.EndsWith("Inverted", StringComparison.Ordinal);
                bool main = ArchiveGraph.IsPalletizingMainJoint(compensation);
                bool direct = main && extra.Parent == compensation;
                double sign = invert ? -1 : 1;

                if (!direct)
                {
                    (KinematicNode Source, double Ratio)[] terms;
                    if (main)
                    {
                        // Only a main-joint source adds the horizontal parent's
                        // compensated angles. A non-main source contributes its
                        // own visual angle, which already carries its own sign.
                        var sources = new HashSet<string>(StringComparer.Ordinal) { compensation };
                        if (extra.Parent is "HorizontalLockYoke_J2" or "HorizontalLock_J3") sources.Add("Joint2");
                        if (extra.Parent == "HorizontalLock_J3") sources.Add("Joint3");
                        terms = sources.Order(StringComparer.Ordinal)
                            .Select(id => (parsed[id], sign * parsed[id].Scale)).ToArray();
                    }
                    else
                    {
                        if (!visual.TryGetValue(compensation, out var previous))
                            throw Error(extra.Id, "the compensation source must precede the extra axis");
                        terms = previous.Select(term => (term.Source, sign * term.Ratio)).ToArray();
                    }

                    visual[extra.Id] = terms;
                    string attachment = extra.Parent!;
                    double[] origin = extra.Origin;
                    for (int i = 0; i < terms.Length - 1; i++)
                    {
                        string id = extra.Id + "Term" + (i + 1);
                        AddDrive(id, attachment, origin, terms[i].Source, terms[i].Ratio, extra.Direction);
                        attachment = id;
                        origin = [0, 0, 0];
                    }
                    if (terms.Length > 1) Reparent(extra.Id, attachment);
                    SetDrive(byId[extra.Id], terms[^1].Source, terms[^1].Ratio);
                    continue;
                }

                visual[extra.Id] = [(parent, -sign * parent.Scale)];
                if (extra.Direction.Zip(parent.Direction, (a, b) => a * b).Sum() < 1 - 1e-10)
                    throw Error(extra.Id, "the compensated axis must share its parent's direction");

                // The native direct compensation moves the pivot through the
                // inverse parent rotation and applies the orientation separately.
                string transport = extra.Id + "Pivot";
                AddDrive(transport, parent.Id, [0, 0, 0], parent, -parent.Scale);
                byId[extra.Id]["parent"] = transport;
                if (invert)
                {
                    // Inversion adds a positive parent rotation to the inherited
                    // orientation while the pivot still receives the inverse.
                    SetDrive(byId[extra.Id], parent, 2 * parent.Scale);
                }
                else
                {
                    // The pivot carrier already supplies the whole correction.
                    MakeFixed(byId[extra.Id]);
                }
            }
        }
        else
        {
            bool flexible = parsed["Joint2_2"].Parent == "Joint1";
            var source = flexible ? j2 : j3;
            double ratio = source.Scale * (flexible ? 1 : -1);
            SetDrive(byId["Joint2_1"], source, nativeHeavyRatios?[0] ?? ratio);
            SetDrive(byId["Joint2_2"], source, nativeHeavyRatios?[1] ?? -ratio);
        }

        return JsonSerializer.SerializeToElement(result);
    }
}
