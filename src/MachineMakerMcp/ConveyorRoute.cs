using System.Text.Json;
using System.Xml;

namespace MachineMakerMcp;

internal static class ConveyorRoute
{
    private const double PositionTolerance = 1e-5;
    private const double YawTolerance = 1e-6;
    private const double DegreesToRadians = Math.PI / 180;

    internal readonly record struct Point(double X, double Y, double Z)
    {
        internal double[] Coordinates => [X, Y, Z];
        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    }

    internal readonly record struct Frame(Point Center, double Yaw, double Pitch)
    {
        internal Point CrossSection(double lateral, double up)
        {
            var (sinYaw, cosYaw) = Math.SinCos(Yaw);
            // End profiles stay vertical on an incline, so the frame depth does not fold back at a tight transition.
            return Center + new Point(cosYaw * lateral, sinYaw * lateral, up);
        }
    }

    internal sealed record Section(string Id, string Name, string InletId, string OutletId, string Kind, Point Position,
        double Yaw, double PathLength, double Width, double Radius, double Sweep, double Rise,
        double Transition, double Grade, double RollerDiameter, double RollerPitch)
    {
        internal (Point Position, double Yaw) Outlet
        {
            get
            {
                var (center, yaw, _) = At(PathLength);
                var (sin, cos) = Math.SinCos(Yaw);
                return (Position + new Point(center.X * cos - center.Y * sin, center.X * sin + center.Y * cos, center.Z),
                    Math.IEEERemainder(Yaw + yaw, Math.Tau));
            }
        }

        internal Frame At(double s)
        {
            if (Kind == "curvedBelt")
            {
                double angle = Math.CopySign(s / Radius, Sweep);
                double halfSine = Math.Sin(angle / 2);
                return new(new(-Math.CopySign(2 * Radius * halfSine * halfSine, Sweep),
                    Radius * Math.Sin(Math.Abs(angle)), 0), angle, 0);
            }
            if (Grade == 0) return new(new(0, s, 0), 0, 0);

            double entry = Math.Min(Transition, s);
            double middle = Math.Clamp(s - Transition, 0, PathLength - 2 * Transition);
            double exit = Math.Max(0, s - (PathLength - Transition));
            double entryPitch = Grade * entry / Transition;
            double pitch = exit > 0 ? Grade * (1 - exit / Transition) : entryPitch;
            var center = Travel(entry, 0, entryPitch) + Travel(middle, Grade, Grade) + Travel(exit, Grade, pitch);
            return s == PathLength ? new(center with { Z = Rise }, 0, 0) : new(center, 0, pitch);
        }
    }

    internal static Section[] Read(ConveyorWorker.Job job)
    {
        var source = job.Definition;
        if (string.IsNullOrWhiteSpace(job.Caption) || job.Caption.Length > 128 || job.Caption.Any(char.IsControl) ||
            source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number != 1 ||
            !source.TryGetProperty("sections", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() is < 1 or > 128 || source.GetRawText().Length > 1024 * 1024)
            throw new InvalidDataException(ConveyorWorker.InputError);
        VerifyXml(job.Caption);
        VerifyObject(source, "definition");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var route = new List<Section>(items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
        {
            VerifyObject(item, "section");
            string id = UniqueId(item, "id");
            string name = item.TryGetProperty("name", out var caption) && caption.ValueKind == JsonValueKind.String
                ? caption.GetString()! : id;
            if (name.Length > 128 || item.TryGetProperty("name", out var label) && label.ValueKind != JsonValueKind.String)
                throw Error(id + ".name");
            VerifyXml(name);
            string inlet = UniqueId(item, "inletId"), outlet = UniqueId(item, "outletId");
            string kind = Text(item, "kind");
            double length = Number(item, "length", 2000), width = Number(item, "width", 400);
            double radius = Number(item, "radius", 1000), sweep = Number(item, "sweepDegrees", 90);
            double rise = Number(item, "rise", 400), transition = Number(item, "transitionLength", 200);
            double diameter = Number(item, "rollerDiameter", 50), pitch = Number(item, "rollerPitch", 75);
            if (width is < 1 or > 100_000) throw Error(id + ".width");
            if (kind == "curvedBelt" && (radius <= width / 2 + 30 || Math.Abs(sweep) is < .001 or >= 360))
                throw Error(id + ".radius/sweepDegrees");
            double pathLength = kind == "curvedBelt" ? radius * (Math.Abs(sweep) * DegreesToRadians) : length;
            if (pathLength is < 1 or > 1_000_000) throw Error(id + ".length");
            double grade = kind switch
            {
                "straightBelt" or "curvedBelt" => 0,
                "inclinedBelt" => InclineGrade(id, pathLength, transition, rise),
                "roller" when diameter >= 1 && pitch >= diameter && pitch <= pathLength && pathLength / pitch <= 2048 => 0,
                _ => throw Error(id + ".kind/rollerPitch/rollerDiameter")
            };
            if (!item.TryGetProperty("start", out var start)) throw Error(id + ".start");
            VerifyObject(start, id + ".start");
            var position = Vector(start, "position", 3);
            var rotation = Vector(start, "rotation", 4);
            if (position.Any(p => Math.Abs(p) > 10_000_000) || Math.Abs(rotation[0]) > 1e-10 ||
                Math.Abs(rotation[1]) > 1e-10 || Math.Abs(rotation.Sum(q => q * q) - 1) > 1e-10 ||
                position[2] + (kind == "inclinedBelt" ? Math.Min(0, rise) : 0) < 60)
                throw Error(id + ".start: требуется горизонтальный кватернион и высота поверхности от 60 мм.");
            double yaw = Math.IEEERemainder(2 * Math.Atan2(rotation[2], rotation[3]), Math.Tau);
            route.Add(new(id, name, inlet, outlet, kind, new(position[0], position[1], position[2]), yaw,
                pathLength, width, radius, sweep, rise, transition, grade, diameter, pitch));
        }

        var byId = route.ToDictionary(section => section.Id, StringComparer.Ordinal);
        var successor = new Dictionary<string, string>(StringComparer.Ordinal);
        var incoming = new HashSet<string>(StringComparer.Ordinal);
        int deviceCount = 0;
        foreach (var item in Collection("connections"))
        {
            string id = UniqueId(item, "id");
            if (!byId.TryGetValue(Text(item, "fromSectionId"), out var from) ||
                !byId.TryGetValue(Text(item, "toSectionId"), out var to) || from == to ||
                from.OutletId != Text(item, "fromPortId") || to.InletId != Text(item, "toPortId") ||
                !successor.TryAdd(from.Id, to.Id) || !incoming.Add(to.Id))
                throw Error(id + ": соедините выход и вход двух разных секций без разветвлений и слияний.");
            var (end, endYaw) = from.Outlet;
            if (double.Hypot(double.Hypot(end.X - to.Position.X, end.Y - to.Position.Y), end.Z - to.Position.Z) > PositionTolerance ||
                Math.Abs(Math.IEEERemainder(endYaw - to.Yaw, Math.Tau)) > YawTolerance ||
                Math.Abs(from.Width - to.Width) > PositionTolerance)
                throw Error(id + ": выход и вход должны совпадать по положению, ориентации и ширине.");
        }
        int visited = 0;
        foreach (var start in route.Where(section => !incoming.Contains(section.Id)))
            for (string? section = start.Id; section != null; section = successor.GetValueOrDefault(section)) visited++;
        if (visited != route.Count) throw Error("connections: замкнутые маршруты не поддерживаются.");

        foreach (string key in ConveyorWorker.MetadataOnly)
            foreach (var item in Collection(key))
            {
                string id = UniqueId(item, "id");
                if (key != "drives" && !byId.ContainsKey(Text(item, "sectionId"))) throw Error(id + ".sectionId");
            }
        return route.ToArray();

        string UniqueId(JsonElement node, string key)
        {
            string id = Text(node, key);
            if (!ids.Add(id)) throw Error("Повторяющийся ID " + id);
            return id;
        }

        IEnumerable<JsonElement> Collection(string key)
        {
            if (!source.TryGetProperty(key, out var value)) yield break;
            if (value.ValueKind != JsonValueKind.Array || (deviceCount += value.GetArrayLength()) > 4096) throw Error(key);
            foreach (var item in value.EnumerateArray())
            {
                VerifyObject(item, key);
                yield return item;
            }
        }
    }

    private static Point Travel(double length, double startAngle, double endAngle)
    {
        double half = (endAngle - startAngle) / 2;
        double chord = length * (half == 0 ? 1 : Math.Sin(half) / half);
        var (sin, cos) = Math.SinCos((startAngle + endAngle) / 2);
        return new(0, chord * cos, chord * sin);
    }

    private static double InclineGrade(string id, double length, double transition, double rise)
    {
        if (transition <= 0 || transition > length / 2) throw Error(id + ".transitionLength");
        double target = Math.Abs(rise), middle = length - 2 * transition;
        double low = 0, high = Math.PI / 2;
        double Height(double angle) => 2 * Travel(transition, 0, angle).Z + middle * Math.Sin(angle);
        if (target >= Height(high)) throw Error(id + ".rise: уклон недостижим на заданном ходе.");
        if (target == 0) return 0;
        for (int i = 0; i < 60; i++)
        {
            double candidate = (low + high) / 2;
            if (Height(candidate) < target) low = candidate;
            else high = candidate;
        }
        return Math.CopySign((low + high) / 2, rise);
    }

    private static void VerifyObject(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Error(path);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!keys.Add(property.Name)) throw Error(path + "." + property.Name);
    }

    private static void VerifyXml(string text)
    {
        try { _ = XmlConvert.VerifyXmlChars(text); }
        catch (XmlException) { throw Error("Недопустимый символ в названии."); }
    }

    private static string Text(JsonElement node, string key) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 and <= 128 } text && !string.IsNullOrWhiteSpace(text) ? text : throw Error(key);

    private static double[] Vector(JsonElement node, string key, int length) =>
        node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == length
            ? value.EnumerateArray().Select(v => Number(v, key)).ToArray() : throw Error(key);

    private static double Number(JsonElement node, string key, double defaultValue) =>
        node.TryGetProperty(key, out var value) ? Number(value, key) : defaultValue;

    private static double Number(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && double.IsFinite(n) ? n : throw Error(key);

    private static InvalidDataException Error(string details) => new(ConveyorWorker.InputError + ": " + details);
}
