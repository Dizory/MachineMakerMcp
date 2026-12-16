using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissOutput
{
    internal const string Version = "mm.swiss-files/1";
    private const string Error = "SWISS_OUTPUT_INVALID";

    internal static async Task<MillingInventory> Verify(string folder, string id, string guid, string? editorVersion,
        double initial, double design, double[] centerInX1Mm, double thicknessMm,
        IReadOnlyDictionary<string, byte[]> images, CancellationToken token, SwissTools.HolderPositions? holders = null,
        bool includeSpindles = false, string[]? nodeRoles = null, string[]? chStems = null,
        SwissHulls.Result[]? hulls = null, bool builtIn = false)
    {
        token.ThrowIfCancellationRequested();
        holders ??= SwissTools.HolderPositions.Default;
        string[] roles = nodeRoles is null ? [] : [.. nodeRoles];
        if (roles.Length > 0) SwissImageNodes.Validate(roles);
        string[] axes = includeSpindles ? ["AxisB", "AxisC1", "AxisC2", "AxisX1"] : ["AxisB", "AxisX1"];
        string[] stems = [.. axes, .. roles.Select(SwissImageNodes.Stem)];
        if (id is null || !Regex.IsMatch(id, @"\AMM_[0-9a-f]{32}\z") ||
            !Guid.TryParseExact(guid, "B", out var value) || value == Guid.Empty ||
            (guid.Length != 38 || guid[0] != '{' || guid[^1] != '}') ||
            (builtIn ? editorVersion != null : string.IsNullOrWhiteSpace(editorVersion)) ||
            !InRange(initial) || !InRange(design) || centerInX1Mm is not { Length: 3 } ||
            !centerInX1Mm.All(double.IsFinite) || !double.IsFinite(thicknessMm) || thicknessMm <= 0 ||
            holders.Lathe7 is not { Length: 3 } || !holders.Lathe7.All(double.IsFinite) ||
            holders.Axial11 is not { Length: 3 } || !holders.Axial11.All(double.IsFinite) ||
            images is null || images.Count != stems.Length ||
            !images.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(stems))
            throw new InvalidDataException(Error);

        string xml = id + ".xml";
        // The skeleton workspace has links but no user geometry. Only the final package carries CH.
        var generated = (hulls ?? []).ToDictionary(h => h.Model, StringComparer.Ordinal);
        if (hulls != null && !generated.Keys.ToHashSet(StringComparer.Ordinal)
            .SetEquals((chStems ?? []).Select(stem => $"Images/{stem}.ch")))
            throw new InvalidDataException(Error);
        string[] imageFiles = stems.Select(stem => stem + ".osd")
            .Concat(generated.Keys.Select(k => k[7..])).Order(StringComparer.Ordinal).ToArray();
        string[] paths = [.. imageFiles.Select(file => "Images/" + file), xml];
        var entries = new MillingInventory.Entry[paths.Length];
        try
        {
            folder = LocalSnapshot.LocalPath(Path.TrimEndingDirectorySeparator(folder), Error);
            CheckFileSet(folder, xml, imageFiles, token);
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                bool isXml = path == xml;
                string local = LocalSnapshot.LocalPath(Path.Combine(folder, path), Error);
                byte[] saved = await LocalSnapshot.Read(local, "SWISS_OUTPUT", token,
                    isXml ? MillingInventory.SmallLimit : MillingInventory.ImageLimit);
                if (isXml)
                    VerifyXml(saved, id, guid, editorVersion, initial, design, centerInX1Mm, thicknessMm, holders,
                        includeSpindles, roles, stems.Length, chStems, builtIn);
                else if (generated.TryGetValue(path, out var hull))
                {
                    if (OsdTools.Hash(saved) != hull.Sha256 || OsdTools.Hash(images[path[7..^3]]) != hull.SourceOsdSha256)
                        throw new InvalidDataException(Error);
                }
                else
                {
                    var expected = images[path[7..^4]];
                    if (builtIn && !expected.AsSpan().SequenceEqual(saved))
                        throw new InvalidDataException(Error);
                    VerifyImage(expected, saved, token);
                }
                entries[i] = new(path, saved.Length, Convert.ToHexStringLower(SHA256.HashData(saved)));
            }
            CheckFileSet(folder, xml, imageFiles, token);
            return new MillingInventory(Version, entries);
        }
        catch (Exception ex) when (ex is McpException or XmlException or UnauthorizedAccessException or ArgumentException ||
            (ex is IOException && ex is not InvalidDataException))
        {
            throw new InvalidDataException(Error, ex);
        }
    }

    private static bool InRange(double angle) => angle is >= 0 and <= 90;

    private static void CheckFileSet(string folder, string xml, string[] imageFiles, CancellationToken token)
    {
        void Check(string directory, string[] files, bool expectImages)
        {
            var info = new DirectoryInfo(directory);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(Error);
            var pending = files.ToHashSet(StringComparer.Ordinal);
            foreach (var item in info.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException(Error);
                if (expectImages && item is DirectoryInfo images && item.Name == "Images")
                {
                    Check(images.FullName, imageFiles, false);
                    expectImages = false;
                }
                else if (item is not FileInfo || !pending.Remove(item.Name))
                    throw new InvalidDataException(Error);
            }
            if (expectImages || pending.Count != 0) throw new InvalidDataException(Error);
        }

        Check(folder, [xml], true);
    }

    private static void VerifyXml(byte[] bytes, string id, string guid, string? editorVersion,
        double initial, double design, double[] centerInX1Mm, double thicknessMm, SwissTools.HolderPositions holders,
        bool includeSpindles, string[] nodeRoles, int imageCount, string[]? chStems, bool builtIn)
    {
        using var buffer = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(buffer, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MillingInventory.SmallLimit
        });
        var document = new XmlDocument { XmlResolver = null };
        document.Load(reader);

        if (document.DocumentElement is not { Name: "SCCollection", NamespaceURI: "" } root)
            throw new InvalidDataException(Error);
        var machine = Single(root, "SCType[@Type='SwissLathe2ChannelTemplate']");
        foreach (XmlElement sibling in root.ChildNodes.OfType<XmlElement>())
        {
            if (sibling != machine && (sibling.Name != "SCType" || sibling.NamespaceURI != "" ||
                sibling.GetAttribute("ID") != "SchemeContentHash"))
                throw new InvalidDataException(Error);
        }
        if (root.SelectNodes("SCType[@ID='SchemeContentHash']")!.Count != (builtIn ? 0 : 1) ||
            machine.GetAttribute("ID") != id || machine.GetAttribute("Caption") != id ||
            machine.GetAttribute("Enabled") != "True" ||
            Default(machine, "GUID") != guid || Default(machine, "Name") != id)
            throw new InvalidDataException(Error);

        SwissHulls.VerifyReferences(root, chStems);
        var schema = Single(machine, "Schema");
        if (Default(schema, "SCType[@ID='MechanismType']") != "SwissType2FBMachine")
            throw new InvalidDataException(Error);
        var x1 = Single(Single(schema, "AxisY1"), "AxisX1");
        var b = Single(x1, "AxisB");
        if (!SwissAxisBDeclaration.Matches(x1, b) ||
            root.SelectNodes(".//*[local-name()='ImageFile']")!.Count != imageCount ||
            Default(x1, "ImageFile") != @"Images\AxisX1.osd" || Default(b, "ImageFile") != @"Images\AxisB.osd")
            throw new InvalidDataException(Error);
        if (includeSpindles)
        {
            var c1 = Single(Single(schema, "AxisZ1"), "AxisC1");
            var c2 = Single(Single(Single(schema, "AxisX2"), "AxisZ2"), "AxisC2");
            if (Default(c1, "ImageFile") != @"Images\AxisC1.osd" ||
                Default(c2, "ImageFile") != @"Images\AxisC2.osd")
                throw new InvalidDataException(Error);
            Single(c1, "MainSpindle");
            Single(c2, "SubSpindle");
        }
        foreach (string role in nodeRoles)
        {
            var node = schema;
            string path = SwissImageNodes.XmlPath(role);
            if (path.Length > 0)
                foreach (string component in path.Split('/'))
                    node = Single(node, component);
            string stem = SwissImageNodes.Stem(role);
            if (Default(node, "ImageFile") != $@"Images\{stem}.osd" ||
                node.SelectSingleNode("*[local-name()='Matrix']") is not null)
                throw new InvalidDataException(Error);
        }

        var dimensions = Single(machine, "MachineDimensions");
        var center = Single(dimensions, "BAxis");
        if (Default(center, "Enabled") != "True") throw new InvalidDataException(Error);
        Number(center, "CenterX", centerInX1Mm[0]);
        Number(center, "CenterY", centerInX1Mm[1]);
        Number(center, "CenterZ", centerInX1Mm[2]);
        var lathe = holders.Lathe7;
        var axial = holders.Axial11;
        VerifyTool(dimensions, "LatheTools", 7, lathe[2], -lathe[0], -lathe[1]);
        VerifyTool(dimensions, "AxialTools", 11, -axial[1], -axial[0], -axial[2]);
        Number(Single(dimensions, "AxialTools"), "Thickness", thicknessMm);

        var joint = Single(Single(machine, "MachineStateParameters"), "AxisBPos");
        if (Default(joint, "AxisControl") != "Manual" || !SwissAxisBDeclaration.UnambiguousAngles(joint))
            throw new InvalidDataException(Error);
        Number(joint, "Min", 0);
        Number(joint, "Max", 90);
        Number(joint, "InitialValue", initial);
        // The serializer omits DesignTimeValue at its default of zero.
        if (design != 0 || joint.SelectSingleNode("DesignTimeValue") != null)
            Number(joint, "DesignTimeValue", design);
        if (builtIn)
        {
            if (machine.SelectNodes($"./*[@ID='{EditorBuild.Node}' or local-name()='{EditorBuild.Node}']")!.Count != 0)
                throw new InvalidDataException(Error);
        }
        else EditorBuild.VerifyXml(machine, editorVersion);
    }

    private static XmlElement Single(XmlElement parent, string path)
    {
        var nodes = parent.SelectNodes(path)!;
        if (nodes.Count != 1 || nodes[0] is not XmlElement result)
            throw new InvalidDataException(Error);
        return result;
    }

    private static string Default(XmlElement parent, string path) => Single(parent, path).GetAttribute("DefaultValue");

    private static void Number(XmlElement parent, string path, double expected)
    {
        if (!double.TryParse(Default(parent, path), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            value != expected)
            throw new InvalidDataException(Error);
    }

    private static void VerifyTool(XmlElement dimensions, string group, int number, double x, double y, double z)
    {
        var block = Single(dimensions, group);
        VerifyHolderOffsets(block);
        var tool = Single(block, "Tool1");
        if (Default(tool, "Enabled") != "True") throw new InvalidDataException(Error);
        Number(tool, "N", number);
        VerifyCoordinate(Single(tool, "X"), x);
        VerifyCoordinate(Single(tool, "Y"), y);
        VerifyCoordinate(Single(tool, "Z"), z);
    }

    private static void VerifyCoordinate(XmlElement field, double expected)
    {
        string text = field.GetAttribute("DefaultValue").Replace(',', '.');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            !double.IsFinite(value) || value != expected)
            throw new InvalidDataException(Error);
    }

    // Keep minimal output valid. Explicit group offsets and steps must agree
    // with the pose audit, which derives the holder position from Tool1 alone.
    private static void VerifyHolderOffsets(XmlElement block)
    {
        static bool IsSetting(string name) => name is "OffsetX" or "OffsetY" or "OffsetZ" or "Step" or "StepY";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in block.ChildNodes.OfType<XmlElement>())
        {
            if (!IsSetting(field.LocalName) && !IsSetting(field.GetAttribute("ID"))) continue;
            if (field.NamespaceURI != "" || !seen.Add(field.Name) ||
                (field.Name == "StepY" && block.Name != "AxialTools") ||
                field.Attributes.OfType<XmlAttribute>().Any(a => a.Name is not ("DefaultValue" or "Visible")) ||
                field.ChildNodes.OfType<XmlElement>().Any() || !string.IsNullOrWhiteSpace(field.InnerText))
                throw new InvalidDataException(Error);
            VerifyCoordinate(field, 0);
        }
    }

    private static void VerifyImage(byte[] expected, byte[] saved, CancellationToken token)
    {
        if (expected is not { Length: > 0 and <= MillingInventory.ImageLimit }) throw new InvalidDataException(Error);
        int matrix = MatrixOffset(expected, token);
        // The native writer can change the last bits of the rotation, never the record position or mesh.
        int end = matrix + 16 * sizeof(double);
        if (saved.Length != expected.Length || !expected.AsSpan(0, matrix).SequenceEqual(saved.AsSpan(0, matrix)) ||
            !expected.AsSpan(end).SequenceEqual(saved.AsSpan(end)))
            throw new InvalidDataException(Error);
        for (int i = matrix; i < end; i += sizeof(double))
        {
            double before = BinaryPrimitives.ReadDoubleLittleEndian(expected.AsSpan(i));
            double after = BinaryPrimitives.ReadDoubleLittleEndian(saved.AsSpan(i));
            if (!(Math.Abs(before - after) <= 1e-8)) throw new InvalidDataException(Error);
        }
    }

    private static int MatrixOffset(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        const int headerSize = 105;
        if (bytes.Length < headerSize ||
            bytes[..100].IndexOf("OpenGL stream file (version 2.00)"u8) < 0 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[101..]) != 2)
            throw new InvalidDataException(Error);
        int matrix = -1;
        for (int offset = headerSize; offset < bytes.Length; offset = MachineTools.NextRecord(bytes, offset))
        {
            token.ThrowIfCancellationRequested();
            if (bytes[offset] != 7) continue;
            if (matrix >= 0) throw new InvalidDataException(Error);
            matrix = offset + 1;
        }
        return matrix >= 0 ? matrix : throw new InvalidDataException(Error);
    }
}
