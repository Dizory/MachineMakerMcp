using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "validate_lathe_kinematics", ReadOnly = true, Idempotent = true),
     Description("Проверить назначения линейных осей X/Z и положение TCP относительно патрона для каждого " +
        "выбранного держателя, повернув револьвер в его позицию. Проверка поз без запуска CAM.")]
    public static string ValidateLatheKinematics(
        [Description("Явное дерево с nodes.")] JsonElement definition,
        [Description("ID узла, задающего систему патрона, например MainSpindle.")] string chuckNode,
        [Description("PlaneXZ или PlaneXY в системе патрона. Если не задано, берётся настройка оборудования патрона, иначе PlaneXZ.")] string? lathePlane = null,
        [Description("cartesian использует нормаль к плоскости. mm19Chuck применяет соглашение рамы разъёма патрона MM19.")] string frameConvention = "cartesian",
        [Description("TCP [x,y,z] в локальной системе каждого держателя по его ID. При задании проверяются только перечисленные держатели. " +
            "Без этого поля проверяются начала активных держателей.")] Dictionary<string, double[]>? toolPoints = null,
        JsonElement? positions = null, double? toleranceMm = null, CancellationToken cancellationToken = default)
    {
        if (definition.ValueKind != JsonValueKind.Object || !definition.TryGetProperty("nodes", out _) ||
            lathePlane != null && !KinematicChuckSettings.Planes.Contains(lathePlane) || frameConvention is not ("cartesian" or "mm19Chuck") ||
            toleranceMm is double tolerance && (!double.IsFinite(tolerance) || tolerance <= 0))
            throw new McpException("KINEMATIC_LATHE_VALIDATION_INPUT");
        var tree = KinematicTree.ForPreview(definition, out var xml);
        var active = tree.Nodes.Where(n => !tree.Equipment.IsInactive(n.Id)).ToDictionary(n => n.Id);
        if (string.IsNullOrEmpty(chuckNode) || !active.TryGetValue(chuckNode, out var chuck) ||
            chuck.Kind is not ("workpiece" or "fixed" or "rotary"))
            throw new McpException("KINEMATIC_LATHE_CHUCK_FRAME");
        if (toolPoints != null && (toolPoints.Count == 0 || toolPoints.Any(entry =>
            !active.TryGetValue(entry.Key, out var tool) || tool.Kind != "tool" ||
            entry.Value is not { Length: 3 } || !entry.Value.All(double.IsFinite))))
            throw new McpException("KINEMATIC_LATHE_TOOL_POINT");

        var configuredPlane = KinematicChuckSettings.ForBranch(xml.Root!.Elements("SCType").Single(), Branch(chuck));
        string planeSource = lathePlane != null ? "argument" : configuredPlane != null ? "mechanism" : "default";
        lathePlane ??= configuredPlane ?? "PlaneXZ";
        var independent = active.Values.Where(n => n.Address != null).ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var commands = KinematicPoses.ReadPositions(positions, independent);
        bool nativeFrame = frameConvention == "mm19Chuck";
        int normal = (lathePlane == "PlaneXZ" ? 1 : 2) - (nativeFrame ? 1 : 0);
        double limit = toleranceMm ?? (nativeFrame ? (lathePlane == "PlaneXZ" ? 0.0002 : 0.0001) : 0.001);
        var rows = new List<object>();
        var diagnostics = new List<object>();
        foreach (var tool in active.Values.Where(n => n.Kind == "tool" && (toolPoints == null || toolPoints.ContainsKey(n.Id))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chain = Branch(tool);
            var relative = new HashSet<string>(chain);
            relative.SymmetricExceptWith(Branch(chuck));
            var feeds = new Dictionary<string, string>();
            foreach (var letter in new[] { "X", "Z" })
            {
                string key = letter.ToLowerInvariant() + "Axis";
                string? feed = tool.FeedAxes.GetValueOrDefault(key);
                if (feed == null)
                {
                    var choices = relative.Select(id => active[id]).Where(n => n.Kind == "linear" && n.Address != null &&
                        n.Address.StartsWith(letter, StringComparison.OrdinalIgnoreCase) && n.Address.Skip(1).All(char.IsAsciiDigit)).ToArray();
                    if (choices.Length == 1) feed = choices[0].Id;
                }
                if (feed == null || !relative.Contains(feed) || !active.TryGetValue(feed, out var joint) ||
                    joint.Kind != "linear" || joint.Min == joint.Max)
                    diagnostics.Add(new { code = "LATHE_FEED_UNRESOLVED", toolId = tool.Id, letter, feed });
                else feeds.Add(letter, feed);
            }
            if (feeds.Count == 2 && feeds["X"] == feeds["Z"])
                diagnostics.Add(new { code = "LATHE_FEED_DUPLICATE", toolId = tool.Id });
            var at = new Dictionary<string, double>(commands, independent.Comparer);
            var indexed = chain.Select(id => active[id]).Where(n => n.Stations.HasValue).ToArray();
            if (tool.ToolAxis != null && tool.ToolAxisValue is double station)
            {
                if (!active.TryGetValue(tool.ToolAxis, out var turret) || turret.Address == null || !chain.Contains(turret.Id))
                {
                    diagnostics.Add(new { code = "LATHE_STATION_AXIS_INVALID", toolId = tool.Id });
                    continue;
                }
                at[turret.Address] = station;
            }
            if (indexed.Any(n => n.Address == null || !at.ContainsKey(n.Address)))
            {
                diagnostics.Add(new { code = "LATHE_STATION_REQUIRED", toolId = tool.Id });
                continue;
            }

            var poses = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(at)).ToDictionary(p => p.Node.Id);
            var measured = KinematicSolve.Measure(poses, new(tool.Id, chuckNode, LocalPoint: toolPoints?[tool.Id]));
            double offset = measured.Point[normal];
            bool withinTolerance = Math.Abs(offset) <= limit;
            if (!withinTolerance)
                diagnostics.Add(new { code = "LATHE_TCP_OUT_OF_PLANE", toolId = tool.Id, offsetMm = offset });
            rows.Add(new
            {
                toolId = tool.Id, tool.Number, tool.Channel, feeds, tool.ToolAxis, tool.ToolAxisValue,
                atStation = indexed.ToDictionary(n => n.Address!, n => at[n.Address!]),
                tcpInChuckMm = measured.Point, signedOffsetMm = offset, withinTolerance
            });
        }
        if (rows.Count == 0) diagnostics.Add(new { code = "LATHE_NO_MEASUREMENTS" });
        return JsonSerializer.Serialize(new
        {
            schema = "mm.lathe-check/1", status = diagnostics.Count == 0 ? "within_tolerance" : "review",
            chuckNode, lathePlane, planeSource, frameConvention, normalCoordinate = "XYZ"[normal].ToString(),
            toleranceMm = limit, pointSource = toolPoints == null ? "holderOrigin" : "localTcp",
            tools = rows, diagnostics
        }, JsonSerializerOptions.Web);

        string[] Branch(KinematicNode node)
        {
            var set = new HashSet<string>();
            var chain = new List<string>();
            for (string? id = node.Id; id != null; id = active[id].Parent)
            {
                if (!active.ContainsKey(id) || !set.Add(id)) throw new McpException("KINEMATIC_LATHE_BRANCH");
                chain.Add(id);
            }
            return chain.ToArray();
        }
    }
}
