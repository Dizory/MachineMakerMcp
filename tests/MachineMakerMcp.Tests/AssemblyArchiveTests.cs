using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;
using Xunit;

namespace MachineMakerMcp.Tests;

public sealed class AssemblyArchiveTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("MmaTest-");
    private const string Xml = """
        <AssemblyData xmlns="http://schemas.datacontract.org/2004/07/Assets.Scripts.Serialization.AssemblyData"
          xmlns:z="http://schemas.microsoft.com/2003/10/Serialization/"
          xmlns:i="http://www.w3.org/2001/XMLSchema-instance" z:Id="i1">
          <IsNameChanged>false</IsNameChanged>
          <Mechanisms><Mechanism z:Id="i2"><Node z:Id="i3">
            <AxisParameters><Address>J1</Address><Control>Continues</Control><HasBrake>false</HasBrake>
            <Scale>1</Scale></AxisParameters><Owner z:Ref="i2" i:nil="true"/>
            <UnknownProperty>keep this</UnknownProperty>
          </Node></Mechanism></Mechanisms>
          <Mode>RobotCellBuilding</Mode><Name>Cell A</Name>
        </AssemblyData>
        """;

    [Fact]
    public async Task CapsDisplayPathsBeforeIndexing()
    {
        string path = Sample(xml: Xml.Replace("UnknownProperty", new string('A', 8192)));
        var error = await Assert.ThrowsAsync<McpException>(() => AssemblyArchive.Load(path, default));
        Assert.Contains("FIELD_PATH_LIMIT", error.Message);
    }

    private string Sample(int version = 2, string? extra = null, string? xml = null)
    {
        string path = Path.Combine(root.FullName, Guid.NewGuid()+".mma");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string text)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
        Add(version == 1 ? "mechanismDescription.xml" : "mechanismDescription_v2.xml", xml ?? Xml);
        Add("mechanism_params.json", """{"type":"Assembly","model":"Cell A","name":"Cell A","extra":3}""");
        if (version != 1) Add("assembly_marker.json", JsonSerializer.Serialize(new { serializerVersion = version }));
        Add("Images\\", "");
        Add("Images\\fixture.osd", "unchanged");
        if (extra != null) Add(extra, "");
        return path;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EditDoesNotChangeSourceHandednessReferencesOrOpaqueData(int version)
    {
        var path = Sample(version);
        var original = File.ReadAllBytes(path);
        var info = JsonSerializer.Deserialize<JsonElement>(await OsdTools.InspectMmaProject(path, default));
        Assert.Equal(version, info.GetProperty("project").GetProperty("serializerVersion").GetInt32());
        string Id(string key) => info.GetProperty("fields").EnumerateArray().Single(x =>
            x.GetProperty("path").GetString()!.Contains("/"+key+"[")).GetProperty("id").GetString()!;
        string sha = info.GetProperty("sha256").GetString()!;
        var changes = JsonSerializer.SerializeToElement(new object[] {
            new {id = Id("Name"), expected="Cell A", value="Ячейка 2"},
            new {id = Id("Control"), expected="Continues", value="Manual"},
            new {id = Id("HasBrake"), expected="false", value=true},
            new {id = Id("Scale"), expected="1", value=-0.5}
        });
        var response = JsonSerializer.Deserialize<JsonElement>(await OsdTools.EditMmaProject(path, sha, default, changes));
        var output = response.GetProperty("path").GetString()!;
        try
        {
            Assert.NotEqual(path, output);
            Assert.Equal(original, File.ReadAllBytes(path));
            using var archive = ZipFile.OpenRead(output);
            string Read(string entry)
            {
                using var reader = new StreamReader(archive.GetEntry(entry)!.Open());
                return reader.ReadToEnd();
            }
            Assert.Equal("unchanged", Read("Images\\fixture.osd"));
            var meta = JsonSerializer.Deserialize<JsonElement>(Read("mechanism_params.json"));
            Assert.Equal("Ячейка 2", meta.GetProperty("model").GetString());
            Assert.Equal(3, meta.GetProperty("extra").GetInt32());
            var doc = XDocument.Parse(Read(version == 1 ? "mechanismDescription.xml" : "mechanismDescription_v2.xml"));
            XElement Field(string key) => doc.Descendants().Single(e => e.Name.LocalName == key);
            Assert.Equal("true", Field("IsNameChanged").Value);
            Assert.Equal("true", Field("HasBrake").Value);
            Assert.Equal("Manual", Field("Control").Value);
            Assert.Equal("-0.5", Field("Scale").Value);
            Assert.Equal("keep this", Field("UnknownProperty").Value);
            Assert.Equal("i2", Field("Owner").Attributes().Single(a => a.Name.LocalName == "Ref").Value);
        }
        finally { File.Delete(output); Directory.Delete(Path.GetDirectoryName(output)!); }
    }

    [Fact]
    public async Task ReplacesAndExtractsOnlyPinnedOsdFiles()
    {
        var path = Sample();
        string source = Path.Combine(root.FullName, "body.osd");
        var geometry = StepFacetImage.Encode(new([], 1, 2, [
            new(3, [], [[0d,0d,0d],[10d,0d,0d],[0d,12d,0d]])]), default);
        File.WriteAllBytes(source, geometry);
        string pin = OsdTools.Hash(File.ReadAllBytes(path));
        var change = JsonSerializer.SerializeToElement(new[] {
            new {entry = "Images/fixture.osd", path = source, sha256 = OsdTools.Hash(geometry)}
        });
        var saved = JsonSerializer.Deserialize<JsonElement>(
            await OsdTools.EditMmaProject(path, pin, default, replacements: change));
        string copy = saved.GetProperty("path").GetString()!;
        try
        {
            var answer = JsonSerializer.Deserialize<JsonElement>(await OsdTools.ExtractMmaAssets(copy,
                saved.GetProperty("sha256").GetString()!, ["Images/fixture.osd"], default));
            var asset = answer.GetProperty("assets")[0];
            string extracted = asset.GetProperty("image").GetProperty("path").GetString()!;
            try
            {
                Assert.Equal(geometry, File.ReadAllBytes(extracted));
                Assert.Equal(OsdTools.Hash(geometry), asset.GetProperty("sha256").GetString());
                Assert.Equal(pin, OsdTools.Hash(File.ReadAllBytes(path)));
            }
            finally { File.Delete(extracted); Directory.Delete(Path.GetDirectoryName(extracted)!); }
        }
        finally { File.Delete(copy); Directory.Delete(Path.GetDirectoryName(copy)!); }
    }

    [Fact]
    public async Task RejectsWrongPinsFutureVersionsConflictsAndArchiveTraversal()
    {
        var path = Sample();
        var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.EditMmaProject(path, new string('0',64), default));
        Assert.Equal("MMA_DIGEST_MISMATCH", error.Message);
        foreach (var bad in new[] {Sample(3), Sample(extra:"Images/../x.osd"), Sample(extra:"IMAGES/fixture.OSD"),
            Sample(xml:Xml.Replace("Ref=\"i2\"", "Ref=\"i99\""))})
            await Assert.ThrowsAsync<McpException>(() => OsdTools.InspectMmaProject(bad, default));
        var inspection = JsonSerializer.Deserialize<JsonElement>(await OsdTools.InspectMmaProject(path, default, "HasBrake"));
        var changes = JsonSerializer.SerializeToElement(new[] { new {
            id = inspection.GetProperty("fields")[0].GetProperty("id").GetString(), expected = "true", value = false }});
        error = await Assert.ThrowsAsync<McpException>(() => OsdTools.EditMmaProject(path,
            inspection.GetProperty("sha256").GetString()!, default, changes));
        Assert.Equal("MMA_FIELD_CONFLICT", error.Message);
    }

    public void Dispose() => root.Delete(true);
}
