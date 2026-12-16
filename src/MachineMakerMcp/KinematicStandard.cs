using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal static partial class KinematicStandard
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private const string Invalid = "KINEMATIC_STANDARD_LAYOUT";
    private static readonly Dictionary<string, string> Resources = new(StringComparer.Ordinal)
    {
        ["AbstractMillMachine"] = "AbstractMachine.xml",
        ["AbstractWireEDMMachine"] = "AbstractMachine.xml",
        ["AbstractArticulatedRobot"] = "AbstractMachine.xml",
        ["SwissLathe2ChannelTemplate"] = "SwissTemplate.xml"
    };
    // Generic layouts identified in the installed MM19 MillingMachineExtensions resource.
    private static readonly string[] MillingLayouts =
    [
        MillingResources.Template,
        "MillMachine_3d_XYZ_Tool",
        "MillMachine_3d_YZ_Tool_X_Workpiece",
        "MillMachine_3d_Y_Tool_ZX_Workpiece",
        "MillMachine_4d_ZY_Tool_XB_Workpiece",
        "MillMachine_4d_XY_Tool_ZB_Workpiece",
        "MillMachine_5d_Head_Table_ZB_Tool",
        "MillMachine_5d_Head_Table_XZB_Tool",
        "MillMachine_5d_Table_Table_YZ_Tool",
        "MillMachine_5d_Table_Table_XYZ_Tool",
        "MillMachine_5d_Table_Table_XZ_Tool",
        "MillMachine_5d_Head_Head"
    ];
    private static readonly Dictionary<string, string> AxisSettings = new(StringComparer.Ordinal)
    {
        ["min"] = "Min", ["max"] = "Max", ["home"] = "InitialValue", ["design"] = "DesignTimeValue",
        ["control"] = "AxisControl", ["increment"] = "Incr", ["hasBrake"] = "HasBrake",
        ["priority"] = "Priority", ["order"] = "Order"
    };

    internal static object List() => new
    {
        schema = "mm.standard-templates/1",
        templates = Resources.Keys.Select(id => new
        {
            id, selection = "template.standard", canExpand = true, requiresInstalledDeclarations = true, autonomousId = AutonomousPrefix + id
        }).ToArray(),
        robotLayouts = Robots.Keys.Select(id => new
        {
            id, selection = "template.standard", inspectBeforeExpansion = true, requiresInstalledDeclarations = true, autonomousId = AutonomousPrefix + id
        }).ToArray(),
        autonomousLayouts = Resources.Keys.Concat(MillingLayouts).Concat(Robots.Keys).Concat(RobotTcpWorker.ProfileIds)
            .Concat(KinematicLatheLayouts.Ids).Append("AbstractMachine").Append(ConfiguredSwissId).Append(TwoAxisWireId).Append(MultiToolMillId)
            .Concat(KinematicBuiltin.SwissLayouts.Select(layout => AutonomousSwissPrefix + layout))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(id => AutonomousPrefix + id).ToArray(),
        autonomousTemplateProfiles = new { schema = AutonomousTemplateSchema, input = "parentProfile", output = "templateProfile" },
        autonomousTemplateHierarchy = new { schema = AutonomousHierarchySchema, input = "parentProfile", maxLayers = 16 },
        autonomousSettingsProfiles = new { schema = AutonomousSettingsSchema, input = "parentProfile", output = "settingsProfile" },
        standaloneRoutes = new
        {
            milling = new { tool = "generate_milling_geometry", layoutIds = MillingLayouts,
                multiToolTemplate = new { id = AutonomousPrefix + MultiToolMillId, label = "Multi Tool Template", parametric = false } },
            wireEdm = new { tool = "generate_wire_edm_geometry", axes = new[] { "X", "Y", "U", "V" },
                axisCounts = new[] { 2, 4 }, twoAxisId = AutonomousPrefix + TwoAxisWireId },
            turning = new { tool = "generate_lathe_layout", layoutIds = KinematicLatheLayouts.BuiltinIds },
            swiss = new
            {
                tool = "inspect_standard_template", ids = KinematicBuiltin.SwissLayouts.Select(layout => "Swiss/" + layout),
                result = "definition", runtimeBaseType = "SwissLathe2ChannelTemplate",
                explicitIds = KinematicBuiltin.SwissLayouts.Select(layout => AutonomousPrefix + AutonomousSwissPrefix + layout),
                configuredId = AutonomousPrefix + ConfiguredSwissId
            }
        },
        standaloneRobotProfiles = StandaloneRobotProfiles(),
        swissLayouts = KinematicBuiltin.SwissLayouts,
        builtin = KinematicBuiltin.Catalog(),
        millingLayouts = MillingLayouts.Select(id => new
        {
            id, canCreateDraft = true, selection = "template.standard",
            tool = "create_kinematic_draft", geometry = "generate_milling_geometry",
            check = id == MillingResources.Template ? "check_milling_resources" : null
        }).ToArray()
    };

    internal static bool IsMillingLayout(string id) => MillingLayouts.Contains(id, StringComparer.Ordinal);

    internal static object Inspect(string id, bool expand = false, int offset = 0, int limit = 100,
        string? name = null, JsonElement? setup = null, JsonElement? properties = null, JsonElement? parentProfile = null, JsonElement? robotInput = null)
    {
        if (IsAutonomous(id))
        {
            if (expand || offset != 0)
                throw new McpException("Autonomous layouts already return an explicit definition.");
            return InspectAutonomous(id, name, setup, properties, parentProfile, robotInput);
        }
        if (name != null || setup.HasValue || properties.HasValue || parentProfile.HasValue || robotInput.HasValue)
            throw new McpException("name, setup, properties, parentProfile and robotInput require an Autonomous/ identifier.");
        if (KinematicBuiltin.IsId(id))
        {
            if (expand) throw new McpException("KINEMATIC_STANDARD_EXPAND: builtin layout already returns definition");
            return KinematicBuiltin.Inspect(id);
        }

        bool milling = IsMillingLayout(id);
        if (expand && milling) throw new McpException("KINEMATIC_STANDARD_EXPAND: milling layout is already explicit");
        var stock = milling ? ReadMillingLayout(id) : Read(id);
        if (expand)
        {
            var doc = ProjectExpanded(stock.Machine, id, id, Guid.Empty);
            return OsdTools.DescribeKinematicTemplate(doc, doc.Root!.Element("SCType")!,
                new { standard = id, sha256 = stock.Hash, expand = true }, offset, limit, expandedStandard: true);
        }
        var schema = Part(stock.Machine, "Schema");
        var state = Part(stock.Machine, "MachineStateParameters");
        return new
        {
            schema = "mm.standard-template/1",
            template = new { standard = id, sha256 = stock.Hash },
            nodes = Nodes(schema).Select(node => new
            {
                id = KinematicCollisions.Id(node), parent = KinematicCollisions.Id(node.Parent!),
                type = TypeName(node), imageBinding = UniqueNode(schema, node) && !IsHolder(node)
            }).ToArray(),
            axes = Axes(state).Select(axis => new
            {
                id = KinematicCollisions.Id(axis), type = TypeName(axis), address = Address(axis),
                declaredDefaults = AxisSettings.Select(setting => (setting.Key, Value: Default(axis, setting.Value)))
                    .Where(x => x.Value != null).ToDictionary(x => x.Key, x => x.Value)
            }).ToArray(),
            settings = AxisSettings.Keys.ToArray(),
            properties = milling ? null : KinematicStandardProperties.Inspect(stock.Machine),
            propertyMetadata = milling ? null : KinematicStandardProperties.InspectMetadata(stock.Machine),
            canExpand = !milling && !HasScaleConflict(stock.Machine),
            expansionConflicts = IsRobotLayout(id) ? ScaleConflicts(stock.Machine).ToArray() : [],
            geometryRoot = "Schema"
        };
    }

    internal static XDocument Build(string id, string sha256, string name, string machineId, Guid guid,
        JsonElement axes, JsonElement images, JsonElement toolChange = default, JsonElement properties = default)
    {
        // Bind after structural edits, so a newly added slide can receive its own image.
        if (IsMillingLayout(id))
        {
            if (properties.ValueKind != JsonValueKind.Undefined) throw new McpException("KINEMATIC_STANDARD_PROPERTIES");
            return BuildMillingLayout(id, sha256, name, machineId, guid, JsonSerializer.SerializeToElement(new { }));
        }
        var stock = Read(id, sha256);
        var result = Project(stock.Machine, id, name, machineId, guid, axes, images);
        KinematicStandardProperties.Apply(stock.Machine, result.Root!.Element("SCType")!, properties);
        if (toolChange.ValueKind != JsonValueKind.Undefined)
        {
            var machine = result.Root!.Element("SCType")!;
            var overrides = Part(machine, "MachineStateParameters");
            // Validate against resolved positions without materializing inherited
            // addresses or other default values in the derivative.
            var effective = new XElement("MachineStateParameters");
            foreach (var declared in Axes(Part(stock.Machine, "MachineStateParameters")))
            {
                if (Address(declared) is not { } address) continue;
                var axis = new XElement("Axis", Literal("Address", address));
                var settings = overrides.Element(KinematicCollisions.Id(declared));
                foreach (string key in new[] { "Min", "Max" })
                    if ((settings?.Element(key) ?? declared.Element(key)) is { } field)
                        axis.Add(new XElement(field));
                effective.Add(axis);
            }
            var check = new XElement("Machine", effective);
            KinematicSettings.ToolChange(check, toolChange);
            machine.Add(check.Elements().Where(e => e != effective));
        }
        return result;
    }

    private static string? Address(XElement axis) =>
        axis.Element("Address") is { } field ? AttributeName(field, "DefaultValue") :
        TypeName(axis) switch
        {
            "TAxisXPosition" => "X", "TAxisYPosition" => "Y", "TAxisZPosition" => "Z",
            "TAxisCPosition" => "C", _ => null
        };

    internal static XDocument Project(XElement stock, string id, string name, string machineId, Guid guid,
        JsonElement axes, JsonElement images)
    {
        var sourceSchema = Part(stock, "Schema");
        var schema = new XElement("Schema");
        var nodes = Nodes(sourceSchema).ToArray();
        var state = new XElement("MachineStateParameters");
        var sourceState = Part(stock, "MachineStateParameters");
        var machine = new XElement("SCType", new XAttribute("ID", machineId), new XAttribute("Type", id),
            new XAttribute("Enabled", "True"), new XAttribute("Caption", name),
            Literal("GUID", guid.ToString("B")), Literal("Name", name), state, schema);
        if (axes.ValueKind != JsonValueKind.Undefined)
        {
            if (axes.ValueKind != JsonValueKind.Array) throw new McpException("KINEMATIC_STANDARD_AXES");
            foreach (var request in axes.EnumerateArray())
            {
                var fields = KinematicTree.Fields(request, "axes", ["id", .. AxisSettings.Keys]);
                string key = KinematicTree.ReadText(fields["id"], "axes.id");
                int range = new[] { "min", "max", "home" }.Count(k => fields[k].ValueKind != JsonValueKind.Undefined);
                if (range is 1 or 2) throw new McpException("KINEMATIC_STANDARD_AXIS_RANGE");
                if (Axes(sourceState).Where(axis => KinematicCollisions.Id(axis) == key).ToArray() is not [var declared] ||
                    state.Element(key) != null)
                    throw new McpException("KINEMATIC_STANDARD_AXIS");
                var axis = new XElement(key, new XAttribute("Type", TypeName(declared)!));
                state.Add(axis);
            }
            OsdTools.ApplyStandardAxes(machine, state, axes);
            foreach (var axis in state.Elements().ToArray())
            {
                axis.Attribute("Type")!.Remove();
                if (!axis.HasElements) axis.Remove();
            }
        }

        if (images.ValueKind != JsonValueKind.Object) throw new McpException("KINEMATIC_TEMPLATE_IMAGES");
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images.EnumerateObject())
        {
            if (!supplied.Add(image.Name)) throw new McpException("KINEMATIC_STANDARD_IMAGE");
            if (image.Name == "Schema") schema.Add(Literal("ImageFile", ""));
            else if (nodes.Where(node => KinematicCollisions.Id(node) == image.Name).ToArray() is [var node] &&
                     !IsHolder(node) && UniqueNode(sourceSchema, node))
                Overlay(node).Add(Literal("ImageFile", ""));
            else throw new McpException("KINEMATIC_STANDARD_IMAGE");
        }
        // Clear stock image references in this derivative. No OSD or CH from the installation is opened.
        foreach (var image in sourceSchema.Descendants("ImageFile"))
        {
            var owner = image.Parent!;
            if (supplied.Contains(KinematicCollisions.Id(owner))) continue;
            if (owner == sourceSchema) schema.Add(Literal("ImageFile", ""));
            else if (UniqueNode(sourceSchema, owner)) Overlay(owner).Add(Literal("ImageFile", ""));
            else throw new McpException(Invalid);
        }
        return new XDocument(new XElement("SCCollection", new XAttribute("ID", ""), machine));

        XElement Overlay(XElement source)
        {
            if (source == sourceSchema) return schema;
            string key = KinematicCollisions.Id(source);
            if (!Identifier(key) || source.Name != "SCType" || source.Parent == null ||
                source.Parent.Elements("SCType").Count(n => KinematicCollisions.Id(n) == key) != 1)
                throw new McpException(Invalid);
            var parent = Overlay(source.Parent);
            var existing = parent.Element(key);
            if (existing != null) return existing;
            var added = new XElement(key);
            parent.Add(added);
            return added;
        }
    }

    private static (XElement Machine, string Hash) Read(string id, string? expectedHash = null)
    {
        if (Robots.TryGetValue(id, out string? robotFile)) return ReadRobot(id, robotFile, expectedHash);
        if (!Resources.TryGetValue(id, out var file)) throw new McpException("KINEMATIC_STANDARD_ID");
        return ReadDeclaration(file, id, "AbstractMachine", expectedHash);
    }

    private static (XElement Machine, string Hash) ReadDeclaration(string file, string id, string parentType, string? expectedHash = null)
    {
        try
        {
            string library = MachineLibrary.PathToTemplates();
            string path = Path.Combine(library, file);
            using var stream = File.OpenRead(path);
            if (stream.Length is < 1 or > MaxBytes) throw new McpException(Invalid);
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new McpException(Invalid);
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (expectedHash != null && !string.Equals(hash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new McpException("KINEMATIC_STANDARD_HASH");
            var doc = OsdTools.LoadDraftXml(bytes);
            if (doc.Root?.Name != "SCCollection" ||
                doc.Root.Elements("SCType").Where(n => (string?)n.Attribute("ID") == id).ToArray() is not [var machine] ||
                TypeName(machine) != parentType) throw new McpException(Invalid);
            return (machine, hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or ArgumentException)
        {
            throw new McpException("KINEMATIC_STANDARD_RESOURCE");
        }
    }

    private static XElement Part(XElement parent, string name) => parent.Elements(name).ToArray() is [var child]
        ? child : throw new McpException(Invalid);
    private static IEnumerable<XElement> Nodes(XElement parent) => parent.Elements("SCType")
        .Where(n => AttributeName(n, "ID") != null && TypeName(n) != null)
        .SelectMany(node => new[] { node }.Concat(Nodes(node)));
    private static IEnumerable<XElement> Axes(XElement state) => state.Elements("SCType")
        .Where(axis => AttributeName(axis, "ID") != null && TypeName(axis) is
            "TMachineStateParameter" or "TAxisXPosition" or "TAxisYPosition" or "TAxisZPosition" or "TAxisCPosition");
    private static bool UniqueNode(XElement schema, XElement node) => Nodes(schema)
        .Count(n => KinematicCollisions.Id(n).Equals(KinematicCollisions.Id(node), StringComparison.OrdinalIgnoreCase)) == 1;
    private static bool IsHolder(XElement node) => TypeName(node) is not
        ("TMachineNode" or "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" or "TLatheSpindle" or "TRotaryTable");
    private static bool Identifier(string text) => Regex.IsMatch(text, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z");
    private static string? AttributeName(XElement node, string key) =>
        (string?)node.Attribute(key) is { } value && Identifier(value) ? value : null;
    private static string? TypeName(XElement node)
    {
        string? type = (string?)node.Attribute("Type");
        string? alternate = (string?)node.Attribute("type");
        if (type != null && alternate != null && type != alternate) throw new McpException(Invalid);
        string? value = type ?? alternate;
        return value != null && Identifier(value) ? value : null;
    }
    private static XElement Literal(string key, string value) => new(key, new XAttribute("DefaultValue", value));

    private static string? Default(XElement axis, string field)
    {
        string? value = (string?)axis.Element(field)?.Attribute("DefaultValue");
        if (value is "True" or "False" or "Continues" or "Manual" or "Indexed") return value;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double numeric) &&
            double.IsFinite(numeric) ? numeric.ToString("R", CultureInfo.InvariantCulture) : null;
    }
}

public static partial class OsdTools
{
    [McpServerTool(Name = "inspect_standard_template", ReadOnly = true, Idempotent = true),
     Description("Получить список штатных шаблонов и встроенных компоновок. По ID из builtin возвращает автономное definition. " +
        "standaloneRoutes показывает автономные генераторы для фрезерных, токарных, Swiss и проволочно-эрозионных станков. " +
        "Раздел autonomousLayouts содержит явные компоновки по ID Autonomous/… с открытыми наследуемыми свойствами. " +
        "Для базового класса по умолчанию возвращает properties с допустимыми значениями. При expand=true возвращает явное дерево и поля для edits.value. " +
        "Для create_kinematic_draft передайте встроенное definition или template из ответа и images (можно {}).")]
    public static string InspectStandardTemplate(
        [Description("Идентификатор из списка шаблонов.")] string? id = null,
        [Description("Развернуть штатный класс или модель робота в явное дерево AbstractMachine при canExpand=true.")] bool expand = false,
        [Description("Начало страницы полей с нуля при expand=true.")] int offset = 0,
        [Description("Число полей на странице от 1 до 500 при expand=true.")] int limit = 100,
        [Description("Имя экземпляра для Autonomous/ ID.")] string? name = null,
        [Description("Настройки генератора робота, токарного станка или Swiss. С parentProfile формата templateProfile это локальные изменения явной схемы.")] JsonElement? setup = null,
        [Description("Переопределения полей machineSettings автономного профиля.")] JsonElement? properties = null,
        [Description("Снимок templateProfile, settingsProfile или упорядоченная иерархия {schema,base,layers} для того же Autonomous/ ID.")] JsonElement? parentProfile = null,
        [Description("Параметры команд панели для явного робота.")] JsonElement? robotInput = null)
    {
        if (offset < 0 || limit is < 1 or > 500) throw new McpException("KINEMATIC_TEMPLATE_PAGE");
        if (id == null && (expand || name != null || setup.HasValue || properties.HasValue || parentProfile.HasValue || robotInput.HasValue))
            throw new McpException("KINEMATIC_STANDARD_ID");
        return JsonSerializer.Serialize(id == null ? KinematicStandard.List() :
            KinematicStandard.Inspect(id, expand, offset, limit, name, setup, properties, parentProfile, robotInput), JsonSerializerOptions.Web);
    }

    internal static void ApplyStandardAxes(XElement machine, XElement state, JsonElement axes) =>
        ApplyAxes(machine, state, axes, canRename: false);
}
