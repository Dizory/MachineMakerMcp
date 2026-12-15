using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicLatheConnectors
{
    private const string Chuck = "IsChuckConnectorNode";
    private const string Turret = "IsTurretHeadConnectorNode";
    private const string Selector = "IsMechanismSelectorConnector";
    private const string UserConnector = "IsUserConnector";
    private const string FixedLocation = "IsFixedLocation";
    private const string Calibrated = "IsCalibrated";
    private static readonly string[] Rotation = ["TRotateX", "TRotateY", "TRotateZ"];
    private static readonly string[] Origin = ["TTranslateX", "TTranslateY", "TTranslateZ"];

    internal sealed record Transform(string Type, string Value);
    internal sealed record Descriptor(string Id, string Owner, string Kind, string Caption, bool Empty,
        bool FixedLocation, bool Calibrated, bool MechanismSelector, double[]? Origin,
        double[]? Rotation, Transform[] Matrix);

    internal static void Apply(XElement machine, JsonElement input, bool allowSelector = false)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return;
        if (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() > 64 ||
            KinematicTemplateEditor.Type(machine) != "AbstractMachine" ||
            (string?)machine.Element("Group")?.Attribute("DefaultValue") != "LatheMilling")
            throw Error("Ожидается явная схема AbstractMachine группы LatheMilling и до 64 разъёмов.");
        var schema = Schema(machine);
        var edited = new Dictionary<XElement, HashSet<string>>();
        foreach (var item in input.EnumerateArray())
        {
            var fields = KinematicTree.Fields(item, "latheConnectors",
                "id", "owner", "kind", "selector", "caption", "origin", "rotation", "fixedLocation", "calibrated");
            string id = KinematicTree.ReadText(fields["id"], "latheConnectors.id");
            string ownerId = KinematicTree.ReadText(fields["owner"], "latheConnectors.owner");
            KinematicTree.CheckId(id, "latheConnectors.id");
            var owner = ResolveOwner(schema, ownerId);
            if (!edited.TryGetValue(owner, out var ids))
                edited.Add(owner, ids = new(StringComparer.OrdinalIgnoreCase));
            if (!ids.Add(id)) throw Error("Дублирование разъёма " + id);
            var matches = owner.Elements().Where(e => string.Equals(KinematicCollisions.Id(e), id,
                StringComparison.OrdinalIgnoreCase)).ToArray();
            bool mounted = fields["selector"].ValueKind != JsonValueKind.Undefined;
            if (mounted && (!allowSelector || matches.Length != 1 || !Flag(matches[0], Selector) ||
                matches[0].Elements().Where(e => KinematicTemplateEditor.Type(e) == "TCaseNode").ToArray() is not [var declared] ||
                KinematicCollisions.Id(declared) != KinematicTree.ReadText(fields["selector"], "latheConnectors.selector") ||
                fields["origin"].ValueKind != JsonValueKind.Undefined || fields["rotation"].ValueKind != JsonValueKind.Undefined))
                throw Error("Для установки требуется одноимённый разъём equipment с заданным селектором.");
            if (matches.Length > 1 || matches.Length == 1 &&
                (!mounted && !IsNativeConnector(matches[0]) || KinematicCollisions.Id(matches[0]) != id))
                throw Error("Неоднозначный ID или совпадение с обычным узлом: " + id);
            var port = matches.SingleOrDefault();
            if (!mounted && port != null && !Empty(port)) throw Error("Разъём содержит подключение или неизвестное содержимое: " + id);
            string? oldKind = port == null || mounted ? null : Kind(port);
            string kind = KinematicTree.ReadText(fields["kind"], "latheConnectors.kind", oldKind);
            if (kind is not ("mainChuck" or "subChuck" or "turret") &&
                !(kind == "chuck" && oldKind == "chuck" && fields["kind"].ValueKind == JsonValueKind.Undefined))
                throw Error("Для нового разъёма укажите mainChuck, subChuck или turret.");
            if (oldKind != null && (oldKind == "turret") != (kind == "turret"))
                throw Error("Класс существующего разъёма нельзя изменить: " + id);

            string caption = KinematicTree.ReadText(fields["caption"], "latheConnectors.caption",
                port != null && oldKind == kind ? (string?)port.Attribute("Caption") ?? DefaultCaption(kind) : DefaultCaption(kind));
            if (caption.Length > 120 || kind != "turret" && ChuckKind(caption) != kind)
                throw Error("Подпись патрона должна содержать main или sub, соответствующее роли, без второго маркера: " + id);
            double[]? origin = ReadVector(fields["origin"], "origin");
            double[]? rotation = ReadVector(fields["rotation"], "rotation");
            bool? fixedLocation = Option(fields["fixedLocation"], "fixedLocation");
            bool? calibrated = Option(fields["calibrated"], "calibrated");

            if (port == null)
            {
                port = new XElement("SCType", new XAttribute("ID", id), new XAttribute("Type", "TMachineNode"),
                    new XAttribute(kind == "turret" ? Turret : Chuck, "True"), new XAttribute(UserConnector, "True"));
                if (kind != "turret") port.SetAttributeValue(Selector, "True");
                owner.Add(port);
            }
            if (mounted)
            {
                port.SetAttributeValue(kind == "turret" ? Turret : Chuck, "True");
                port.SetAttributeValue(UserConnector, "True");
            }
            port.SetAttributeValue("Caption", caption);
            SetFlag(port, FixedLocation, fixedLocation);
            SetFlag(port, Calibrated, calibrated);
            if (origin != null || rotation != null) SetPose(port, origin, rotation);
        }
    }

    internal static Descriptor[] Describe(XElement machine)
    {
        var schema = Schema(machine);
        return schema.Descendants().Where(IsNativeConnector).Select(port =>
        {
            var matrix = port.Elements("Matrix").SelectMany(e => e.Elements()).Where(e =>
                KinematicTemplateEditor.Type(e) is not null && e.Attribute("DefaultValue") != null).Select(e =>
                    new Transform(KinematicTemplateEditor.Type(e)!, (string)e.Attribute("DefaultValue")!)).ToArray();
            bool supported = port.Elements("Matrix").Take(2).Count() < 2 &&
                port.Elements("Matrix").SelectMany(e => e.Elements()).Count() == matrix.Length &&
                matrix.All(t => Origin.Contains(t.Type) || Rotation.Contains(t.Type));
            return new Descriptor(KinematicCollisions.Id(port), Path(port.Parent!, schema), Kind(port),
                (string?)port.Attribute("Caption") ?? "", Empty(port), Flag(port, FixedLocation),
                Flag(port, Calibrated), Flag(port, Chuck) || Flag(port, Selector),
                supported ? NumericMatrix(matrix, Origin) : null,
                supported ? NumericMatrix(matrix, Rotation) : null, matrix);
        }).ToArray();
    }

    internal static bool IsNativeConnector(XElement element) => element.Name == "SCType" &&
        KinematicTemplateEditor.Type(element) == "TMachineNode" &&
        Flag(element, Chuck) != Flag(element, Turret);

    internal static bool IsConnectorAttribute(XElement element, XAttribute attribute) =>
        IsNativeConnector(element) && attribute.Name.Namespace == XNamespace.None &&
        attribute.Name.LocalName is Chuck or Turret or Selector or UserConnector or FixedLocation or Calibrated &&
        attribute.Value is "True" or "False";

    private static XElement Schema(XElement machine) => machine.Elements("Schema").ToArray() is [var schema]
        ? schema : throw Error("Ожидается один Schema.");

    private static bool IsOwner(XElement element) =>
        KinematicTemplateEditor.Type(element) is "TMachineNode" or "TMachineAxis" or "TToolAxisX" or "TToolAxisY" or "TToolAxisZ" &&
        element.Attribute("IsFloor") == null && !IsNativeConnector(element) &&
        element.Attribute(Selector) == null && element.Attribute(UserConnector) == null &&
        !KinematicCollisions.Id(element).StartsWith("ConnectorBlock", StringComparison.OrdinalIgnoreCase) &&
        !(KinematicTemplateEditor.Type(element) == "TMachineNode" &&
          element.Elements().Any(child => KinematicTemplateEditor.Type(child) is "TWorkpieceHolderNode" or "TToolHolderNode"));

    private static XElement ResolveOwner(XElement schema, string id)
    {
        if (id is "Schema" or "Base") return schema;
        XElement[] matches;
        if (id.StartsWith("Schema/", StringComparison.Ordinal))
        {
            XElement parent = schema;
            foreach (string part in id.Split('/').Skip(1))
            {
                matches = parent.Elements().Where(e => KinematicCollisions.Id(e) == part && IsOwner(e)).ToArray();
                if (matches is not [var owner]) throw Error("Неоднозначный или отсутствующий владелец: " + id);
                parent = owner;
            }
            return parent;
        }
        matches = schema.Descendants().Where(e => KinematicCollisions.Id(e) == id && IsOwner(e) &&
            e.Ancestors().TakeWhile(a => a != schema).All(IsOwner)).ToArray();
        return matches is [var unique] ? unique : throw Error("Укажите уникальный ID владельца или путь от Schema: " + id);
    }

    private static string Path(XElement owner, XElement schema) => "Schema" +
        string.Concat(owner.AncestorsAndSelf().TakeWhile(e => e != schema).Reverse().Select(e => "/" + KinematicCollisions.Id(e)));

    private static bool Empty(XElement port)
    {
        foreach (var child in port.Elements().Where(e => e.Name != "Matrix"))
        {
            var selector = KinematicTemplateEditor.Type(child) == "TCaseNode" ? child :
                ResolveSelectorReference(port, child);
            if (selector == null || selector.Elements().Any(e => e.Name != "ActiveNode" ||
                e.HasElements || !string.IsNullOrWhiteSpace(e.Value) ||
                !string.IsNullOrEmpty((string?)e.Attribute("DefaultValue"))))
                return false;
        }
        return true;
    }

    private static XElement? ResolveSelectorReference(XElement port, XElement child)
    {
        if (!Flag(port, Chuck) && !Flag(port, Selector) || child.Name != "SCType" ||
            child.HasElements || !string.IsNullOrWhiteSpace(child.Value) ||
            KinematicTemplateEditor.Type(child) is not { } target ||
            !string.IsNullOrEmpty((string?)child.Attribute("DefaultValue")))
            return null;
        var matches = port.Document?.Root?.Elements("SCType").Where(e =>
            KinematicTemplateEditor.Type(e) == "TCaseNode" && KinematicCollisions.Id(e) == target).Take(2).ToArray();
        return matches is [var selector] ? selector : null;
    }

    private static string Kind(XElement port) => Flag(port, Turret) ? "turret" : ChuckKind((string?)port.Attribute("Caption") ?? "");

    private static string ChuckKind(string caption)
    {
        bool main = caption.Contains("main", StringComparison.OrdinalIgnoreCase);
        bool sub = caption.Contains("sub", StringComparison.OrdinalIgnoreCase);
        return main == sub ? "chuck" : main ? "mainChuck" : "subChuck";
    }

    private static string DefaultCaption(string kind) => kind switch
    {
        "mainChuck" => "Main chuck connector",
        "subChuck" => "Sub chuck connector",
        "turret" => "Turret head connector",
        _ => "Chuck connector"
    };

    private static bool Flag(XElement node, string key) => (string?)node.Attribute(key) == "True";

    private static void SetFlag(XElement node, string key, bool? value)
    {
        if (value.HasValue) node.SetAttributeValue(key, value.Value ? "True" : null);
    }

    private static bool? Option(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw Error("Ожидается логическое значение: " + name)
    };

    private static double[]? ReadVector(JsonElement value, string name)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            throw Error("Ожидаются три числа: " + name);
        return value.EnumerateArray().Select(v => KinematicSettings.Number(v, "latheConnectors." + name)).ToArray();
    }

    private static double[]? NumericMatrix(Transform[] matrix, string[] types)
    {
        var result = new double[types.Length];
        foreach (var item in matrix)
        {
            int index = Array.IndexOf(types, item.Type);
            if (index < 0) continue;
            if (!double.TryParse(item.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return null;
            result[index] += value;
            if (!double.IsFinite(result[index])) return null;
        }
        return result;
    }

    private static void SetPose(XElement port, double[]? origin, double[]? rotation)
    {
        var matrices = port.Elements("Matrix").ToArray();
        if (matrices.Length > 1) throw Error("Дублирование Matrix.");
        var matrix = matrices.SingleOrDefault() ?? new XElement("Matrix");
        if (matrix.Parent == null) port.AddFirst(matrix);
        if (matrix.Elements().Any(e => !Rotation.Contains(KinematicTemplateEditor.Type(e)) &&
            !Origin.Contains(KinematicTemplateEditor.Type(e))))
            throw Error("В Matrix есть неподдерживаемые преобразования.");
        if (rotation != null) Replace(Rotation, rotation, prepend: true);
        if (origin != null) Replace(Origin, origin, prepend: false);
        if (!matrix.HasElements) matrix.Remove();

        void Replace(string[] types, double[] values, bool prepend)
        {
            matrix.Elements().Where(e => types.Contains(KinematicTemplateEditor.Type(e))).Remove();
            var rest = matrix.Elements().Select(KinematicCollisions.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int next = 1;
            var items = new List<XElement>();
            for (int i = 0; i < types.Length; i++)
            {
                if (values[i] == 0) continue;
                string candidate;
                do { candidate = "T" + (next++).ToString(CultureInfo.InvariantCulture); }
                while (!rest.Add(candidate));
                items.Add(new XElement("SCType", new XAttribute("ID", candidate), new XAttribute("Type", types[i]),
                    new XAttribute("DefaultValue", values[i])));
            }
            if (prepend) matrix.AddFirst(items);
            else matrix.Add(items);
        }
    }

    private static McpException Error(string message) => new("KINEMATIC_LATHE_CONNECTOR: " + message);
}
