using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_milling_geometry", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сгенерировать или пересчитать параметрическую геометрию штатной фрезерной компоновки MachineMaker. " +
         "Возвращает OSD, итоговые размеры деталей и draftArguments для create_kinematic_draft. " +
         "Каждый вызов создаёт новый временный комплект. Нет входных путей или плагинов. " +
         "Ходы осей, обработка и столкновения этим инструментом не проверяются.")]
    public static async Task<string> GenerateMillingGeometry(
        [Description("Имя нового станка.")] string name,
        [Description("ID из millingLayouts в ответе inspect_standard_template без id, например MillMachine_3d_Z_Tool_YX_Workpiece.")]
        string layout,
        [Description("Размеры в мм по ID детали, например {table:{width:500,length:1000,height:60},spindle:{diameter:120,length:90}}. " +
            "Диапазон 1–100000 мм. Пропущенные размеры берутся из штатных правил. Для пересчёта передайте нужные размеры заново.")]
        JsonElement? dimensions = null,
        CancellationToken cancellationToken = default)
    {
        var job = new MillingGeometryWorker.Job(name, layout, dimensions);
        MillingGeometryWorker.CheckInput(job);
        var result = await DraftProcess.Run(false, job, TimeSpan.FromSeconds(60), cancellationToken,
            (text, folder, token) => ReadMillingGeometry(job, text, folder, token));
        return JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
    }

    private static async Task<object> ReadMillingGeometry(MillingGeometryWorker.Job job, string text,
        string folder, CancellationToken token)
    {
        try
        {
            var receipt = JsonSerializer.Deserialize<MillingGeometryWorker.Receipt>(text, JsonSerializerOptions.Web);
            if (receipt?.Parts is not { Length: >= 1 and <= MillingGeometryProfile.MaxParts } parts ||
                receipt.MachineCoreVersion is not ("19.0.0.5" or "20.0.1.7"))
                throw new InvalidDataException();
            string path = Path.Combine(folder, MillingGeometryWorker.XmlName);
            var xml = await Snapshot(path, receipt.XmlSha256, token, ".xml", limit: LinksXmlLimit);
            var doc = LoadDraftXml(xml);
            var schema = doc.Root?.Elements("SCType").SingleOrDefault(e => e.Element("Schema") != null)?.Element("Schema")
                ?? throw new InvalidDataException();
            var models = new List<object>();
            var bindings = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (!MillingGeometryProfile.IsPartId(part.Id) || part.NodeId != "Geometry_" + part.Id)
                    throw new InvalidDataException();
                var target = schema.Descendants().SingleOrDefault(e => IsBranchElement(e) &&
                    KinematicCollisions.Id(e) == part.NodeId);
                if (target?.Parent == null || KinematicCollisions.Id(target.Parent) != part.ParentId)
                    throw new InvalidDataException();
                string modelPath = Path.Combine(folder, "Images", part.NodeId + ".osd");
                var bytes = await Snapshot(modelPath, part.Sha256, token);
                var osd = OsdExchange.Read(bytes, token, out _);
                if (osd.metadataOnly || osd.surfaceVertices < 3 || !AssemblyTools.IsRigid(osd.matrixRowMajor) ||
                    !bindings.TryAdd(part.NodeId, new { path = modelPath, part.Sha256 }))
                    throw new InvalidDataException();
                models.Add(new { part.Id, part.NodeId, part.ParentId, path = modelPath, part.Sha256,
                    part.Dimensions, osd.surfaceVertices, osd.snapCount, osd.min, osd.max });
            }
            var definition = JsonSerializer.SerializeToElement(new
            {
                job.Name, template = new { path, sha256 = receipt.XmlSha256 }, images = bindings
            }, JsonSerializerOptions.Web);
            var draft = await PrepareKinematics(definition, "MM_GeometryValidation", Guid.Empty, false, token);
            if (draft.Bindings.Count != parts.Length) throw new InvalidDataException();
            return new
            {
                schema = "mm.milling-geometry/1", job.Layout, units = "mm", folder,
                receipt.MachineCoreVersion, models, dimensions = parts.ToDictionary(p => p.Id, p => p.Dimensions),
                draftArguments = new { definition }, camVerified = false, motionChecked = false, chChecked = false
            };
        }
        catch (Exception ex) when (ex is McpException or InvalidDataException or InvalidOperationException or JsonException)
        {
            throw new McpException(MillingGeometryWorker.OutputError);
        }
    }
}
