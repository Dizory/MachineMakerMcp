using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Static read only. Do not resolve templates, image paths or any external resources from the file.
internal static class ReferenceCheck
{
    private const double Tolerance = 1e-8;
    private const string PathError = "REFERENCE_XML_PATH";
    private const string FormatError = "REFERENCE_XML_FORMAT";
    private const string Unsupported = "REFERENCE_NOT_APPLICABLE";

    internal static async Task<byte[]> Read(string path, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || path.Length < 7 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('/' or '\\') ||
            !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            throw new McpException(PathError);

        var parts = path[3..].Split('/', '\\');
        if (parts.Any(p => p.Length is 0 or > 255 || p.EndsWith('.') || p.EndsWith(' ') ||
            p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(p, @"\A(?:con|prn|aux|nul|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\.|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
            throw new McpException(PathError);
        try
        {
            string root = path[..2] + "\\";
            if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
                throw new McpException(PathError);
            return await LocalSnapshot.Read(AssemblyTools.LocalFile(root, string.Join('/', parts)),
                "REFERENCE_XML", token);
        }
        catch (McpException ex) when (ex.Message == "MODEL_LINK") { throw new McpException(PathError); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException("REFERENCE_XML_NOT_FOUND");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new McpException("REFERENCE_XML_READ_FAILED");
        }
    }

    private static XElement Parse(byte[] bytes)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024,
            IgnoreComments = true, IgnoreWhitespace = true
        };
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            // Bound depth and total markup before constructing the tree.
            using (var scan = XmlReader.Create(stream, settings))
            {
                int budget = 100_000;
                while (scan.Read())
                {
                    budget -= 1 + scan.AttributeCount;
                    if (scan.Depth > 64 || budget < 0) throw new McpException(FormatError);
                    if (scan.NamespaceURI.Length != 0 || scan.NodeType == XmlNodeType.ProcessingInstruction)
                        throw new McpException(Unsupported);
                }
            }
            stream.Position = 0;
            using var reader = XmlReader.Create(stream, settings);
            return XElement.Load(reader);
        }
        catch (XmlException) { throw new McpException(FormatError); }
    }

    private static XElement One(IEnumerable<XElement> nodes)
    {
        var found = nodes.Take(2).ToArray();
        return found.Length == 1 ? found[0] : throw new McpException(Unsupported);
    }

    private static string Field(XElement node, string key) =>
        (string?)One(node.Elements(key)).Attribute("DefaultValue") ?? throw new McpException(Unsupported);

    private static double Number(string? text)
    {
        if (text == null || text.Contains('\0') || !double.TryParse(text,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new McpException(Unsupported);
        return value;
    }

    private static double[] Translation(XElement node)
    {
        var result = new double[3];
        if (node.Elements("SCType").Any(e => (string?)e.Attribute("Type") == "Matrix"))
            throw new McpException(Unsupported);
        if (node.Element("Matrix") == null) return result;
        var matrix = One(node.Elements("Matrix"));
        if (!matrix.HasElements || matrix.HasAttributes || !string.IsNullOrWhiteSpace(matrix.Value))
            throw new McpException(Unsupported);
        HashSet<string> ids = [];
        HashSet<int> components = [];
        foreach (var op in matrix.Elements())
        {
            var index = (string?)op.Attribute("Type") switch
            {
                "TTranslateX" => 0, "TTranslateY" => 1, "TTranslateZ" => 2, _ => -1
            };
            if (op.Name != "SCType" || op.HasElements || op.Attributes().Count() != 3 ||
                (string?)op.Attribute("ID") is not { Length: > 0 } id || !ids.Add(id) ||
                index < 0 || !components.Add(index)) throw new McpException(Unsupported);
            result[index] = Number((string?)op.Attribute("DefaultValue"));
        }
        return result;
    }

    private static double[] AxisY(XElement root)
    {
        if (root.Name != "SCCollection") throw new McpException(Unsupported);
        var machine = One(root.Elements("SCType").Where(n => (string?)n.Attribute("Type") == "AbstractMachine"));
        var schema = One(machine.Elements("Schema"));
        var states = One(machine.Elements("MachineStateParameters"));
        var typed = schema.Descendants("SCType").ToLookup(n => (string?)n.Attribute("ID"));
        XElement Child(XElement parent, string key, string kind)
        {
            var n = One(typed[key]);
            if (n.Parent != parent || (string?)n.Attribute("Type") != kind) throw new McpException(Unsupported);
            return n;
        }
        var parameters = Child(schema, "MechanismParameters", "String");
        var marker = Child(parameters, "GenericMachine_Template", "String");
        if ((string?)marker.Attribute("DefaultValue") != MillingResources.Template ||
            states.Elements("SCType").Count() != 3 || schema.Descendants("ParameterName").Count() != 3)
            throw new McpException(Unsupported);

        XElement Axis(XElement parent, string address, double[] direction)
        {
            string key = "Axis" + address;
            var axis = Child(parent, key, "TMachineAxis");
            var state = One(states.Elements("SCType").Where(n => (string?)n.Attribute("ID") == key + "Pos"));
            var d = One(axis.Elements("Direction"));
            if ((string?)state.Attribute("Type") != "TMachineStateParameter" || Field(state, "Address") != address ||
                Field(axis, "AxisType") != "Linear" || Field(axis, "ParameterName") != key + "Pos" ||
                !"XYZ".Select(c => Number(Field(d, c.ToString()))).SequenceEqual(direction))
                throw new McpException(Unsupported);
            return axis;
        }
        var y = Axis(schema, "Y", [0, -1, 0]);
        var x = Axis(y, "X", [-1, 0, 0]);
        var z = Axis(schema, "Z", [0, 0, 1]);
        var wrapper = Child(x, "WorkpieceWorkpieceWrapper", "TMachineNode");
        var work = Child(wrapper, "Workpiece", "TWorkpieceHolderNode");
        var tool = Child(z, "Tool", "TToolHolderNode");
        if (schema.Descendants("SCType").Count(n => (string?)n.Attribute("Type") is
                "TWorkpieceHolderNode" or "TToolHolderNode") != 2)
            throw new McpException(Unsupported);
        foreach (var node in new[] { schema, x, z, wrapper, work, tool })
            if (Translation(node).Any(v => v != 0)) throw new McpException(Unsupported);
        return Translation(y);
    }

    internal static object Compare(byte[] bytes, double[] expected)
    {
        var actual = AxisY(Parse(bytes));
        var delta = actual.Zip(expected, (a, e) => a - e).ToArray();
        if (delta.Length != 3 || !delta.All(double.IsFinite)) throw new McpException(Unsupported);
        var componentMatches = delta.Select(v => Math.Abs(v) <= Tolerance).ToArray();
        return new
        {
            schema = "mm.milling-reference/1", template = MillingResources.Template,
            xmlSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            units = "mm", expected, actual, delta, toleranceMm = Tolerance, componentMatches,
            matches = componentMatches.All(v => v), geometryChecked = false, integrityChecked = false,
            editorVerified = false, camVerified = false, motionChecked = false, chChecked = false
        };
    }
}
