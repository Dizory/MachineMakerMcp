using System.ComponentModel;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public sealed record SwissBodyHashes(string OsdSha256, string ChSha256);

public static partial class OsdTools
{
    [McpServerTool(Name = "check_swiss_ch_pair", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Swiss Type A (X2 - Y). Проверить по CH ожидаемый зазор и пересечение AxisX1 и AxisB " +
        "при двух заданных углах ручной B. Две статические позы в X1, без CAM и проверки траектории. " +
        "Хеши XML, OSD и CH возьмите из audit_machine_files. Требуются CHMaker v1 с матрицами OSD.")]
    public static Task<string> CheckSwissChPair(
        [Description("Локальный XML комплекта Swiss с относительными ссылками OSD и CH.")] string path,
        [Description("SHA-256 XML в нижнем регистре.")] string sourceSha256,
        [Description("Хеши osdSha256 и chSha256 узла AxisX1.")] SwissBodyHashes fixedBody,
        [Description("Хеши osdSha256 и chSha256 узла AxisB.")] SwissBodyHashes rotatingBody,
        [Description("Ожидаемый зазор при этом значении B, 0…90 градусов.")] double separatedDeg,
        [Description("Ожидаемое пересечение при другом значении B, 0…90 градусов.")] double overlapDeg,
        [Description("Допуск вдоль оси проекции, мм.")] double toleranceMm = 0.001,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        if (!(separatedDeg is >= 0 and <= 90 && overlapDeg is >= 0 and <= 90 && separatedDeg != overlapDeg &&
              double.IsFinite(toleranceMm) && toleranceMm > 0))
            throw new McpException("SWISS_CONTACT_RANGE");

        var xml = await Snapshot(path, sourceSha256, cancellationToken, ".xml", limit: LinksXmlLimit);
        var links = ParseLinks(xml, cancellationToken).Where(l => l.ParentId is "AxisX1" or "AxisB").ToArray();
        if (links.Length != 2 || links[0].ParentId == links[1].ParentId)
            throw new McpException("SWISS_CONTACT_LAYOUT");
        var settings = ContactSettings(xml);
        var (fixedHulls, rotatingHulls) = await LoadContactPair(path, links.Single(l => l.ParentId == "AxisX1"),
            fixedBody, links.Single(l => l.ParentId == "AxisB"),
            rotatingBody, cancellationToken);
        var result = SwissTools.CompareContacts(settings, fixedHulls, rotatingHulls,
            separatedDeg, overlapDeg, toleranceMm, cancellationToken);
        return new
        {
            schema = "mm.swiss-ch-pair/1", frame = "X1", units = "mm", sourceSha256, fixedBody, rotatingBody,
            fixedHullCount = fixedHulls.Length, rotatingHullCount = rotatingHulls.Length,
            settings.InitialDeg, settings.DesignDeg, settings.CenterInX1Mm, toleranceMm,
            result.Separation, result.Overlap, result.Matches,
            shapeMatchChecked = false, camVerified = false, motionChecked = false
        };
    });

    private static async Task<(HullContact.Hull[], HullContact.Hull[])> LoadContactPair(
        string path, LinkOccurrence first, SwissBodyHashes fixedBody, LinkOccurrence second,
        SwissBodyHashes rotatingBody, CancellationToken cancellationToken, bool allowShared = false)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        int remaining = LinksByteLimit;
        var files = new Dictionary<string, (string Digest, byte[] Data)>(StringComparer.OrdinalIgnoreCase);

        async Task<byte[]> Read(string? reference, string extension, string digest)
        {
            if (reference == null || RelativeModel(reference, extension) is not { } relative)
                throw new McpException("SWISS_CONTACT_PATH");
            if (files.TryGetValue(relative, out var snapshot))
            {
                if (!allowShared) throw new McpException("SWISS_CONTACT_PATH");
                if (snapshot.Digest != digest) throw new McpException("SWISS_CONTACT_DIGEST_MISMATCH");
                return snapshot.Data;
            }
            if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
                throw new McpException("SWISS_CONTACT_DIGEST_FORMAT");
            var file = LocalSnapshot.LocalPath(Path.Combine(folder, relative), "SWISS_CONTACT_PATH");
            byte[] data = await LocalSnapshot.Read(file, "SWISS_CONTACT", cancellationToken, remaining);
            remaining -= data.Length;
            if (Hash(data) != digest) throw new McpException("SWISS_CONTACT_DIGEST_MISMATCH");
            files.Add(relative, (digest, data));
            return data;
        }

        async Task<HullContact.Hull[]> Load(LinkOccurrence link, SwissBodyHashes pins)
        {
            if (pins is null) throw new McpException("SWISS_CONTACT_DIGEST_FORMAT");
            var image = await Read(link.Reference, ".osd", pins.OsdSha256);
            var info = OsdExchange.Read(image, cancellationToken, out int offset);
            var surface = OsdSurfaceOrder.Measure(image, offset, info.matrixRowMajor, cancellationToken);
            // CH vertices already include the image transform, including rounding in older OSD files.
            if (surface.DegenerateCount is not int degenerate ||
                surface.TriangleCount == degenerate) throw new McpException("SWISS_CONTACT_SURFACE");
            var ch = await Read(link.ChReference, ".ch", pins.ChSha256);
            return ChGeometry.Decode(ch, info.matrixRowMajor, cancellationToken);
        }

        return (await Load(first, fixedBody), await Load(second, rotatingBody));
    }

    internal sealed record ContactSetup(double InitialDeg, double DesignDeg, double[] CenterInX1Mm, double ThicknessMm,
        SwissTools.HolderPositions? Holders = null, XmlAxisParameter[]? XmlAxisParameters = null);

    // ParseLinks already checked the depth and the number of images before this bounded XML read.
    private static ContactSetup ContactSettings(byte[] xml, bool readAudit = false)
    {
        const string error = "SWISS_CONTACT_LAYOUT";
        static XElement One(XElement parent, string name) =>
            parent.Elements(name).Take(2).ToArray() is [var node] ? node : throw new McpException(error);
        static string Value(XElement parent, string name) =>
            (string?)One(parent, name).Attribute("DefaultValue") ?? throw new McpException(error);
        static double Number(XElement parent, string name) =>
            double.TryParse(Value(parent, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                && double.IsFinite(value) ? value : throw new McpException(error);

        using var buffer = new MemoryStream(xml, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = LinksXmlLimit
        });
        var root = XElement.Load(reader);
        if (root.Name != "SCCollection" ||
            root.Elements("SCType").Where(n => (string?)n.Attribute("Type") == "SwissLathe2ChannelTemplate")
                .Take(2).ToArray() is not [var machine] || (string?)machine.Attribute("Enabled") != "True")
            throw new McpException(error);
        var schema = One(machine, "Schema");
        var x1 = One(One(schema, "AxisY1"), "AxisX1");
        var b = One(x1, "AxisB");
        // HeadFrame assumes the inherited SwissTemplate joint. A reversed Scale, for
        // example, would swing the head the other way in both preview and CH checks.
        XElement? Override(string name) => b.Elements()
            .Where(n => n.Name.LocalName == name || (string?)n.Attribute("ID") == name)
            .Take(2).ToArray() switch
            {
                [] => null,
                [var node] => node,
                _ => throw new McpException(error)
            };
        if (Override("Matrix") != null || Override("Direction") != null ||
            Override("Point") != null || Override("DesignTimeAxisValue") != null ||
            Override("AxisType") is { } kind && (string?)kind.Attribute("DefaultValue") != "Rotary" ||
            Override("ParameterName") is { } parameter && (string?)parameter.Attribute("DefaultValue") != "AxisBPos" ||
            Override("Scale") is { } scale && (!double.TryParse((string?)scale.Attribute("DefaultValue"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) || factor != 1))
            throw new McpException(error);
        if ((string?)x1.Attribute("ID") is not (null or "AxisX1") ||
            (string?)b.Attribute("ID") is not (null or "AxisB"))
            throw new McpException(error);
        _ = One(x1, "ImageFile");
        _ = One(b, "ImageFile");
        var dimensions = One(machine, "MachineDimensions");
        var axis = One(dimensions, "BAxis");
        var joint = One(One(machine, "MachineStateParameters"), "AxisBPos");
        var types = schema.Elements("SCType").Where(n => (string?)n.Attribute("ID") == "MechanismType").ToArray();
        if (types is not [var type] || (string?)type.Attribute("DefaultValue") != "SwissType2FBMachine" ||
            Value(axis, "Enabled") != "True" || Value(joint, "AxisControl") != "Manual" ||
            Number(joint, "Min") != 0 || Number(joint, "Max") != 90)
            throw new McpException(error);
        double initial = Number(joint, "InitialValue");
        double design = joint.Element("DesignTimeValue") == null ? 0 : Number(joint, "DesignTimeValue");
        if (initial is < 0 or > 90 || design is < 0 or > 90) throw new McpException(error);
        var parameters = readAudit ? ReadSwissAxisParameters(machine) : null;
        // A conflicting ID can make an otherwise well-formed AxisBPos ambiguous for the pose.
        if (parameters?.Any(p => p.Axis == "B" && p.Status != "ok") == true)
            throw new McpException(error);
        return new(initial, design, [Number(axis, "CenterX"), Number(axis, "CenterY"), Number(axis, "CenterZ")],
            Number(One(dimensions, "AxialTools"), "Thickness"),
            readAudit ? ReadSwissHolders(dimensions, x1, b) : null, parameters);
    }
}
