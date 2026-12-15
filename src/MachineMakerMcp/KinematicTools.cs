using System.ComponentModel;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private const string TreeContract =
        "Объект {name,group?,nodes,submachines?}. group: Milling (по умолчанию), Turning, MillTurn, Swiss. " +
        "Корень {id:'Base',kind:'base'}. Далее {id,parent,kind,origin?:[x,y,z]}. " +
        "kind fixed, linear, rotary, tool или workpiece. У оси обязательны address, direction:[x,y,z], min, max. " +
        "home и design по умолчанию 0, control CNC, Indexed или Manual, channel по умолчанию 1. " +
        "У оси допустимы increment и hasBrake, у tool допустим toolType MillTool, LatheCutter или Both. " +
        "У держателя обязателен number, допустимы spindleAxis (id оси) и holderType (LeftLatheSpindle или RightLatheSpindle). " +
        "У workpiece номер и канал служат для предпросмотра, рабочий канал указывайте в submachines. " +
        "Для fixed и держателей допустим rotation:[rx,ry,rz] вокруг неподвижных X,Y,Z. " +
        "Узлы кроме держателей допускают image:{path,sha256,allowEmptyAxis?,frame?}. " +
        "frame по умолчанию local для OSD в системе узла. Для OSD в общей системе станка укажите " +
        "machineDesign при позе design или machineHome при позе home. Координаты в мм, углы в градусах. " +
        "submachines: массив {id,toolNode,workpieceNode,channel,caption?,xAxis?,yAxis?,zAxis?,toolAxis?,originG54BaseNode?}. " +
        "Ссылки на узлы по id. В каждой субмашине допустимы approach и retract как массивы адресов осей. " +
        "Кинематику задавайте явно по устройству станка.";

    [McpServerTool(Name = "preview_machine_kinematics", ReadOnly = true, Idempotent = true),
     Description("Проверить своё дерево без шаблона и рассчитать локальные и мировые матрицы одной позы. " +
        "Не читает OSD, не запускает CAM и не моделирует переходы между позами.")]
    public static string PreviewMachineKinematics(
        [Description(TreeContract)] JsonElement definition,
        [Description("Значения по адресам, например {\"X1\":15,\"B\":30}. Остальные оси в home.")] JsonElement? positions = null)
    {
        var tree = KinematicTree.Parse(definition);
        KinematicSubmachines.Append(new XElement("SCType"), tree, definition);
        return JsonSerializer.Serialize(KinematicPoses.Preview(tree, positions), JsonSerializerOptions.Web);
    }

    [McpServerTool(Name = "create_kinematic_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Собрать собственное дерево в отдельном временном каталоге. Создаёт XML AbstractMachine, " +
        "копии привязанных OSD и по запросу CH. Можно начать без геометрии. Группа Swiss не наследует " +
        "технологические правила Swiss Type A. Не устанавливает станок и не проверяет его в CAM.")]
    public static Task<string> CreateKinematicDraft(
        [Description(TreeContract)] JsonElement definition,
        [Description("Создать CH для поверхностей через локальный CHMaker. По умолчанию выключено.")] bool generateCh = false,
        [Description("Создать переносимый ZIP с XML и всеми его OSD и CH. По умолчанию выключено.")] bool createArchive = false,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        var tree = KinematicTree.Parse(definition);
        var guid = Guid.NewGuid();
        string id = "MM_" + guid.ToString("N");
        var doc = KinematicXml.Build(tree, definition, id, guid);
        var folder = StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        try
        {
            var files = new List<object>();
            var hulls = new List<SwissHulls.Result>();
            var transforms = KinematicPoses.ImageTransforms(tree);
            var assets = new Dictionary<string, string>(StringComparer.Ordinal);
            var links = doc.Descendants("ImageFile").ToDictionary(e => (string)e.Attribute("DefaultValue")!);
            foreach (var node in tree.Nodes)
            {
                if (node.Image is not { } image) continue;
                cancellationToken.ThrowIfCancellationRequested();
                images ??= folder.CreateImagesFolder();
                var bytes = await Snapshot(image.Path, image.Sha256, cancellationToken);
                if (bytes.Length < 105) throw new McpException($"OSD_INVALID: {node.Id}");
                bool empty = MachineTools.IsMetadataOnly(bytes, new OsdLines(), cancellationToken);
                if (empty && !image.AllowEmptyAxis) throw new McpException($"OSD_NO_PRIMITIVES: {node.Id}");
                if (!empty && transforms.TryGetValue(node.Id, out var delta))
                    bytes = OsdRigid.Apply(bytes, delta, cancellationToken);
                string hash = Hash(bytes);
                string name = node.Id + ".osd";
                images.Write(name, bytes, hash);
                assets.Add("Images/" + name, hash);
                files.Add(new { nodeId = node.Id, model = "Images/" + name, sourceSha256 = image.Sha256,
                    sha256 = hash, sourceFrame = image.Frame, metadataOnly = empty });
                if (generateCh && !empty && OsdExchange.Read(bytes, cancellationToken, out _).surfaceVertices >= 3)
                {
                    var placed = new Dictionary<string, byte[]> { [node.Id] = bytes };
                    hulls.AddRange(await SwissHulls.Generate(images, [node.Id], placed, cancellationToken));
                    links[@"Images\" + name].SetAttributeValue("CHFileName", $@"Images\{node.Id}.ch");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new MemoryStream();
            doc.Save(stream);
            var xml = stream.ToArray();
            string filename = id + ".xml", sha256 = Hash(xml);
            folder.Write(filename, xml, sha256);
            KinematicArchive.Result? archive = null;
            if (createArchive)
            {
                foreach (var hull in hulls) assets.Add(hull.Model, hull.Sha256);
                archive = await KinematicArchive.Create(folder.Path, id, sha256, assets, cancellationToken);
            }
            return new
            {
                format = "mm.kinematic-draft/1", id, tree.Name, tree.Group, folder = folder.Path,
                xmlType = "AbstractMachine", xmlGroup = KinematicXml.Group(tree),
                path = Path.Combine(folder.Path, filename), sourceSha256 = sha256,
                nodes = tree.Nodes.Length, axes = tree.Nodes.Count(n => n.Address != null),
                submachines = doc.Descendants("SubMachinesList").Elements().Count(),
                images = files, hulls, archive, machineCoreVerified = false, editorVerified = false,
                camVerified = false, motionChecked = false
            };
        }
        catch
        {
            images?.Cleanup();
            folder.Cleanup();
            throw;
        }
    });
}
