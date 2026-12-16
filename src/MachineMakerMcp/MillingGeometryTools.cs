using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "generate_milling_geometry", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Сгенерировать или пересчитать упрощённую геометрию одной из 12 фрезерных компоновок. " +
         "Автономно создаёт OSD, итоговые размеры и draftArguments с явным деревом для create_kinematic_draft. " +
         "Каждый вызов создаёт новый временный комплект. Ходы осей, обработка и столкновения этим инструментом не проверяются.")]
    public static Task<string> GenerateMillingGeometry(
        [Description("Имя нового станка.")] string name,
        [Description("ID из millingLayouts в ответе inspect_standard_template без id, например MillMachine_3d_Z_Tool_YX_Workpiece.")]
        string layout,
        [Description("Размеры в мм по ID детали, например {table:{width:500,length:1000,height:60},spindle:{diameter:120,length:90}}. " +
            "Диапазон 1–100000 мм. Пропущенные размеры берутся из профиля компоновки. Для пересчёта передайте нужные размеры заново.")]
        JsonElement? dimensions = null,
        CancellationToken cancellationToken = default) =>
        Run(cancellationToken, () =>
            Task.FromResult(MillingGeometryGeneration.Publish(name, layout, dimensions, cancellationToken)));
}

internal static class MillingGeometryGeneration
{
    internal sealed record Model(string Id, string NodeId, string Owner, byte[] Bytes, OsdExchange.Summary Osd);

    internal sealed record Plan(JsonObject Definition, Model[] Models,
        Dictionary<string, Dictionary<string, double>> Dimensions);

    internal static Plan Prepare(string name, string layoutId, JsonElement? input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120)
            throw new McpException("MILLING_GEOMETRY_INPUT");
        try { XmlConvert.VerifyXmlChars(name); }
        catch (XmlException) { throw new McpException("MILLING_GEOMETRY_INPUT"); }

        var layout = MillingGeometryProfile.Find(layoutId);
        var dimensions = MillingGeometryProfile.ReadDimensions(input, layout);
        var definition = MillingGeometryKinematics.Build(name, layout);
        var poses = MillingGeometryKinematics.DesignPoses(definition);
        var models = new List<Model>();
        foreach (var part in layout.Parts)
        {
            token.ThrowIfCancellationRequested();
            var size = dimensions[part.Id];
            string owner = part.Owner switch { "Tool" => "ToolMount", "Workpiece" => "WPNode", _ => part.Owner };
            byte[] raw = BuildModel(part, size, token);
            double z = MillingGeometryProfile.Height(part.Z, dimensions);
            var (sin, cos) = Math.SinCos(part.RotationZ * (Math.PI / 180));
            double[] local =
            [
                cos, -sin, 0, part.X,
                sin, cos, 0, part.Y,
                0, 0, 1, z,
                0, 0, 0, 1
            ];
            var world = KinematicPoses.Multiply(poses[part.Frame], local);
            var pose = KinematicPoses.Multiply(MillingGeometryKinematics.Inverse(poses[owner]), world);
            byte[] bytes = OsdRigid.SetPose(raw, pose, token);
            models.Add(new(part.Id, "Geometry_" + part.Id, owner, bytes, OsdExchange.Read(bytes, token, out _)));
        }
        return new(definition, models.ToArray(), dimensions);
    }

    internal static object Publish(string name, string layout, JsonElement? input, CancellationToken token)
    {
        var plan = Prepare(name, layout, input, token);
        var nodes = plan.Definition["nodes"]!.AsArray();
        var directory = StepImageDirectory.CreateKinematicDraft();
        StepImageDirectory? images = null;
        try
        {
            images = directory.CreateImagesFolder();
            var models = new List<object>();
            foreach (var model in plan.Models)
            {
                token.ThrowIfCancellationRequested();
                string file = model.NodeId + ".osd";
                string path = Path.Combine(images.Path, file);
                var osd = model.Osd;
                images.Write(file, model.Bytes, osd.sha256);
                nodes.Add(new JsonObject
                {
                    ["id"] = model.NodeId, ["parent"] = model.Owner, ["kind"] = "fixed",
                    ["image"] = new JsonObject { ["path"] = path, ["sha256"] = osd.sha256 }
                });
                models.Add(new
                {
                    model.Id, model.NodeId, parentId = model.Owner == "Base" ? "Schema" : model.Owner,
                    ownerId = model.Owner, path, osd.sha256, dimensions = plan.Dimensions[model.Id],
                    osd.surfaceVertices, osd.snapCount, osd.min, osd.max
                });
            }

            var definition = JsonSerializer.SerializeToElement(plan.Definition);
            _ = KinematicTree.ForPreview(definition);
            token.ThrowIfCancellationRequested();
            return new
            {
                schema = "mm.milling-geometry/1", layout, units = "mm", folder = directory.Path,
                profile = "standalone", geometry = "simplified", machineCoreVersion = (string?)null,
                models, dimensions = plan.Dimensions, draftArguments = new { definition },
                nativeVerified = false, camVerified = false, motionChecked = false, chChecked = false
            };
        }
        catch
        {
            images?.Cleanup();
            directory.Cleanup();
            throw;
        }
    }

    private static byte[] BuildModel(MillingGeometryProfile.Part part, Dictionary<string, double> size,
        CancellationToken token)
    {
        var mesh = new KinematicSolidMesh();
        if (part.Cylinder)
        {
            mesh.Sleeve(size["diameter"] / 2, 0, size["length"]);
        }
        else
        {
            double height = size["height"];
            mesh.Box([0, 0, part.Top ? -height / 2 : height / 2], [size["length"], size["width"], height]);
        }
        double[] color = part.Owner switch
        {
            "Base" => [0.35, 0.37, 0.40],
            "Tool" => [0.59, 0.68, 0.75],
            "Workpiece" => [0.72, 0.55, 0.45],
            "AxisA" or "AxisB" or "AxisC" => [0.71, 0.65, 0.48],
            _ => [0.55, 0.63, 0.53]
        };
        return mesh.Encode(color, token);
    }
}
