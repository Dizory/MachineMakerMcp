using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_kinematic_template", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Прочитать дерево одного локального XML, адреса осей и доступные для правки значения. " +
        "Пути полей состоят из ID от корня станка через /. Не открывает вложения и не вызывает MachineCore. " +
        "Для create_kinematic_draft передайте template и отдельные привязки images. При expand=true разворачивает поддерживаемый класс с учётом локальных переопределений.")]
    public static Task<string> InspectKinematicTemplate(
        [Description("Локальная схема .xml.")] string path,
        [Description("Ожидаемый SHA-256 исходника при повторном обращении.")] string? sourceSha256 = null,
        [Description("Начало страницы полей с нуля.")] int offset = 0,
        [Description("Число полей на странице от 1 до 500.")] int limit = 100,
        CancellationToken cancellationToken = default,
        [Description("Раскрыть наследование XML по установленной библиотеке и зафиксировать хеш базового класса.")] bool expand = false) => Run(cancellationToken, async () =>
    {
        if (offset < 0 || limit is < 1 or > 500) throw new McpException("KINEMATIC_TEMPLATE_PAGE");
        byte[] bytes = await Snapshot(path, sourceSha256?.ToLowerInvariant(), cancellationToken,
            ".xml", optional: true, limit: LinksXmlLimit);
        ParseLinks(bytes, cancellationToken, includeSchemaPaths: true);
        var doc = LoadDraftXml(bytes);
        if (doc.Root?.Name != "SCCollection" ||
            doc.Root.Elements("SCType").Where(e => e.Element("Schema") != null).ToArray() is not [var machine])
            throw new McpException("KINEMATIC_TEMPLATE_LAYOUT");
        if (expand)
        {
            var resolved = KinematicStandard.ExpandInherited(doc, machine, null);
            return DescribeKinematicTemplate(resolved.Doc, resolved.Doc.Root!.Elements("SCType").First(),
                new { path, sha256 = Hash(bytes), expand = true, baseSha256 = resolved.Hash },
                offset, limit, cancellationToken, expandedStandard: true, sourceDigest: SchemeDigest.Inspect(bytes));
        }
        return DescribeKinematicTemplate(doc, machine, new { path, sha256 = Hash(bytes) },
            offset, limit, cancellationToken, sourceDigest: SchemeDigest.Inspect(bytes));
    });

    internal static object DescribeKinematicTemplate(XDocument doc, XElement machine, object template,
        int offset, int limit, CancellationToken cancellationToken = default, bool expandedStandard = false, SchemeDigest.Report? sourceDigest = null)
    {
        XElement schema = TemplateChild(machine, "Schema");
        XElement state = TemplateChild(machine, "MachineStateParameters");
        var fields = new List<object>();
        int total = 0;
        void Visit(XElement parent, string prefix, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > 160) throw new McpException("KINEMATIC_TEMPLATE_DEPTH");
            foreach (var group in parent.Elements().GroupBy(KinematicCollisions.Id))
            {
                if (group.Key.Length == 0 || group.Key.Contains('/') || group.Skip(1).Any()) continue;
                var e = group.First();
                string key = prefix + group.Key;
                if (e.HasElements) Visit(e, key + "/", depth + 1);
                else if (TemplateScalarKind(e) is { } kind && total++ >= offset && fields.Count < limit)
                    fields.Add(new { path = key, kind, value = (string?)e.Attribute("DefaultValue") });
            }
        }
        Visit(machine, "", 0);
        string? Value(XElement e, string key) => (string?)e.Element(key)?.Attribute("DefaultValue");
        bool IsNode(XElement e) => e == schema || IsBranchElement(e) && !KinematicLatheConnectors.IsNativeConnector(e) || e.Element("ImageFile") != null;
        return new
        {
            format = "mm.template-inspection/1", template, schemeContentHash = sourceDigest,
            name = Value(machine, "Name"), xmlType = TemplateXmlType(machine),
            machineSettings = KinematicMachineSettings.Describe(machine),
            latheConnectors = KinematicLatheConnectors.Describe(machine),
            equipmentSelections = KinematicEquipmentSelections.Describe(schema),
            drawingDimensions = KinematicDrawing.Describe(schema), visual = KinematicVisual.Describe(machine),
            leads = KinematicLeads.Describe(machine),
            floorCS = KinematicFloor.Describe(machine), assembly = KinematicAssembly.Describe(machine),
            canEditStructure = TemplateXmlType(machine) == "AbstractMachine",
            nodes = schema.DescendantsAndSelf().Where(IsNode).Select(n => new
            {
                id = KinematicCollisions.Id(n), type = TemplateXmlType(n), caption = (string?)n.Attribute("Caption"),
                parent = n.Ancestors().FirstOrDefault(IsNode) is { } p ? KinematicCollisions.Id(p) : null,
                path = expandedStandard ? string.Join('/', n.AncestorsAndSelf().TakeWhile(e => e != machine)
                    .Reverse().Select(KinematicCollisions.Id)) : null,
                clonedBy = (string?)n.Attribute("IsClonedByNode"),
                visibleWithTool = (string?)n.Element("VisualProperties")?.Element("Visible")?.Attribute("VisToolHolderID"),
                visualRotationTarget = RobotVisualRotationTarget(machine, schema, n),
                applications = n.Elements().FirstOrDefault(e => KinematicCollisions.Id(e) == "SupportedToolTypes")?.Elements()
                    .Where(e => bool.TryParse((string?)e.Attribute("DefaultValue"), out bool active) && active)
                    .Select(KinematicCollisions.Id).ToArray(),
                image = Value(n, "ImageFile"), parameter = Value(n, "ParameterName"), axisType = Value(n, "AxisType")
            }).ToArray(),
            axes = state.Elements().Where(IsTemplateAxis).Select(e => new
            {
                id = KinematicCollisions.Id(e), address = Value(e, "Address"), enabled = Value(e, "Enabled"), min = Value(e, "Min"),
                max = Value(e, "Max"), home = Value(e, "InitialValue"), design = Value(e, "DesignTimeValue"),
                control = Value(e, "AxisControl"), increment = Value(e, "Incr"), hasBrake = Value(e, "HasBrake"),
                priority = Value(e, "Priority"), order = Value(e, "Order")
            }).ToArray(),
            submachines = machine.Elements("SubMachinesList").Elements().Select(e => new
            {
                id = KinematicCollisions.Id(e), type = TemplateXmlType(e), toolNode = Value(e, "ToolNode"),
                workpieceNode = Value(e, "WrkNode"), channel = Value(e, "Channel")
            }).ToArray(),
            collisionPairs = KinematicCollisions.Inspect(doc), fields, total,
            nextOffset = total - offset > fields.Count ? (int?)(offset + fields.Count) : null
        };
    }

    // Structural keys, file references and validated settings use their own typed operations.
    private static string? TemplateScalarKind(XElement e)
    {
        if (e.HasElements || !string.IsNullOrWhiteSpace(e.Value) ||
            e.Attribute("DefaultValueExpression") != null ||
            (string?)e.Attribute("DefaultValue") is not { } old || old.Contains('[')) return null;
        string key = KinematicCollisions.Id(e);
        if (key is "ID" or "GUID" or "Name" or "Group" or "Address" or "MachineMakerVersion" or
            "IsParallelJoints23" or "IsConnected34Joints" or "IsConnected46Joints" or "IsConnected56Joints" or
            "SchemeContentHash" or "Min" or "Max" or "InitialValue" or "DesignTimeValue" or "Incr" or
            "AxisControl" or "ParameterName" or "Channel" or "AxisType" or "ToolNumber" or "N" or
            "ToolAxisValue" or "Scale" or "RapidFeed" or "MechanismType" or "MechanismGuid" or
            "MechanismBrand" or "MechanismFamily" or "ToolChangeMachineState" or "Image" ||
            key.EndsWith("ID", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("File", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("Path", StringComparison.OrdinalIgnoreCase) ||
            e.Ancestors().Any(p => KinematicCollisions.Id(p) is "Direction" or "CDIgnoreList" or
                "DrawingDimensions" or "Color" or "FloorCS" or "SupportedToolTypes" or "CADFiles" or "MachineStateParameters" or "SubMachinesList")) return null;
        var type = TemplateXmlType(e)?.ToUpperInvariant();
        if (type is "INTEGER" or "INT32") return int.TryParse(old, NumberStyles.Integer,
            CultureInfo.InvariantCulture, out _) ? "integer" : null;
        if (type is "BOOLEAN" or null && bool.TryParse(old, out _)) return "boolean";
        if (type is null or "DOUBLE" or "FLOAT" or "REAL" or "SINGLE" or "TTRANSLATEX" or "TTRANSLATEY"
            or "TTRANSLATEZ" or "TROTATEX" or "TROTATEY" or "TROTATEZ" &&
            double.TryParse(old, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
            double.IsFinite(number)) return "number";
        return null;
    }
}
