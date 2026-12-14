using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class EquipmentTools
{
    private const int Limit = 16 * 1024;
    private const string Sino = "ac60782147f4b4b27e1be7a6bc6e314e48aa7eae9cc99cdc0375f04d0a5dfd71";
    private const string Bench = "23300f5d11225e63076469400ef57dd793ffb574951851fec2a46a30e864e31c";

    [McpServerTool(Name = "inspect_milling_equipment", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Прочитать выбранную ветвь сменного стола и пути обоих креплений заготовки. " +
        "Только два сверенных XML, SINO SVB1160 с CNC320R и синтетический bench.xml. " +
        "Матрицы из XML выданы отдельно. Без MachineCore, OSD и расчёта движения.")]
    public static async Task<string> InspectMillingEquipment(
        [Description("Абсолютный локальный путь к проверенному XML")] string path,
        [Description("SHA-256 всех байтов XML, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceSha256 is not { Length: 64 } || !sourceSha256.All(char.IsAsciiHexDigitLower))
            throw new McpException("EQUIPMENT_DIGEST_FORMAT");
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            throw new McpException("EQUIPMENT_PATH");
        try
        {
            string local = LocalSnapshot.LocalPath(path, "EQUIPMENT_PATH");
            var bytes = await LocalSnapshot.Read(local, "EQUIPMENT", cancellationToken, Limit);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != sourceSha256)
                throw new McpException("EQUIPMENT_DIGEST_MISMATCH");
            // Only these two snapshots may reach the XML reader. Never dereference image or library paths.
            if (sourceSha256 is not (Sino or Bench))
                throw new McpException("EQUIPMENT_SOURCE_UNSUPPORTED");
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = Limit
            });
            return Describe(XElement.Load(reader), sourceSha256);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { throw new McpException("EQUIPMENT_NOT_FOUND"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { throw new McpException("EQUIPMENT_READ_FAILED"); }
        catch (Exception e) when (e is XmlException or InvalidOperationException or FormatException)
        { throw new McpException("EQUIPMENT_STRUCTURE"); }
    }

    private static string Attr(XElement node, string key) =>
        (string?)node.Attribute(key) ?? throw new McpException("EQUIPMENT_STRUCTURE");

    private static string Id(XElement node) => Attr(node, "ID");
    private static string Kind(XElement node) => Attr(node, "Type");
    private static XElement Child(XElement parent, string name) => parent.Elements(name).Single();
    private static XElement ByType(XElement parent, string type) =>
        parent.Elements("SCType").Single(e => Kind(e) == type);
    private static string Value(XElement node) => Attr(node, "DefaultValue");
    private static double Number(XElement node) =>
        double.Parse(Value(node), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string Describe(XElement root, string sourceSha256)
    {
        var schema = Child(ByType(root, "AbstractMachine"), "Schema");
        var y = ByType(schema, "TToolAxisY");
        var x = ByType(y, "TToolAxisX");
        var axisPath = $"Schema/{Id(y)}/{Id(x)}";
        var choice = ByType(root, "TCaseNode");
        var seat = x.Elements("SCType").Single(e => Kind(e) == "TMachineNode" &&
            e.Elements("SCType").Any(child => Kind(child) == Id(choice)));
        var instance = ByType(seat, Id(choice));
        var selectorPath = $"{axisPath}/{Id(seat)}/{Id(instance)}";
        var activeNode = Value(Child(choice, "ActiveNode"));
        var module = choice.Elements("SCType").Single(e => Id(e) == activeNode);
        var axis = ByType(module, "TMachineAxis");
        var moduleAxisPath = $"{selectorPath}/{activeNode}/{Id(axis)}";
        var data = Child(module, "TransformData");

        // For both pinned schemas the base map is XYZ with all Euler angles zero.
        // This declaration alone does not determine the connected mechanism's world matrix.
        var baseType = root.Elements("SCType").Single(e => Id(e) == Kind(module));
        var mapping = ByType(Child(baseType, "Matrix"), "TComplexTransformation3d");
        var translation = Child(mapping, "Translation");
        var rotation = Child(mapping, "Rotation");
        if (Value(Child(rotation, "Convention")) != "EulerXYZ")
            throw new McpException("EQUIPMENT_STRUCTURE");
        foreach (var (key, angle, field) in new[] { ("X", "Rx", "R1"), ("Y", "Ry", "R2"), ("Z", "Rz", "R3") })
        {
            if (Value(Child(translation, key)) != $"[TransformData.{key}]" ||
                Value(Child(rotation, field)) != $"[TransformData.{angle}]" || Number(Child(data, angle)) != 0)
                throw new McpException("EQUIPMENT_STRUCTURE");
        }

        return JsonSerializer.Serialize(new
        {
            schema = "mm.milling-equipment/1", sourceSha256,
            source = sourceSha256 == Sino ? "SINO SVB1160" : "bench",
            frame = "xml-local", units = "mm", selectorPath, activeNode,
            outputs = new[] { Output(x, axisPath), Output(axis, moduleAxisPath) },
            connectorMatrix = Matrix(seat),
            transformDataMatrix = Shift(Number(Child(data, "X")), Number(Child(data, "Y")), Number(Child(data, "Z"))),
            axisMatrix = Matrix(axis), axisScale = Number(Child(axis, "Scale")),
            machineCoreRun = false, camVerified = false, motionChecked = false, chChecked = false,
            editorVerified = false
        });
    }

    private static object Output(XElement axis, string path)
    {
        var wrapper = axis.Elements("SCType").Single(e => Kind(e) == "TMachineNode" &&
            e.Elements("SCType").Any(child => Kind(child) == "TWorkpieceHolderNode"));
        var output = ByType(wrapper, "TWorkpieceHolderNode");
        return new
        {
            path = $"{path}/{Id(wrapper)}/{Id(output)}", caption = Attr(output, "Caption"),
            axisId = Id(axis), wrapperMatrix = Matrix(wrapper)
        };
    }

    private static double[] Shift(double x, double y, double z) =>
        [1,0,0,x, 0,1,0,y, 0,0,1,z, 0,0,0,1];

    // These XML matrices contain either a single Y quarter turn or a series of translations.
    private static double[] Matrix(XElement node)
    {
        var steps = Child(node, "Matrix").Elements("SCType").ToArray();
        if (steps.Length == 1 && Kind(steps[0]) == "TRotateY")
        {
            double sine = Number(steps[0]) switch
            {
                -90 => -1, -270 => 1, _ => throw new McpException("EQUIPMENT_STRUCTURE")
            };
            return [0,0,sine,0, 0,1,0,0, -sine,0,0,0, 0,0,0,1];
        }
        var result = Shift(0, 0, 0);
        foreach (var step in steps)
        {
            int index = Kind(step) switch
            {
                "TTranslateX" => 3, "TTranslateY" => 7, "TTranslateZ" => 11,
                _ => throw new McpException("EQUIPMENT_STRUCTURE")
            };
            result[index] += Number(step);
        }
        return result;
    }
}
