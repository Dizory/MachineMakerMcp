using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class RobotControllerTools
{
    public sealed record AxisMapping(string Address, string Command, double Scale = 1, double Offset = 0,
        Dictionary<string, double>? Couplings = null, double? Period = null, double? PrincipalMin = null);

    [McpServerTool(Name = "map_robot_controller_coordinates", ReadOnly = true, Idempotent = true),
     Description("Преобразовать координаты робота по заданному профилю контроллера с перестановкой адресов, масштабом, нулём и связями осей.")]
    public static string MapRobotControllerCoordinates(
        JsonElement definition, string controller, AxisMapping[] mapping, JsonElement positions,
        string direction = "controllerToInternal", Dictionary<string, int>? turns = null)
    {
        if (direction is not ("controllerToInternal" or "internalToController"))
            throw new McpException("Expected a valid controller mapping direction.");
        var (axes, commands) = ValidateMapping(definition, controller, mapping);
        var periodic = mapping.Where(axis => axis.Period.HasValue).ToDictionary(axis => axis.Command, commands.Comparer);
        var turnCounts = new Dictionary<string, int>(commands.Comparer);
        if (turns != null)
            foreach (var (command, count) in turns)
                if (direction != "controllerToInternal" || !periodic.ContainsKey(command) || !turnCounts.TryAdd(command, count))
                    throw new McpException($"Invalid turn count for '{command}'.");
        if (direction == "controllerToInternal" && turnCounts.Count != periodic.Count)
            throw new McpException("Each periodic command needs an explicit signed turn count.");
        if (positions.ValueKind != JsonValueKind.Object)
            throw new McpException("Expected a complete position object for the mapped axes.");
        var input = new Dictionary<string, double>(commands.Comparer);
        foreach (var entry in positions.EnumerateObject())
        {
            bool known = direction == "controllerToInternal" ? commands.Contains(entry.Name) : axes.ContainsKey(entry.Name);
            if (!known || entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetDouble(out double value) ||
                !double.IsFinite(value) || !input.TryAdd(entry.Name, value))
                throw new McpException($"Invalid position for '{entry.Name}'.");
        }
        if (input.Count != mapping.Length) throw new McpException("Every mapped coordinate is required.");

        var panel = new Dictionary<string, double>(commands.Comparer);
        var principal = new Dictionary<string, double>(commands.Comparer);
        var internalPositions = new Dictionary<string, double>(axes.Comparer);
        foreach (var axis in mapping)
        {
            double datum = axis.Offset;
            if (axis.Couplings != null)
                foreach (var term in axis.Couplings.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase))
                    datum += term.Value * panel[term.Key];
            var node = axes[axis.Address];
            double actual;
            double command;
            if (direction == "controllerToInternal")
            {
                command = input[axis.Command];
                if (axis.Period is double period)
                {
                    CheckPrincipal(axis, command);
                    double unwrapped = Math.FusedMultiplyAdd(turnCounts[axis.Command], period, command);
                    var split = Split(axis, unwrapped);
                    if (split.Turns != turnCounts[axis.Command])
                        throw new McpException($"Turn count for '{axis.Command}' cannot be represented.");
                    command = unwrapped;
                }
                actual = Math.FusedMultiplyAdd(axis.Scale, command, datum);
            }
            else
            {
                actual = input[axis.Address];
                command = (actual - datum) / axis.Scale;
                if (axis.Period.HasValue)
                {
                    var split = Split(axis, command);
                    turnCounts.Add(axis.Command, split.Turns);
                    principal.Add(axis.Command, split.Principal);
                }
                else principal.Add(axis.Command, command);
            }
            if (!double.IsFinite(datum) || !double.IsFinite(actual) || !double.IsFinite(command) ||
                actual < node.Min || actual > node.Max)
                throw new McpException($"Conversion for '{axis.Address}' exceeds numeric or axis limits.");
            panel.Add(axis.Command, command);
            internalPositions.Add(node.Address!, actual);
        }

        return JsonSerializer.Serialize(new
        {
            schema = "mm.robot-controller-coordinates/1", controller, direction,
            positions = direction == "controllerToInternal" ? internalPositions : principal,
            turns = turnCounts
        }, JsonSerializerOptions.Web);
    }

    internal static (Dictionary<string, KinematicNode> Axes, HashSet<string> Commands) ValidateMapping(
        JsonElement definition, string controller, AxisMapping[] mapping)
    {
        if (string.IsNullOrWhiteSpace(controller) || mapping is not { Length: >= 1 and <= 32 })
            throw new McpException("Expected a named controller mapping.");
        var tree = KinematicTree.ForPreview(definition);
        if (tree.Group != "Robot") throw new McpException("Controller mapping requires a Robot tree.");
        var available = tree.Nodes.Where(n => n.Address != null && KinematicRobotLayout.CanSolve(n) &&
                !tree.Equipment.IsInactive(n.Id))
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var axes = new Dictionary<string, KinematicNode>(available.Comparer);
        var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var axis in mapping)
        {
            if (axis == null || string.IsNullOrWhiteSpace(axis.Address) || string.IsNullOrWhiteSpace(axis.Command) ||
                !available.TryGetValue(axis.Address, out var node) || !axes.TryAdd(axis.Address, node) ||
                commands.Contains(axis.Command) || !double.IsFinite(axis.Scale) || axis.Scale == 0 ||
                !double.IsFinite(axis.Offset) || !ValidPeriod(axis, node) || axis.Couplings != null &&
                (axis.Couplings.Keys.Distinct(commands.Comparer).Count() != axis.Couplings.Count ||
                axis.Couplings.Any(term => !commands.Contains(term.Key) || !double.IsFinite(term.Value))))
                throw new McpException("Each mapping needs distinct axes and commands, a finite nonzero scale, and dependencies on earlier commands.");
            commands.Add(axis.Command);
        }
        return (axes, commands);
    }

    private static bool ValidPeriod(AxisMapping axis, KinematicNode node)
    {
        if (!axis.Period.HasValue) return !axis.PrincipalMin.HasValue;
        if (axis.PrincipalMin is not double min || !double.IsFinite(min) ||
            !double.IsFinite(axis.Period.Value) || axis.Period.Value <= 0 ||
            !double.IsFinite(min + axis.Period.Value) || min + axis.Period.Value <= min ||
            node.Kind != "rotary")
            return false;
        // A declared turn must itself be one complete controller revolution.
        return Math.Abs(Math.Abs(axis.Scale * node.Scale * axis.Period.Value) - 360) <= 1e-8;
    }

    private static void CheckPrincipal(AxisMapping axis, double value)
    {
        double lower = axis.PrincipalMin!.Value;
        if (!double.IsFinite(value) || value < lower || value >= lower + axis.Period!.Value)
            throw new McpException($"Principal coordinate for '{axis.Command}' is outside its half-open interval.");
    }

    private static (double Principal, int Turns) Split(AxisMapping axis, double value)
    {
        double lower = axis.PrincipalMin!.Value;
        double period = axis.Period!.Value;
        double count = Math.Floor((value - lower) / period);
        double principal = Math.FusedMultiplyAdd(-count, period, value);
        // Division can round across a boundary before taking the floor.
        if (principal < lower)
        {
            count--;
            principal = Math.FusedMultiplyAdd(-count, period, value);
        }
        else if (principal >= lower + period)
        {
            count++;
            principal = Math.FusedMultiplyAdd(-count, period, value);
        }
        if (!double.IsFinite(count) || count < int.MinValue || count > int.MaxValue)
            throw new McpException($"Turn count for '{axis.Command}' exceeds the signed integer range.");
        CheckPrincipal(axis, principal);
        return (principal, (int)count);
    }
}
