using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class ReferenceCheckTests
{
    private static XElement Example(params string[] values)
    {
        static XElement Value(string name, string value) => new(name, new XAttribute("DefaultValue", value));
        static XElement Node(string id, string type, params object[] fields) =>
            new("SCType", new XAttribute("ID", id), new XAttribute("Type", type), fields);
        static XElement Axis(string name, XElement child) =>
            Node("Axis" + name, "TMachineAxis", Value("AxisType", "Linear"), Value("ParameterName", "Axis" + name + "Pos"),
                new XElement("Direction", "XYZ".Select(c => Value(c.ToString(),
                    c.ToString() == name ? name == "Z" ? "1" : "-1" : "0"))), child);

        var y = Axis("Y", Axis("X", Node("WorkpieceWorkpieceWrapper", "TMachineNode",
            Node("Workpiece", "TWorkpieceHolderNode"))));
        if (values.Length > 0) y.Add(new XElement("Matrix", values.Select((v, i) =>
            Node("T" + (i + 1), "TTranslate" + "XYZ"[i], new XAttribute("DefaultValue", v)))));
        return new XElement("SCCollection", Node("sample", "AbstractMachine",
            new XElement("Schema", Node("MechanismParameters", "String", Node("GenericMachine_Template", "String",
                new XAttribute("DefaultValue", MillingResources.Template))), y, Axis("Z", Node("Tool", "TToolHolderNode"))),
            new XElement("MachineStateParameters", "XYZ".Select(a =>
                Node("Axis" + a + "Pos", "TMachineStateParameter", Value("Address", a.ToString()))))));
    }

    private static JsonElement Compare(XElement xml, params double[] expected) =>
        JsonSerializer.SerializeToElement(ReferenceCheck.Compare(Encoding.UTF8.GetBytes(xml.ToString()), expected));

    private static void Reject(XElement xml) =>
        Assert.Equal("REFERENCE_NOT_APPLICABLE", Assert.Throws<McpException>(() => Compare(xml, 0, 0, 0)).Message);

    [Fact]
    public void ComparesUnroundedComponentsAtBothLimits()
    {
        foreach (int sign in new[] { -1, 1 })
        {
            string edge = sign == 1 ? "1e-8" : "-1e-8";
            var hit = Compare(Example(edge, edge, edge), 0, 0, 0);
            Assert.True(hit.GetProperty("matches").GetBoolean());
            string outside = (sign * Math.BitIncrement(1e-8)).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            var miss = Compare(Example(edge, edge, outside), 0, 0, 0);
            Assert.False(miss.GetProperty("matches").GetBoolean());
            Assert.Equal(new[] { true, true, false }, miss.GetProperty("componentMatches").Deserialize<bool[]>());
        }
        var absent = Compare(Example(), 0, -0.00001, 0);
        Assert.Equal(new double[] { 0, 0.00001, 0 }, absent.GetProperty("delta").Deserialize<double[]>());
        Assert.Equal(new[] { true, false, true }, absent.GetProperty("componentMatches").Deserialize<bool[]>());
    }

    [Fact]
    public async Task ComparesFileAndHashesTheWholeSnapshot()
    {
        var temp = Directory.CreateTempSubdirectory("mm-reference-");
        try
        {
            string path = Path.Combine(temp.FullName, "Проверка.xml");
            var bytes = Encoding.UTF8.GetPreamble().Concat(
                Encoding.UTF8.GetBytes(Example("-160.12", "125.13", "-449.11") + "\r\n")).ToArray();
            await File.WriteAllBytesAsync(path, bytes);
            var points = JsonSerializer.SerializeToElement(new
            {
                frame = "assembly-zero", units = "mm", spindleFace = new[] { 125, -40, 525 },
                tableCenter = new[] { -35.123456789, 85.125, 75.88888888888 }
            });
            var json = await AssemblyTools.CheckMillingReference(path, points, default);
            var result = JsonSerializer.Deserialize<JsonElement>(json);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), result.GetProperty("xmlSha256").GetString());
            Assert.Equal(new[] { -160.123456789, 125.125, -449.11111111112 },
                result.GetProperty("expected").Deserialize<double[]>());
            Assert.Equal(new[] { false, false, false }, result.GetProperty("componentMatches").Deserialize<bool[]>());
            Assert.False(result.GetProperty("matches").GetBoolean());
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            using (var large = File.Create(Path.Combine(temp.FullName, "large.xml"))) large.SetLength(4194305);
            Assert.Equal("REFERENCE_XML_TOO_LARGE", (await Assert.ThrowsAsync<McpException>(() =>
                ReferenceCheck.Read(Path.Combine(temp.FullName, "large.xml"), default))).Message);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task StrictPointsBeforeReadingAndLocalFilesOnly()
    {
        foreach (string value in new[] { "{}", "null",
            """{"units":"mm","units":"mm","frame":"assembly-zero","spindleFace":[0,0,0],"tableCenter":[0,0,0]}""",
            """{"units":"mm","frame":"assembly-zero","spindleFace":null,"tableCenter":[0,0,0]}""" })
        {
            var points = JsonSerializer.Deserialize<JsonElement>(value);
            Assert.Equal("REFERENCE_FORMAT", (await Assert.ThrowsAsync<McpException>(() =>
                AssemblyTools.CheckMillingReference("absent", points, default))).Message);
        }
        foreach (string path in new[] { "x.xml", @"\\host\share\x.xml", "D:/a/../b.xml", @"C:\x.xml:stream.xml",
                                         @"C:\CON.xml", @"C:\a.osd", @"\\?\C:\a.xml" })
            Assert.Equal("REFERENCE_XML_PATH", (await Assert.ThrowsAsync<McpException>(() =>
                ReferenceCheck.Read(path, default))).Message);
    }

    [Fact]
    public void RejectsRotationAmbiguityAndWrongFrames()
    {
        foreach (string id in new[] { "AxisX", "AxisY", "AxisZ", "Tool", "Workpiece", "WorkpieceWorkpieceWrapper" })
        {
            var tree = Example();
            var node = tree.Descendants().Single(n => (string?)n.Attribute("ID") == id);
            node.Add(new XElement("Matrix", new XElement("SCType", new XAttribute("ID", "T1"),
                new XAttribute("Type", "TRotateZ"), new XAttribute("DefaultValue", "90"))));
            Reject(tree);
            node.RemoveNodes();
            node.AddAfterSelf(new XElement(node));
            Reject(tree);
        }
        foreach (var change in new Action<XElement>[]
        {
            t => t.Descendants("Matrix").Single().AddAfterSelf(new XElement("Matrix")),
            t => t.Descendants("Matrix").Single().Elements().Last().SetAttributeValue("Type", "TTranslateX"),
            t => t.Descendants("Matrix").Single().Elements().Last().SetAttributeValue("ID", "T1"),
            t => t.Descendants("Direction").First().Element("Y")!.SetAttributeValue("DefaultValue", "1"),
            t => t.Descendants("ParameterName").First().SetAttributeValue("DefaultValue", "AxisXPos"),
            t => t.Descendants("Address").First().SetAttributeValue("DefaultValue", "Z"),
            t => t.Descendants("Schema").Single().Add(new XElement(t.Descendants("Matrix").Single())),
            t => t.Add(new XElement(t.Elements().Single()))
        })
        {
            var tree = Example("1", "2");
            change(tree);
            Reject(tree);
        }
    }

    [Fact]
    public void RejectsInvalidNumbersAndUnsafeOrOverdeepMarkup()
    {
        foreach (var number in new[] { "NaN", "INF", "-1e999", "0_1", "0,125", "", "2+3" }) Reject(Example(number));
        foreach (var text in new[] { "", "<", "<!DOCTYPE x [<!ENTITY a 'test'>]><x>&a;</x>",
            string.Concat(Enumerable.Repeat("<a>", 70)) + string.Concat(Enumerable.Repeat("</a>", 70)) })
            Assert.Equal("REFERENCE_XML_FORMAT", Assert.Throws<McpException>(() =>
                ReferenceCheck.Compare(Encoding.UTF8.GetBytes(text), [0, 0, 0])).Message);
    }
}
