using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "auto_setup_kinematics", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Распознать активные держатели и рабочие оси. Вернуть новый definition с явно выбранными исправлениями.")]
    public static string AutoSetupKinematics(
        [Description("Явное definition с nodes для Milling, Turning или MillTurn.")] JsonElement definition,
        [Description("ID инструментального держателя при неоднозначности.")] string? toolNode = null,
        [Description("ID держателя заготовки при неоднозначности.")] string? workpieceNode = null,
        [Description("Точные ID применяемых исправлений из предложений.")] string[]? fixIds = null,
        [Description("Поза проверки. Пропущенные значения берутся из home.")] JsonElement? positions = null)
    {
        var tree = KinematicTree.Parse(definition, diagnoseMillingScale: true);
        if (tree.Group is not ("Milling" or "Turning" or "MillTurn"))
            throw new McpException("AUTO_SETUP_KINEMATICS: group");
        bool milling = tree.Group == "Milling";
        var poses = KinematicPoses.Solve(tree, positions).Where(p => !tree.Equipment.IsInactive(p.Node.Id)).ToArray();
        var byId = poses.ToDictionary(p => p.Node.Id, StringComparer.Ordinal);
        var issues = new List<object>();
        var fixes = new Dictionary<string, AutoSetupFix>(StringComparer.Ordinal);
        var tool = Holder("tool", toolNode, out var tools);
        var workpiece = Holder("workpiece", workpieceNode, out var workpieces);
        var root = poses.Single(p => p.Node.Kind == "base");
        var axes = new Dictionary<string, string>(StringComparer.Ordinal);
        var addresses = new List<string>();
        if (tool != null && workpiece != null)
        {
            var candidates = poses.Where(p => p.Node is { Kind: "linear", Address: not null } &&
                p.Node.Min < p.Node.Max && OnBranch(tool, p) != OnBranch(workpiece, p) &&
                !poses.Any(other => other.Node.Drive?.RootId == p.Node.Id)).ToArray();

            foreach (char letter in milling ? "XYZ" : "XZ")
            {
                string key = char.ToLowerInvariant(letter) + "Axis";
                int index = letter - 'X';
                string? assigned = tool.Node.FeedAxes.GetValueOrDefault(key);
                var choices = candidates.Where(p => milling
                    ? Math.Abs(Math.Abs(Component(p, index)) - 1) <= 1e-6
                    : HasRole(p.Node.Address!, letter)).ToArray();
                var axis = assigned != null ? candidates.SingleOrDefault(p => p.Node.Id == assigned) :
                    choices.Length == 1 ? choices[0] : null;
                if (axis == null)
                {
                    issues.Add(new { code = assigned != null ? "AXIS_ASSIGNMENT_INVALID" :
                        choices.Length > 1 ? "AXIS_AMBIGUOUS" : "AXIS_UNRESOLVED",
                        role = letter.ToString(), assigned, candidates = choices.Select(p => p.Node.Id) });
                    continue;
                }

                axes.Add(letter.ToString(), axis.Node.Id);
                addresses.Add(axis.Node.Address!);
                if (!milling && assigned == null)
                {
                    issues.Add(new { code = "LATHE_AXIS_UNASSIGNED", role = letter.ToString(), node = tool.Node.Id });
                    AddFix(tool.Node.Id, key, JsonSerializer.SerializeToNode(axis.Node.Id)!);
                }
                if (!milling) continue;

                double component = Component(axis, index) * (OnBranch(tool, axis) ? 1 : -1);
                double relative = component * Math.Sign(axis.Node.Scale);
                bool unitScale = Math.Abs(axis.Node.Scale) == 1;
                if (!unitScale)
                    issues.Add(new { code = "AXIS_SCALE", role = letter.ToString(), node = axis.Node.Id, axis.Node.Scale });
                if (Math.Abs(relative - 1) > 1e-6)
                    issues.Add(new { code = "AXIS_RELATIVE_DIRECTION", role = letter.ToString(), node = axis.Node.Id, relative });
                if (Math.Abs(Math.Abs(component) - 1) <= 1e-6 &&
                    axis.Node.Scale != Math.Sign(component) &&
                    !poses.Any(p => p.Node.Id != tool.Node.Id && p.Node.Id != workpiece.Node.Id &&
                        p.Node.Kind is ("tool" or "workpiece") && OnBranch(p, axis)))
                    AddFix(axis.Node.Id, "scale", JsonSerializer.SerializeToNode(Math.Sign(component))!);
            }
        }

        if (axes.Values.Distinct(StringComparer.Ordinal).Count() != axes.Count)
        {
            issues.Add(new { code = "AXIS_ASSIGNED_TO_MULTIPLE_ROLES" });
            fixes.Clear();
        }

        object? validation = milling && tool != null && workpiece != null && addresses.Count == 3 &&
            addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3
            ? KinematicMillingValidation.Check(definition, tool.Node.Id, workpiece.Node.Id, addresses.ToArray(), positions)
            : !milling && tool != null && workpiece != null
                ? JsonSerializer.Deserialize<JsonElement>(ValidateLatheKinematics(definition, workpiece.Node.Id,
                    toolPoints: new() { [tool.Node.Id] = [0, 0, 0] }, positions: positions))
                : null;

        JsonObject? output = null;
        if (fixIds is { Length: > 0 })
        {
            if (fixIds.Distinct(StringComparer.Ordinal).Count() != fixIds.Length ||
                fixIds.Any(id => id == null || !fixes.ContainsKey(id)))
                throw new McpException("AUTO_SETUP_KINEMATICS: unknown or duplicate fix ID");
            output = JsonNode.Parse(definition.GetRawText())!.AsObject();
            var nodes = output["nodes"]!.AsArray().ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!.AsObject());
            foreach (string id in fixIds)
            {
                var fix = fixes[id];
                nodes[fix.Node][fix.Property] = fix.Value.DeepClone();
            }
            KinematicTree.Parse(JsonSerializer.SerializeToElement(output), diagnoseMillingScale: true);
        }

        return JsonSerializer.Serialize(new
        {
            schema = "mm.auto-setup-kinematics/1", tree.Group, tools, workpieces,
            toolNode = tool?.Node.Id, workpieceNode = workpiece?.Node.Id, axes, issues, validation,
            fixes = fixes.Values, applied = fixIds ?? [], definition = output
        }, JsonSerializerOptions.Web);

        KinematicPoses.Pose? Holder(string kind, string? id, out string[] alternatives)
        {
            var candidates = poses.Where(p => p.Node.Kind == kind).ToArray();
            alternatives = candidates.Select(p => p.Node.Id).ToArray();
            var selected = id != null ? candidates.SingleOrDefault(p => p.Node.Id == id) :
                candidates.Length == 1 ? candidates[0] : null;
            if (selected == null)
                issues.Add(new { code = id != null ? "HOLDER_UNAVAILABLE" :
                    candidates.Length == 0 ? "HOLDER_MISSING" : "HOLDER_AMBIGUOUS", kind, id });
            return selected;
        }

        double Component(KinematicPoses.Pose axis, int index)
        {
            var parent = byId[axis.Node.Parent!].World;
            var direction = axis.Node.Direction;
            double dot = 0;
            for (int row = 0; row < 3; row++)
                dot += root.World[4 * row + index] * (parent[4 * row] * direction[0] +
                    parent[4 * row + 1] * direction[1] + parent[4 * row + 2] * direction[2]);
            return dot;
        }

        void AddFix(string node, string property, JsonNode value)
        {
            string id = node + ":" + property;
            fixes.TryAdd(id, new(id, node, property, value));
        }
    }

    private static bool OnBranch(KinematicPoses.Pose holder, KinematicPoses.Pose axis) =>
        holder.Path.StartsWith(axis.Path + "/", StringComparison.Ordinal);

    private static bool HasRole(string address, char letter) =>
        char.ToUpperInvariant(address[0]) == letter && address.Skip(1).All(char.IsAsciiDigit);

    private sealed record AutoSetupFix(string Id, string Node, string Property, JsonNode Value);
}
