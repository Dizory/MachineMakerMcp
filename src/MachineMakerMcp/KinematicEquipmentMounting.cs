using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "assemble_checked_equipment_cell", ReadOnly = true, Idempotent = true),
     Description("Собирает ячейку с проверкой каждой стыковки, включая неактивные сменные ветви.")]
    public static string AssembleCheckedEquipmentCell(
        string name, string group,
        [Description(KinematicCell.ModuleContract)] JsonElement modules,
        [Description("Массив {host,module,hostHoles,moduleHoles,fitToleranceMm,seatToleranceMm," +
            "angleToleranceDeg,payloadKg,maxPayloadKg,fastenerDiameterMm?}. host — namespace:connector, module — namespace входного модуля; " +
            "отверстия — центры [X,Y] в плоскости XY соответствующего порта. При fastenerDiameterMm используйте [X,Y,диаметр] для каждого отверстия и проверяйте проход крепежа. " +
            "payloadKg — полная навешиваемая масса с оснасткой и грузом.")] JsonElement mounting,
        [Description(KinematicCell.LinkContract)] JsonElement? links = null) =>
        JsonSerializer.Serialize(KinematicCell.AssembleChecked(name, group, modules, mounting, links), JsonSerializerOptions.Web);
}

internal static partial class KinematicCell
{
    internal static object AssembleChecked(string name, string group, JsonElement modules, JsonElement mounting, JsonElement? links)
    {
        var result = Assemble(name, group, modules, links);
        var assembly = KinematicTree.ForPreview(result.Definition);
        var moduleRecords = ReadModules(modules, group);
        var constraints = new Dictionary<(string Host, string Module), JsonElement>();
        if (mounting.ValueKind != JsonValueKind.Array)
            throw MountError("mounting", "expected an array");
        foreach (var item in mounting.EnumerateArray())
        {
            var key = (RequiredText(item, "host"), RequiredText(item, "module"));
            if (!constraints.TryAdd(key, item))
                throw MountError(key.ToString(), "duplicate mounting specification");
        }

        // Every attachment frame is emitted directly at its output port or at
        // the identity socket of an exchange port. Its local transform maps the
        // input connector coordinates to the output connector coordinates.
        var nodes = assembly.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var report = new List<object>();
        foreach (var module in moduleRecords)
        {
            if (module.Connection is not { } link) continue;
            var key = (link.Host, module.Namespace);
            string path = key.ToString();
            if (!constraints.Remove(key, out var item))
                throw MountError(path, "missing mounting specification");
            var fields = KinematicTree.Fields(item, path, "host", "module", "hostHoles", "moduleHoles",
                "fitToleranceMm", "seatToleranceMm", "angleToleranceDeg", "payloadKg", "maxPayloadKg", "fastenerDiameterMm");

            double fit = Nonnegative(fields["fitToleranceMm"], path + ".fitToleranceMm");
            double seat = Nonnegative(fields["seatToleranceMm"], path + ".seatToleranceMm");
            double angle = Nonnegative(fields["angleToleranceDeg"], path + ".angleToleranceDeg");
            double payload = Nonnegative(fields["payloadKg"], path + ".payloadKg");
            double capacity = Nonnegative(fields["maxPayloadKg"], path + ".maxPayloadKg");
            if (angle >= 90) throw MountError(path, "angle tolerance must be below 90 degrees");
            if (payload > capacity) throw MountError(path, "rated payload exceeded");

            double? fastener = fields["fastenerDiameterMm"].ValueKind == JsonValueKind.Undefined ? null :
                Positive(fields["fastenerDiameterMm"], path + ".fastenerDiameterMm");
            var hostHoles = Holes(fields["hostHoles"], path + ".hostHoles", fastener);
            var moduleHoles = Holes(fields["moduleHoles"], path + ".moduleHoles", fastener);
            if (hostHoles.Length != moduleHoles.Length)
                throw MountError(path, "mounting patterns have different hole counts");

            var frame = nodes[module.Namespace + "_MountFrame"];
            var matrix = KinematicPoses.Orientation(frame);
            double inclination = Math.Acos(Math.Clamp(matrix[10], -1, 1)) * (180 / Math.PI);
            if (inclination > angle || Math.Abs(frame.Origin[2]) > seat)
                throw MountError(path, "mounting faces exceed seat or angular tolerance");

            if (fastener != null && inclination > 1e-6)
                throw MountError(path, "fastener clearance requires parallel mounting faces");

            var used = new HashSet<int>();
            double? minFastenerMarginMm = null;
            double maxFitErrorMm = 0, maxSeatErrorMm = Math.Abs(frame.Origin[2]);
            foreach (var hole in moduleHoles)
            {
                double x = matrix[0] * hole.X + matrix[1] * hole.Y + frame.Origin[0];
                double y = matrix[4] * hole.X + matrix[5] * hole.Y + frame.Origin[1];
                double z = matrix[8] * hole.X + matrix[9] * hole.Y + frame.Origin[2];
                var matches = hostHoles.Select((target, index) => (Index: index,
                    Error: double.Hypot(target.X - x, target.Y - y))).Where(match => match.Error <= fit).ToArray();
                if (matches is not [var matched] || !used.Add(matched.Index))
                    throw MountError(path, "mounting hole has no unique counterpart within tolerance");
                if (fastener is double diameter)
                {
                    var counterpart = hostHoles[matched.Index];
                    // The specified fastener may float in two coaxially oriented through-holes.
                    double margin = (hole.Diameter + counterpart.Diameter) / 2 - diameter - matched.Error;
                    if (margin < 0) throw MountError(path, "fastener does not clear both hole openings");
                    minFastenerMarginMm = Math.Min(minFastenerMarginMm ?? margin, margin);
                }
                maxFitErrorMm = Math.Max(maxFitErrorMm, matched.Error);
                maxSeatErrorMm = Math.Max(maxSeatErrorMm, Math.Abs(z));
            }
            if (maxSeatErrorMm > seat) throw MountError(path, "hole locations exceed seat tolerance");
            report.Add(new { link.Host, module = module.Namespace, link.Mount, payload, capacity, inclination,
                maxFitErrorMm, maxSeatErrorMm, minFastenerMarginMm });
        }
        if (constraints.Count != 0)
            throw MountError(constraints.Keys.First().ToString(), "specification does not refer to an assembled connection");
        return new
        {
            schema = "mm.checked-equipment-cell/1", mountingChecks = report,
            draftArguments = new { definition = result.Definition },
            recipe = new { name, group, modules, mounting, links }
        };
    }

    private static string RequiredText(JsonElement item, string key) =>
        KinematicTree.ReadText(item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
            ? value : default, "mounting." + key);

    private static (double X, double Y, double Diameter)[] Holes(JsonElement value, string path, double? fastener)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 64)
            throw MountError(path, "expected 1 to 64 hole centers");
        var holes = value.EnumerateArray().Select(center =>
        {
            if (center.ValueKind != JsonValueKind.Array || center.GetArrayLength() != (fastener == null ? 2 : 3))
                throw MountError(path, fastener == null ? "expected [X,Y] in millimeters" : "expected [X,Y,diameter] in millimeters");
            double diameter = fastener == null ? 0 : Positive(center[2], path + ".diameter");
            if (fastener is double required && diameter < required)
                throw MountError(path, "hole diameter is smaller than the fastener");
            return (X: Finite(center[0], path), Y: Finite(center[1], path), Diameter: diameter);
        }).ToArray();
        if (holes.Select(hole => (hole.X, hole.Y)).Distinct().Count() != holes.Length)
            throw MountError(path, "duplicate hole center");
        return holes;
    }

    private static double Positive(JsonElement value, string path)
    {
        double number = Finite(value, path);
        return number > 0 ? number : throw MountError(path, "expected a positive value");
    }

    private static double Nonnegative(JsonElement value, string path)
    {
        double number = Finite(value, path);
        return number >= 0 ? number : throw MountError(path, "expected a nonnegative value");
    }

    private static double Finite(JsonElement value, string path) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number) && double.IsFinite(number)
            ? number : throw MountError(path, "expected a finite number");

    private static McpException MountError(string path, string message) =>
        new($"EQUIPMENT_MOUNT: {path}: {message}");
}
