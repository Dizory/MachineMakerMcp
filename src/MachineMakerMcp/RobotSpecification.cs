using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_robot_spec", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Прочитать штатный Generic Robot JSON или robot.mcp.json по SHA-256 и вернуть specification для create_robot_spec.")]
    public static async Task<string> InspectRobotSpec(string path, string sourceSha256, CancellationToken cancellationToken)
    {
        var bytes = await Snapshot(path, sourceSha256, cancellationToken, ".json", limit: 1024 * 1024);
        try
        {
            ReadOnlyMemory<byte> json = bytes;
            if (bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
            using var document = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false, MaxDepth = 32 });
            var input = document.RootElement;
            if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.String || !input.TryGetProperty("version", out _))
                throw new McpException("ROBOT_SPEC_INVALID: exchange file requires format and version");
            if (format.GetString() == "explicit-robot-axis-spec")
            {
                var result = KinematicRobotAxisSpec.Create(input);
                result["sourceSha256"] = Hash(bytes);
                return result.ToJsonString();
            }
            var specification = RobotSpecification.Validate(input);
            RobotSpecification.Compare(specification, RobotSpecification.Canonical(specification), out var adjustedJoints);
            return JsonSerializer.Serialize(new
            {
                schema = "mm.robot-spec/1", outputFormat = "genericRobot", sourceSha256 = Hash(bytes),
                specification, adjustedJoints, nativeGenericRobotSpec = true, editorVerified = false
            });
        }
        catch (JsonException ex) { throw new McpException("ROBOT_SPEC_INVALID: " + ex.Message); }
    }

    [McpServerTool(Name = "create_robot_spec", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать JSON для загрузки параметров Generic Robot того же класса в MachineMaker " +
        "или подготовить явное дерево для Robot4Axes и Robot5Axes. " +
        "Четырёхосевой Generic Robot поддерживает конкретные классы Scara4Axes и Palletizing.")]
    public static string CreateRobotSpec(
        [Description("Объект {name, class, brand?, model?, plane?:ZX|ZY, baseAtJ2?, joints?, dimensions?, inverted?, base?, tcp?, output?}. " +
            "class: Robot6Axes, Robot6AxesHeavyDuty, Robot6AxesFlexibleHeavyDuty, Cobot6Axes, Cobot7Axes, Scara4Axes или Palletizing. " +
            "joints в порядке осей класса, каждый {axis:{point:[x,y,z],direction:[x,y,z]},min,max,home?,designTime?,limits?}. " +
            "Координаты от базы в мм, направления со знаком, ходы в градусах или мм. tcp — правила MM19 " +
            "{basedOn?,convention?,additional?,captions?,axes?}. Допустим повторный ввод specification из ответа. " +
            "Сверьте adjustedJoints и specification перед импортом. Для explicitTree: " +
            "{name,class:Robot4Axes|Robot5Axes,base?,joints,flange:{point,rotation?,image?},tcp?}. " +
            "В этом режиме base, flange и tcp имеют формат generate_robot_layout, joint допускает kind (rotary или linear), " +
            "address и другие параметры оси из generate_robot_layout. " +
            "Специализированный явный профиль задаётся как {name,class,setup,robotProfile?,robotInput?}, " +
            "где setup соответствует generate_specialized_robot_layout. В обоих явных режимах допускаются robotInput и " +
            "controllerProfile:{controller,mapping} из map_robot_controller_coordinates.")]
        JsonElement specification,
        CancellationToken cancellationToken = default,
        [Description("genericRobot (по умолчанию) сохраняет штатный JSON. explicitTree возвращает draftArguments для Robot4Axes или Robot5Axes.")]
        string outputFormat = "genericRobot",
        [Description("Сохранить переносимое описание explicitTree в JSON-файл MCP.")] bool writeExchangeFile = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (outputFormat == "explicitTree")
        {
            var result = KinematicRobotAxisSpec.Create(specification);
            if (!writeExchangeFile) return result.ToJsonString();
            var bytes = Encoding.UTF8.GetBytes(result["specification"]!.ToJsonString());
            string sha256 = Hash(bytes);
            var exchangeDirectory = StepImageDirectory.CreateKinematicDraft();
            try
            {
                const string fileName = "robot.mcp.json";
                exchangeDirectory.Write(fileName, bytes, sha256);
                result["path"] = Path.Combine(exchangeDirectory.Path, fileName);
                result["sha256"] = sha256;
                return result.ToJsonString();
            }
            catch { exchangeDirectory.Cleanup(); throw; }
        }
        if (writeExchangeFile) throw new McpException("ROBOT_SPEC_INVALID: writeExchangeFile requires explicitTree");
        if (outputFormat != "genericRobot") throw new McpException("ROBOT_SPEC_INVALID: outputFormat");
        var input = RobotSpecification.Validate(specification);
        var saved = RobotSpecification.Canonical(input);
        RobotSpecification.Compare(input, saved, out var changes);
        var directory = StepImageDirectory.CreateKinematicDraft();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(saved.GetRawText());
            string sha256 = Hash(bytes);
            directory.Write("robot.json", bytes, sha256);
            return JsonSerializer.Serialize(new
            {
                schema = "mm.robot-spec/1", path = Path.Combine(directory.Path, "robot.json"),
                sha256, specification = saved, adjustedJoints = changes, standalone = true,
                machineCoreVerified = false, editorVerified = false, camVerified = false
            });
        }
        catch { directory.Cleanup(); throw; }
    }
}

internal static class RobotSpecification
{
    internal const string ReadError = "ROBOT_SPEC_READBACK_FAILED";
    private const string InputError = "ROBOT_SPEC_INVALID";
    private static readonly string[] Classes = ["Robot6Axes", "Robot6AxesHeavyDuty", "Robot6AxesFlexibleHeavyDuty",
        "Cobot6Axes", "Cobot7Axes", "Scara4Axes", "Palletizing"];
    private static readonly string[] Brands = ("Abb AIM AITRON Annin Aubo Auctech Autonox Baykal Borunte CGXi Chaifu Cloos Comau " +
        "CRP Denso Dobot Doosan Efort Eidos Elite Epson Estun Ever EVS Fairino Fanuc Flexiv GSK Hans Hanwha Hiwin HSR Hyundai Igm " +
        "IIMT Jaka JHY INOVANCE Kawasaki Kuka LNC MABI Manutec Mitsubishi Motoman MOKA Nachi Newker Omron OTC_Daihen Panasonic " +
        "Rainbow Regal ROBOPRO ROKAE Rozum Siasun Staubli STEP SunLiFia Techman Tormach Toshiba Turin uFactory Universal").Split(' ');
    private static readonly string[] RotationOrders = ["XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX", "XYX", "XZX", "YXY", "YZY", "ZXZ", "ZYZ"];

    internal static JsonElement Validate(JsonElement input)
    {
        static void Require(bool ok, string field)
        {
            if (!ok) throw new McpException(InputError + ": " + field);
        }
        static double Number(JsonElement e, double? fallback = null)
        {
            if (e.ValueKind == JsonValueKind.Undefined && fallback.HasValue) return fallback.Value;
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out var n) || !float.IsFinite((float)n))
                throw new McpException(InputError + ": expected a finite number");
            return n;
        }
        static void Vector(JsonElement e, bool direction = false)
        {
            Require(e.ValueKind == JsonValueKind.Array && e.GetArrayLength() == 3, "XYZ");
            var values = e.EnumerateArray().Select(v => Number(v)).ToArray();
            if (direction) Require(values.Sum(v => v*v) >= 1e-18, "zero direction");
        }
        static string Text(JsonElement e, int maxLength = 128)
        {
            Require(e.ValueKind == JsonValueKind.String && e.GetString()!.Length <= maxLength &&
                !e.GetString()!.Any(char.IsControl), "text");
            return e.GetString()!;
        }
        var fields = KinematicTree.Fields(input, "specification", "format", "version", "class", "name", "brand", "model",
            "plane", "baseAtJ2", "joints", "tcp", "dimensions", "inverted", "base", "output");
        bool Has(string key) => fields[key].ValueKind != JsonValueKind.Undefined;
        Require(!Has("format") || Text(fields["format"]) == "generic-robot-spec", "format");
        Require(!Has("version") || fields["version"].ValueKind == JsonValueKind.Number &&
            fields["version"].TryGetInt32(out int version) && version == 1, "version");
        string requestedClass = Has("class") ? Text(fields["class"]) : "Robot6Axes";
        if (requestedClass.Equals("Robot4Axes", StringComparison.OrdinalIgnoreCase) ||
            requestedClass.Equals("Robot5Axes", StringComparison.OrdinalIgnoreCase))
            throw new McpException($"ROBOT_SPEC_ABSTRACT_CLASS: {requestedClass}. Use outputFormat=explicitTree.");
        if (requestedClass.Equals("Delta", StringComparison.OrdinalIgnoreCase))
            throw new McpException("ROBOT_SPEC_DELTA_UNSUPPORTED: MachineMaker 19 has no Generic Robot joint-axis or dimension contract for Delta.");
        string robotClass = Classes.SingleOrDefault(value => value.Equals(requestedClass, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException(InputError + ": class");
        if (Has("name")) Text(fields["name"]);
        foreach (var key in new[] { "brand", "model" }) if (Has(key)) Text(fields[key]);
        Require(!Has("plane") || Text(fields["plane"]).ToUpperInvariant() is "ZX" or "ZY", "plane");
        Require(!Has("baseAtJ2") || fields["baseAtJ2"].ValueKind is JsonValueKind.True or JsonValueKind.False, "baseAtJ2");
        if (Has("base")) PathReferences(fields["base"], "base", "mesh");
        if (Has("output")) PathReferences(fields["output"], "output", "mmm", "scheme");
        if (Has("tcp"))
        {
            var tcp = KinematicTree.Fields(fields["tcp"], "tcp", "basedOn", "convention", "additional", "captions", "axes");
            string? brand = tcp["basedOn"].ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Text(tcp["basedOn"]);
            Require(string.IsNullOrEmpty(brand) || Brands.Contains(brand, StringComparer.OrdinalIgnoreCase), "tcp.basedOn");
            string? convention = tcp["convention"].ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : Text(tcp["convention"]);
            bool vector = convention?.Equals("AxisAngleRad", StringComparison.OrdinalIgnoreCase) == true ||
                convention?.Equals("AxisAngleDeg", StringComparison.OrdinalIgnoreCase) == true;
            string? order = vector ? "XYZ" : convention is { Length: 8 } ? convention[5..].ToUpperInvariant() : null;
            Require(convention == null || vector || (convention.StartsWith("Euler", StringComparison.OrdinalIgnoreCase) ||
                convention.StartsWith("Fixed", StringComparison.OrdinalIgnoreCase)) && RotationOrders.Contains(order), "tcp.convention");
            foreach (var (key, value) in tcp)
            {
                if (value.ValueKind == JsonValueKind.Undefined || value.ValueKind == JsonValueKind.Null && key is "basedOn" or "convention") continue;
                if (key == "additional")
                {
                    Vector(value);
                    Require(value.EnumerateArray().All(v => Math.Abs(Number(v) / 90 - Math.Round(Number(v) / 90)) <= 1e-9),
                        "tcp.additional must use quarter turns");
                }
                else if (key is "captions" or "axes")
                {
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3, key);
                    var entries = value.EnumerateArray().Select(entry => Text(entry)).ToArray();
                    if (key == "axes")
                        Require(entries.All(axis => axis is "X" or "Y" or "Z" or "-X" or "-Y" or "-Z") &&
                            (vector ? entries.SequenceEqual(new[] { "X", "Y", "Z" }) : order == null ||
                                entries.Select(axis => axis[^1]).Order().SequenceEqual(order.Order())), key);
                }
                else Text(value);
            }
        }
        int expected = robotClass switch { "Palletizing" or "Scara4Axes" => 4, "Cobot7Axes" => 7, _ => 6 };
        var joints = fields["joints"];
        Require(!Has("joints") || joints.ValueKind == JsonValueKind.Array &&
            (joints.GetArrayLength() == 0 || joints.GetArrayLength() == expected), "expected " + expected + " joints");
        var dimensions = fields["dimensions"];
        if (Has("dimensions"))
        {
            Require(dimensions.ValueKind == JsonValueKind.Object, "dimensions");
            foreach (var dimension in dimensions.EnumerateObject()) Number(dimension.Value);
        }
        if (joints.ValueKind != JsonValueKind.Array || joints.GetArrayLength() == 0)
        {
            string[] names = robotClass switch
            {
                "Robot6Axes" or "Robot6AxesHeavyDuty" or "Robot6AxesFlexibleHeavyDuty" =>
                    ["A12X", "A12Z", "A23Z", "A34Z", "A35X", "A14Y", "A56X"],
                "Scara4Axes" => ["H1", "L1", "L2", "H2"],
                _ => []
            };
            Require(names.Length > 0 && dimensions.ValueKind == JsonValueKind.Object &&
                names.All(name => dimensions.TryGetProperty(name, out _)), "expected joints or all named dimensions for " + robotClass);
        }
        if (Has("inverted"))
        {
            var inverted = fields["inverted"];
            Require(inverted.ValueKind == JsonValueKind.Array && inverted.GetArrayLength() <= expected &&
                inverted.EnumerateArray().All(item => item.ValueKind is JsonValueKind.True or JsonValueKind.False), "inverted");
        }
        var source = JsonNode.Parse(input.GetRawText(), documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
        var sourceJoints = source["joints"]?.AsArray();
        for (int i = 0; i < (sourceJoints?.Count ?? 0); i++)
        {
            var j = KinematicTree.Fields(joints[i], "joint", "axis", "min", "max", "home", "designTime", "limits", "mesh");
            var axis = KinematicTree.Fields(j["axis"], "axis", "point", "direction");
            Vector(axis["point"]);
            Vector(axis["direction"], true);
            double min = Number(j["min"], -180), max = Number(j["max"], 180);
            Number(j["home"], 0);
            Number(j["designTime"], 0);
            Require(j["limits"].ValueKind is JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False, "limits");
            Require(min <= max, "joint limits");
            if (j["mesh"].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) Text(j["mesh"], 4096);
            sourceJoints![i]!["min"] ??= JsonValue.Create(min);
            sourceJoints[i]!["max"] ??= JsonValue.Create(max);
        }
        source["format"] = "generic-robot-spec";
        source["version"] = 1;
        source["class"] = robotClass;
        if (Has("plane")) source["plane"] = Text(fields["plane"]).ToUpperInvariant();
        return JsonSerializer.SerializeToElement(source);

        static void PathReferences(JsonElement value, string context, params string[] keys)
        {
            foreach (var field in KinematicTree.Fields(value, context, keys).Values)
                if (field.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) Text(field, 4096);
        }
    }

    internal static void Compare(JsonElement request, JsonElement saved, out int[] adjusted)
    {
        if (!request.TryGetProperty("joints", out var before)) { adjusted = []; return; }
        var after = saved.GetProperty("joints");
        if (new[] { "class", "name", "plane", "baseAtJ2" }.Any(k => request.TryGetProperty(k, out var original) &&
                (!saved.TryGetProperty(k, out var field) || !JsonElement.DeepEquals(original, field))) ||
            before.GetArrayLength() != after.GetArrayLength()) throw new McpException(ReadError);
        var differences = new List<int>();
        for (int i = 0; i < before.GetArrayLength(); i++)
        {
            double Read(JsonElement joint, string field) => joint.TryGetProperty(field, out var value) ? value.GetDouble() : 0;
            bool Limited(JsonElement joint) => !joint.TryGetProperty("limits", out var value) || value.GetBoolean();
            if (Limited(before[i]) != Limited(after[i]) ||
                new[] { "min", "max", "home" }.Any(k => (float)Read(before[i], k) != (float)Read(after[i], k)))
                throw new McpException(ReadError);
            // The editor can rotate the downstream chain into its canonical pose,
            // compensating for the move in the joint's design coordinate.
            if ((float)Read(before[i], "designTime") != (float)Read(after[i], "designTime") ||
                new[] { "point", "direction" }.Any(k => Enumerable.Range(0, 3).Any(d =>
                Math.Abs(before[i].GetProperty("axis").GetProperty(k)[d].GetDouble() -
                         after[i].GetProperty("axis").GetProperty(k)[d].GetDouble()) > 1e-7)))
                differences.Add(i + 1);
        }
        adjusted = differences.ToArray();
    }

    internal static JsonElement Canonical(JsonElement input)
    {
        var spec = JsonNode.Parse(input.GetRawText())!.AsObject();
        if (spec["joints"] is not JsonArray { Count: > 0 }) return input;
        var joints = spec["joints"]!.AsArray();
        var points = joints.Select(n => n!["axis"]!["point"]!.Deserialize<double[]>()!).ToArray();
        var axes = joints.Select(n => Unit(n!["axis"]!["direction"]!.Deserialize<double[]>()!)).ToArray();
        double[] up = [0,0,1];
        double[] Span(int from, int to) => Sub(points[to], points[from]);
        double[] Nearest(double[] reference, int axis) => Mul(reference, Dot(reference, axes[axis]) < 0 ? -1 : 1);

        // Align projected vectors in the plane normal to a joint. Carry every
        // downstream point and direction through the same rigid transformation.
        void Align(int i, double[] a, double[] b)
        {
            var n = axes[i];
            var left = Cross(n, a);
            var right = Cross(n, b);
            if (Dot(left, left) < 1e-18 || Dot(right, right) < 1e-18) return;
            Rotate(i, Math.Atan2(Dot(n, Cross(left, right)), Dot(left, right)) * 180 / Math.PI);
        }
        void Rotate(int i, double degrees)
        {
            if (Math.Abs(degrees) <= 1e-12) return;
            var (sin, cos) = Math.SinCos(degrees * Math.PI / 180);
            var axis = axes[i];
            double[] R(double[] v) => Add(Add(Mul(v, cos), Mul(Cross(axis, v), sin)), Mul(axis, Dot(v, axis)*(1-cos)));
            for (int j = i + 1; j < joints.Count; j++)
            {
                points[j] = Add(points[i], R(Span(i, j)));
                axes[j] = Unit(R(axes[j]));
            }
            joints[i]!["designTime"] = (joints[i]!["designTime"]?.GetValue<double>() ?? 0) + degrees;
        }
        switch (input.GetProperty("class").GetString())
        {
            case "Robot6Axes" or "Robot6AxesHeavyDuty" or "Robot6AxesFlexibleHeavyDuty":
                Align(1, Span(1,2), up);
                var wrist = Unit(Cross(up, axes[2]));
                if (Dot(wrist, Span(2, 4)) < 0) wrist = Mul(wrist, -1);
                Align(2, axes[3], Nearest(wrist, 3));
                Align(3, axes[4], Nearest(axes[1], 4));
                Align(4, axes[5], Nearest(axes[3], 5));
                break;
            case "Cobot6Axes":
                Align(1, Span(1,2), up);
                Align(2, Span(2,3), up);
                Align(3, axes[4], Nearest(up, 4));
                if (points[5][2] < points[4][2] - 1e-9) Rotate(3, 180);
                break;
            case "Cobot7Axes":
                Align(1, Span(1,3), up);
                Align(3, Span(3,5), up);
                Align(5, axes[6], Nearest(up, 6));
                break;
        }
        for (int i = 0; i < joints.Count; i++)
            joints[i]!["axis"] = JsonSerializer.SerializeToNode(new { point = points[i], direction = axes[i] });
        return Validate(JsonSerializer.SerializeToElement(spec));
    }

    private static double Dot(double[] a, double[] b) => a[0]*b[0]+a[1]*b[1]+a[2]*b[2];
    private static double[] Cross(double[] a, double[] b) =>
        [a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]];
    private static double[] Mul(double[] v, double k) => [v[0]*k,v[1]*k,v[2]*k];
    private static double[] Unit(double[] v) => Dot(v,v) == 0 ? [0,0,0] : Mul(v,1/Math.Sqrt(Dot(v,v)));
    private static double[] Sub(double[] a, double[] b) => [a[0]-b[0],a[1]-b[1],a[2]-b[2]];
    private static double[] Add(double[] a, double[] b) => [a[0]+b[0],a[1]+b[1],a[2]+b[2]];
}
