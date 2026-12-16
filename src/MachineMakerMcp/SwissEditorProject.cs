using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using static MachineMakerMcp.KinematicPoses;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string SwissProjectSchema = "mm.swiss-editor/1";
    private static readonly string[] SharedSwissAxes = ["X1", "Y1", "Z1", "C1", "X2", "Z2", "C2"];
    private sealed record SwissEditorProject(string Schema, Guid Master, string MasterSha256,
        Dictionary<string, string> Assets, Dictionary<string, Guid> Pages);

    [McpServerTool(Name = "create_swiss_editor_project", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить раздельную головку для правки осей в режиме Swiss MM19. " +
        "Создаёт основной XML с каналами, проект и отдельный штатный XML с одной B на каждую половину. " +
        "В редакторе открывайте только pages[].path. Вернуть правки через merge_swiss_editor_project.")]
    public static Task<string> CreateSwissEditorProject(
        [Description("Явное definition из generate_split_swiss_layout с гнёздами и двумя каналами.")] JsonElement definition,
        [Description("Максимальный диаметр в мм для рабочего файла Swiss.")] double maxD,
        [Description("Максимальная длина в мм для рабочего файла Swiss.")] double maxZ,
        [Description("Толщина блока осевого инструмента в мм.")] double thickness,
        [Description("Создать оболочки CH для основной модели.")] bool generateCh = false,
        [Description("Число оболочек на модель при generateCh, от 1 до 64.")] int chMaxHulls = 1,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var source = KinematicTree.ForPreview(definition, out var xml);
        var addresses = source.Nodes.Any(n => n.Address == "B") ? new[] { "B" } : ["B1", "B2"];
        var axes = source.Nodes.Where(n => n.IsMotion).ToArray();
        if (source.Group != "Swiss" || source.NativeSwiss ||
            !SharedSwissAxes.Concat(addresses).ToHashSet().SetEquals(axes.Select(n => n.Address!)) ||
            axes.Any(n => n.Id != "Axis" + n.Address || n.Unlimited || n.Drive != null) ||
            !xml.Descendants("SubMachinesList").Elements().Select(e => EditorTransferValue(e, "Channel"))
                .ToHashSet().SetEquals(["1", "2"]))
            throw SwissProjectError("SPLIT_LAYOUT");
        if (new[] { maxD, maxZ, thickness }.Any(v => !float.IsFinite((float)v) || v <= 0))
            throw SwissProjectError("DIMENSIONS");

        var root = StepImageDirectory.CreateKinematicDraft();
        var created = new List<StepImageDirectory> { root };
        try
        {
            async Task<JsonElement> Save(JsonElement input, StepImageDirectory dir, bool master) =>
                JsonSerializer.SerializeToElement(await WriteKinematicDraft(input, master && generateCh, false,
                    1, true, master ? chMaxHulls : 1, cancellationToken, dir, created), JsonSerializerOptions.Web);
            static Guid GuidOf(JsonElement saved) => Guid.ParseExact(saved.GetProperty("id").GetString()![3..], "N");
            var master = await Save(definition, root, true);
            var assets = new[] { "images", "hulls" }.SelectMany(key => master.GetProperty(key).EnumerateArray())
                .ToDictionary(file => file.GetProperty("model").GetString()!.Replace('\\', '/'),
                    file => file.GetProperty("sha256").GetString()!);
            var pages = new List<object>();
            var ids = new Dictionary<string, Guid>();
            foreach (string address in addresses)
            {
                var page = SwissPage(source, address, maxD, maxZ, thickness, out var native);
                var dir = root.CreateChild(address);
                created.Add(dir);
                var staging = StepImageDirectory.CreateKinematicDraft();
                try
                {
                    page["images"] = await SwissEditorImages.Bind(source, native, address, staging, cancellationToken);
                    var saved = await Save(JsonSerializer.SerializeToElement(page), dir, false);
                    ids.Add(address, GuidOf(saved));
                    pages.Add(new { address, editorAddress = "B", path = saved.GetProperty("path"),
                        sourceSha256 = saved.GetProperty("sourceSha256"), xmlType = saved.GetProperty("xmlType") });
                }
                finally { staging.Cleanup(); }
            }
            var project = new SwissEditorProject(SwissProjectSchema, GuidOf(master),
                master.GetProperty("sourceSha256").GetString()!, assets, ids);
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(project, JsonSerializerOptions.Web);
            string projectPath = Path.Combine(root.Path, "swiss.mm.json"), projectSha256 = Hash(data);
            root.Write("swiss.mm.json", data, projectSha256);
            return new
            {
                schema = SwissProjectSchema, projectPath, projectSha256, master, pages,
                mergeArguments = new { projectPath, projectSha256 }, singleNativeXml = false,
                scope = "axisSettings", editorVerified = false, camVerified = false,
                instructions = "В MM19 правьте B только в нужной папке. Вторая половина неподвижна на этой странице. " +
                    "Передайте mergeArguments и edits с путями и SHA-256 сохранённых XML. Структура, гнёзда и модели остаются из основного XML."
            };
        }
        catch
        {
            for (int i = created.Count - 1; i >= 0; i--) created[i].Cleanup();
            throw;
        }
    });

    private static JsonObject SwissPage(KinematicTree tree, string address, double maxD, double maxZ,
        double thickness, out KinematicTree native)
    {
        var poses = Solve(tree, null).ToDictionary(p => p.Node.Id);
        var pivot = poses["Axis" + address];
        // MM19's inherited B rotates about X1's positive X. Turning the opposite
        // head 180 degrees about X changes its sockets, not its joint direction.
        if (!pivot.Path.StartsWith("Base/AxisY1/AxisX1/SplitHead/", StringComparison.Ordinal) ||
            pivot.Node is not { Kind: "rotary", Direction: [1, 0, 0], Scale: 1 } ||
            poses["AxisX1"].Node.Kind != "linear")
            throw SwissProjectError("B_FRAME");
        var relative = Multiply(MillingGeometryKinematics.Inverse(poses["AxisX1"].World), pivot.World);
        if (Math.Abs(relative[0] - 1) > 1e-9 || Math.Abs(relative[4]) > 1e-9 || Math.Abs(relative[8]) > 1e-9)
            throw SwissProjectError("B_DIRECTION");
        double[] center = [relative[3], relative[7], relative[11]];
        var axes = new JsonObject();
        var positions = new JsonObject();
        foreach (string name in SharedSwissAxes.Append("B"))
        {
            var n = name == "B" ? pivot.Node : poses["Axis" + name].Node;
            var parameters = new JsonObject
            {
                ["min"] = n.Min, ["max"] = n.Max, ["home"] = n.Home, ["design"] = n.Design,
                ["control"] = n.Control, ["hasBrake"] = n.HasBrake
            };
            if (n.Increment.HasValue) parameters["increment"] = n.Increment.Value;
            axes[name] = parameters;
            positions[name] = n.Home;
        }

        // AxialTools stores (z,y,-x) for a point (x,y,z) in the native AxisB basis.
        var bLocal = JointMatrix(pivot.Node with { Id = "AxisB", Origin = center },
            pivot.Node.Displacement(pivot.Node.Home), nativeSwiss: true);
        var invB = MillingGeometryKinematics.Inverse(Multiply(poses["AxisX1"].World, bLocal));
        var tools = new JsonArray();
        int slot = 0;
        foreach (var socket in poses.Values.Where(p => p.Node.Kind == "tool" && p.Node.Parent == pivot.Node.Id))
        {
            var point = Multiply(invB, socket.World);
            if (++slot > 9) throw SwissProjectError("AXIAL_SLOTS");
            tools.Add(JsonSerializer.SerializeToNode(new { group = "AxialTools", slot, number = socket.Node.Number,
                origin = new[] { point[11], point[7], -point[3] } }));
        }
        if (slot == 0) throw SwissProjectError("MISSING_SOCKETS");
        if (address == "B")
        {
            var inverse = MillingGeometryKinematics.Inverse(poses["AxisX1"].World);
            int lathe = 0;
            foreach (var socket in poses.Values.Where(p => p.Node.Kind == "tool" && p.Node.Parent == "DirectHead"))
            {
                var point = Multiply(inverse, socket.World);
                if (++lathe > 9) throw SwissProjectError("LATHE_SLOTS");
                tools.Add(JsonSerializer.SerializeToNode(new { group = "LatheTools", slot = lathe, number = socket.Node.Number,
                    origin = new[] { point[3], point[7], point[11] } }));
            }
        }
        var page = JsonSerializer.SerializeToNode(new
        {
            name = tree.Name + " " + address,
            swiss = new { layout = "A", maxD, maxZ, thickness, axes, bCenter = center, tools },
            toolChange = new { positions }
        })!.AsObject();
        KinematicSwiss.Build(JsonSerializer.SerializeToElement(page), "Preview", Guid.Empty, out native);
        foreach (var n in native.Nodes.Where(n => n.Address != null && n.Address != "B"))
        {
            var owner = poses[n.Id].Node;
            if (owner.Parent != (n.Parent == "Schema" ? "Base" : n.Parent) || owner.Kind != n.Kind ||
                owner.Scale != n.Scale || !owner.Direction.SequenceEqual(n.Direction))
                throw SwissProjectError("AXIS_FRAME: " + n.Id);
        }
        return page;
    }

    private static McpException SwissProjectError(string reason) => new("SWISS_EDITOR_PROJECT_" + reason);
}
