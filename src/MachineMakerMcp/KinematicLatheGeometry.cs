using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_lathe_geometry", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Построить размерную модель токарного станка по одной из семи компоновок generate_lathe_layout. " +
        "Создаёт новые локальные OSD и возвращает draftArguments для create_kinematic_draft. Упрощённая геометрия, " +
        "положения и ходы требуется сверить с чертежом. Файлы пользователя не открываются.")]
    public static Task<string> GenerateLatheGeometry(
        [Description("Название нового станка.")] string name,
        [Description("ID из generate_lathe_layout, например LatheMillingMachine_ZX_Turret_B_Tailstock.")] string layout,
        [Description("Размеры в мм: centerDistance, centerHeight, bedWidth, bedHeight, spindleDiameter, spindleLength, " +
            "chuckDiameter, chuckLength, boreDiameter, gripDiameter, turretRadius, turretThickness, radialClearance. " +
            "Также jawCount (2–8), stations (2–240) и jawTravel (радиальный ход одного кулачка, 0 оставляет кулачки неподвижными, больше 0 добавляет ручные оси ChuckJaw и при наличии противошпинделя SubChuckJaw).")] JsonElement? dimensions = null,
        [Description("Правки ходов осей по адресам как в generate_lathe_layout.settings.axes.")] JsonElement? axes = null,
        CancellationToken cancellationToken = default) => Run(cancellationToken, () =>
            Task.FromResult(KinematicLatheLayouts.Geometry(name, layout, dimensions, axes, cancellationToken)));
}

internal static partial class KinematicLatheLayouts
{
    private static McpException DimensionError(string key) => new("LATHE_GEOMETRY_DIMENSIONS: " + key);

    internal static object Geometry(string name, string layoutId, JsonElement? input, JsonElement? axes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var layout = Layouts.SingleOrDefault(x => x.Id == layoutId) ??
            throw new McpException("KINEMATIC_LATHE_LAYOUT: " + layoutId);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120) throw DimensionError("name");
        var fields = KinematicTree.Fields(input ?? JsonSerializer.SerializeToElement(new { }), "dimensions",
            "centerDistance", "centerHeight", "bedWidth", "bedHeight", "spindleDiameter", "spindleLength",
            "chuckDiameter", "chuckLength", "boreDiameter", "gripDiameter", "jawCount", "stations",
            "turretRadius", "turretThickness", "radialClearance", "jawTravel");
        var dimensions = new Dictionary<string, double>();
        double Read(string key, double fallback, double min = 1, double max = 100000)
        {
            double value = fields[key].ValueKind == JsonValueKind.Undefined ? fallback :
                KinematicSettings.Number(fields[key], "dimensions." + key);
            if (value < min || value > max) throw DimensionError(key);
            dimensions.Add(key, value);
            return value;
        }
        int Count(string key, int fallback, int maximum)
        {
            double value = Read(key, fallback, 2, maximum);
            return double.IsInteger(value) ? (int)value : throw DimensionError(key);
        }
        int stations = Count("stations", 12, 240), jaws = Count("jawCount", 3, 8);
        double chuck = Read("chuckDiameter", 210, 10)/2, nose = Read("chuckLength", 85);
        double spindle = Read("spindleDiameter", 2.4*chuck, 10)/2;
        double housing = Read("spindleLength", 320);
        double bore = Read("boreDiameter", Math.Min(chuck,spindle)*0.6, 0)/2;
        double grip = Read("gripDiameter", chuck*0.5, 1)/2;
        double travel = Read("jawTravel", 0, 0);
        if (bore >= Math.Min(chuck, spindle)) throw DimensionError("boreDiameter");
        if (grip >= 0.9*chuck) throw DimensionError("gripDiameter");
        double r = Read("turretRadius", 120, 10), t = Read("turretThickness", 65, 5);
        double gap = Read("radialClearance", Math.Max(chuck,spindle) + 35, 0);
        double x = gap+r;
        double h = Read("centerHeight", Math.Max(350,2*Math.Max(spindle,r)), Math.Max(spindle, r) + 0.6*r);
        double width = Read("bedWidth", Math.Max(950,2*(x+r+30)), 2*Math.Max(spindle,x+0.5*r));
        double baseHeight = Read("bedHeight", 180);
        double span = Read("centerDistance", 800, 2*(t+0.8*r));
        var origins = new Dictionary<string, double[]> { ["AxisZB"] = [0,0,span] };
        var rotations = new Dictionary<string, double[]>();
        var turrets = new Dictionary<string, object>();
        var limits = new Dictionary<string, object>();
        if (layout.HasSubSpindle)
        {
            origins["SubChuckMount"] = [0,0,0];
            rotations["SubChuckMount"] = [180,0,0];
        }
        void PlaceTurret(string suffix, int side, double z)
        {
            origins["AxisZ"+suffix] = [0,0,z];
            origins["AxisX"+suffix] = [side*x,0,0];
            origins["TurretMount"+suffix] = [0,0,0];
            origins["AxisT"+suffix] = [0,0,0];
            if (side < 0) rotations["TurretMount"+suffix] = [0,0,180];
            turrets["T"+suffix] = new { stations, radius = r };
            limits["Z"+suffix] = new { min = -z, max = span-z };
            limits["X"+suffix] = new { min = side > 0 ? -gap : -r, max = side > 0 ? r : gap };
            if (layout.HasY) limits["Y"+suffix] = new { min = -r/2, max = r/2 };
        }
        PlaceTurret(layout.Dual ? "1" : "", 1, span*(layout.Dual ? 0.25 : 0.5));
        if (layout.Dual) PlaceTurret("2", -1, 0.65*span);
        limits["ZB"] = new { min = -span, max = 0 };
        var changes = Map(axes ?? default, "axes");
        foreach (var (key, value) in changes)
        {
            var merged = limits.TryGetValue(key, out var existing)
                ? JsonSerializer.SerializeToNode(existing)!.AsObject() : new JsonObject();
            if (value.ValueKind != JsonValueKind.Object) throw DimensionError("axes." + key);
            foreach (var field in Map(value, "axes." + key)) merged[field.Key] = JsonNode.Parse(field.Value.GetRawText());
            limits[key] = merged;
        }
        var settings = JsonSerializer.SerializeToElement(new { name, origins, rotations, turrets, axes = limits });
        var definition = JsonNode.Parse(BuildLayout(layout, settings).GetRawText())!;
        var nodes = definition["nodes"]!.AsArray().ToDictionary(n => n!["id"]!.GetValue<string>(), n => n!);
        var directory = StepImageDirectory.Create(facets: true);
        var models = new List<object>();
        try
        {
            double[] frame = [0.26,0.34,0.42], slide = [0.56,0.66,0.73], steel = [0.74,0.77,0.8];
            void Put(string nodeId, double[] color, Action<KinematicSolidMesh> build)
            {
                token.ThrowIfCancellationRequested();
                var mesh = new KinematicSolidMesh();
                build(mesh);
                byte[] bytes = mesh.Encode(color, token);
                var osd = OsdExchange.Read(bytes, token, out _);
                string file = nodeId + ".osd", path = Path.Combine(directory.Path, file);
                string sha256 = OsdTools.Hash(bytes);
                directory.Write(file, bytes, sha256);
                nodes[nodeId]["image"] = JsonSerializer.SerializeToNode(new { path, sha256 });
                models.Add(new { nodeId, path, sha256, osd.min, osd.max, osd.surfaceVertices });
            }

            // The spindle face is the chuck datum. The bed top is at Y = -centerHeight.
            Put("Base", frame, m => m.Box([0,-h-baseHeight/2,span/2],
                [width,baseHeight,span+2*(housing+nose)]));
            void Housing(KinematicSolidMesh m)
            {
                m.Sleeve(spindle,-housing-nose,-nose,bore);
                m.Box([0,-(h+spindle)/2,-nose-housing/2],[1.6*spindle,h-spindle,housing]);
            }
            var jawCommands = new List<object>();
            void Chuck(string spindleId, string address, int channel)
            {
                double outer = chuck*0.95, depth = Math.Min(0.35*chuck,0.5*nose);
                double jawWidth = Math.Min(0.26*chuck,1.6*grip*Math.Sin(Math.PI/jaws));
                Put(spindleId, steel, m =>
                {
                    m.Sleeve(chuck,-nose,0,bore);
                    if (travel > 0) return;
                    for (int i = 0; i < jaws; i++)
                    {
                        double angle = Math.Tau*i/jaws;
                        var (s,c) = Math.SinCos(angle);
                        double center = (grip+outer)/2;
                        m.Box([center*c,center*s,depth/2],[outer-grip,jawWidth,depth],angle);
                    }
                });
                if (travel == 0) return;
                var spec = KinematicChuck.ReadDimensions(JsonSerializer.SerializeToElement(new
                {
                    bodyDiameter = 2*chuck, bodyLength = nose, boreDiameter = 2*bore, jawCount = jaws,
                    jawInnerRadius = grip, jawLength = outer-grip, jawWidth, jawHeight = depth, jawTravel = travel
                }));
                var parts = KinematicChuck.AddJaws(definition["nodes"]!.AsArray(), spindleId, spec, address, channel);
                foreach (var (jawId, angle, jaw) in parts)
                {
                    nodes.Add(jawId, jaw);
                    Put(jawId, steel, m => m.Box([0,0,0], [outer-grip,jawWidth,depth], angle));
                }
                jawCommands.Add(new { spindleId, address, channel, min = 0, max = travel, source = parts[0].Id });
            }
            Put("MainChuckMount", slide, Housing);
            Chuck("AxisC", "ChuckJaw", 1);
            if (layout.HasSubSpindle)
            {
                // Housing rides ZB but does not rotate with the counterspindle.
                Put("AxisZB", slide, m =>
                {
                    m.Sleeve(spindle,nose,nose+housing,bore);
                    m.Box([0,-(h+spindle)/2,nose+housing/2],[1.6*spindle,h-spindle,housing]);
                });
                Chuck("AxisC2", "SubChuckJaw", layout.Dual ? 2 : 1);
            }
            else
            {
                void Quill(KinematicSolidMesh m) => m.Sleeve(0.38*spindle,0,nose+housing*0.5);
                Put("AxisZB", slide, m =>
                {
                    m.Sleeve(spindle,nose,nose+housing,0.39*spindle);
                    m.Box([0,-(h+spindle)/2,nose+housing/2],[1.6*spindle,h-spindle,housing]);
                    if (!layout.HasQuill) Quill(m);
                });
                if (layout.HasQuill) Put("AxisL", steel, Quill);
            }

            void BuildTurret(string suffix, int side)
            {
                double pad = 0.16*r, depth = 0.7*r, z = t+depth/2;
                Put("AxisZ"+suffix, slide, m =>
                    m.Box([side*x/2,-h+pad/2,z],[x+r,pad,depth]));
                if (layout.HasY)
                    Put("AxisY"+suffix, frame, m =>
                        m.Box([side*x/2,-h+1.5*pad,z],[x+r,pad,depth]));
                double height = h-(layout.HasY ? 2 : 1)*pad;
                Put("AxisX"+suffix, slide, m =>
                    m.Box([0,(0.5*r-height)/2,z],[r,height+0.5*r,depth]));
                Put("AxisT"+suffix, [0.23,0.46,0.57], m =>
                {
                    m.Sleeve(r*0.86,0,t);
                    for (int i = 0; i < stations; i++)
                    {
                        // The first holder is on -X. The phase matters for odd station counts.
                        double angle = Math.PI + Math.Tau*i/stations;
                        var (s,c) = Math.SinCos(angle);
                        m.Box([0.93*r*c,0.93*r*s,0.5*t],
                            [0.14*r,Math.Min(0.32*r,1.45*r*Math.Sin(Math.PI/stations)),t], angle);
                    }
                });
            }
            BuildTurret(layout.Dual ? "1" : "", 1);
            if (layout.Dual) BuildTurret("2", -1);
            var result = definition.Deserialize<JsonElement>();
            _ = KinematicTree.ForPreview(result);
            return new
            {
                schema = "mm.lathe-geometry/1", layout = layout.Id, units = "mm", dimensions, folder = directory.Path,
                models, jawCommands, draftArguments = new { definition = result },
                notes = new[] { "Упрощённая параметрическая геометрия MCP. Сверьте установочные размеры и ходы по чертежу.",
                    "Торец основного патрона на Z=0, встречный торец или конец пиноли на Z=centerDistance в проектном положении.",
                    travel > 0 ? "Ход кулачка задаётся по радиусу. Проверка столкновений и движения не выполнялась." :
                        "Кулачки неподвижны относительно патрона. Проверка столкновений и движения не выполнялась." }
            };
        }
        catch
        {
            directory.Cleanup();
            throw;
        }
    }
}
