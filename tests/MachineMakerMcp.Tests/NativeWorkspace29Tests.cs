using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class NativeWorkspace29Tests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignGraphRoundTripsWithUnrecognizedMembersAndRefIdentity(bool mechanism)
    {
        const string item = """
          <Mechanism xmlns:z="http://schemas.microsoft.com/2003/10/Serialization/" xmlns:i="http://www.w3.org/2001/XMLSchema-instance" z:Id="m1" i:type="VendorMachine">
            <Nodes><Part z:Id="p1"><Name>Slide</Name>
            <AxisParameters z:Id="axis"><Address>X</Address><Control>Continues</Control><HasBrake>false</HasBrake><Increment>0.1</Increment></AxisParameters>
            <ConnectionPlaces><Port z:Id="s1"><Owner z:Ref="p1" i:nil="true"/>
            <Connection i:type="LinearConnection"><Child z:Ref="s1" i:nil="true"/><Min>-5</Min><Max>20</Max><Home>0</Home><DesignTimeValue>0</DesignTimeValue></Connection>
            </Port></ConnectionPlaces></Part></Nodes><!-- custom graph --><VendorMode units="custom">mode1</VendorMode>
            <ToolTypes><HolderConnectorApplicationSet.MachiningApplication>MillTool</HolderConnectorApplicationSet.MachiningApplication></ToolTypes></Mechanism>
          """;
        string doc = mechanism ? item : "<AssemblyData><Mechanisms>" + item +
            "<Mechanism><Nodes/><Extension>untouched</Extension></Mechanism></Mechanisms></AssemblyData>";
        string entry = mechanism ? "mechanismDescription.xml" : "mechanismDescription_v2.xml";
        var fixture = Directory.CreateTempSubdirectory("mm-foreign-");
        try
        {
            string path = Path.Combine(fixture.FullName, mechanism ? "original.mmm" : "original.mma");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry(entry).Open())) writer.Write(doc);
                using var asset = zip.CreateEntry("assets/vendor.bin").Open();
                asset.Write([27, 31, 99]);
            }
            byte[] original = await File.ReadAllBytesAsync(path);
            var project = Json(await OsdTools.OpenNativeArchive(path, default));
            File.Delete(path);
            var arguments = project.GetProperty("saveArguments");
            string copy = arguments.GetProperty("path").GetString()!;
            string sha = arguments.GetProperty("sourceSha256").GetString()!;
            Assert.Equal(OsdTools.Hash(original), sha);
            Assert.Equal("X", project.GetProperty("axes")[0].GetProperty("address").GetString());
            var graph = Json(await File.ReadAllTextAsync(project.GetProperty("indexPath").GetString()!));
            Assert.Equal(2, graph.GetProperty("links").GetArrayLength());
            var same = Json(await OsdTools.SaveNativeArchive(copy, sha, default));
            Assert.True(same.GetProperty("byteIdentical").GetBoolean());
            Assert.Equal(original, await File.ReadAllBytesAsync(same.GetProperty("path").GetString()!));

            string xml = project.GetProperty("descriptionPath").GetString()!;
            await File.WriteAllTextAsync(xml, doc.Replace("mode1","mode2"));
            var edited = Json(await OsdTools.SaveNativeArchive(copy, sha, default,
                Json("""[{"key":"a1","max":55,"control":"Manual","hasBrake":true}]"""), xml,
                OsdTools.Hash(await File.ReadAllBytesAsync(xml)), extensionValues: Json("""{"VendorMode":["mode1","mode2"]}""")));
            Assert.Equal(4, edited.GetProperty("changedNativeFields").GetInt32());
            using var result = ZipFile.OpenRead(edited.GetProperty("path").GetString()!);
            using var assetBytes = new MemoryStream();
            result.GetEntry("assets/vendor.bin")!.Open().CopyTo(assetBytes);
            Assert.Equal(new byte[]{27,31,99}, assetBytes.ToArray());
            var saved = XDocument.Load(result.GetEntry(entry)!.Open());
            var expected = XDocument.Parse(doc.Replace("mode1","mode2").Replace(">20<",">55<")
                .Replace("Continues","Manual").Replace(">false<",">true<"));
            Assert.True(XNode.DeepEquals(expected, saved), saved.ToString());
            var error = await Assert.ThrowsAsync<McpException>(() => OsdTools.SaveNativeArchive(copy, sha, default,
                Json("""[{"key":"a1","min":1}]""")));
            Assert.Contains("NATIVE_AXIS_LIMITS", error.Message);
            await File.WriteAllTextAsync(xml, doc.Replace("Ref=\"s1\"", "Ref=\"p1\""));
            var digest = OsdTools.Hash(await File.ReadAllBytesAsync(xml));
            Assert.Contains("NATIVE_STRUCTURE", (await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.SaveNativeArchive(copy, sha, default, editedXmlPath: xml, editedXmlSha256: digest))).Message);
            await File.WriteAllTextAsync(xml, doc.Replace("MillTool", "NotARealTool"));
            digest = OsdTools.Hash(await File.ReadAllBytesAsync(xml));
            Assert.Contains("NATIVE_ENUM", (await Assert.ThrowsAsync<McpException>(() =>
                OsdTools.SaveNativeArchive(copy, sha, default, editedXmlPath: xml, editedXmlSha256: digest,
                    extensionValues:Json("""{"HolderConnectorApplicationSet.MachiningApplication":["MillTool","NotARealTool"]}""")))).Message);
            Assert.Equal(original, await File.ReadAllBytesAsync(copy));
        }
        finally { fixture.Delete(true); }
    }

    [Fact]
    public async Task ArchiveTimelineEvaluatesAndReplacesTheLawBeforeSampling()
    {
        var input = Json("""
            {"name":"Curve","nodes":[{"id":"Base","kind":"base"},
            {"id":"Lead","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":-2,"max":2,"design":0,"home":0},
            {"id":"Tilt","kind":"rotary","parent":"Lead","direction":[0,1,0],"min":0,"max":10,
             "drive":{"source":"Lead","law":{"type":"polynomial","coefficients":[0,0,1]}}}]}
            """);
        var commands = Json("""[{"time":0,"positions":{"X":-2}},{"time":2,"positions":{"X":2}}]""");
        var project = Json(await OsdTools.CreateMmaProject(default,input,exactMotion:true));
        static string PathOf(JsonElement p) => p.GetProperty("path").GetString()!;
        static string Sha(JsonElement p) => p.GetProperty("sha256").GetString()!;
        async Task<double[]> Tilt(JsonElement p)
        {
            var result = Json(await OsdTools.SampleArchiveMotion(PathOf(p), Sha(p), commands,
                [0,1,2], default, nodeIds:["Tilt"]));
            return result.GetProperty("frames").EnumerateArray().Select(frame =>
            {
                Assert.Equal("X", Assert.Single(frame.GetProperty("positions").EnumerateObject()).Name);
                return frame.GetProperty("nodes")[0].GetProperty("position").GetDouble();
            }).ToArray();
        }
        Assert.Equal(new double[]{4,0,4}, await Tilt(project));
        var rebuilt = Json(await OsdTools.RebuildArchiveMechanism(PathOf(project), Sha(project), default,
            drives:Json("""{"Tilt":{"source":"Lead","law":{"type":"polynomial","coefficients":[0,0,2]}}}""")));
        Assert.Equal(new double[]{8,0,8}, await Tilt(rebuilt));
        await Assert.ThrowsAsync<McpException>(() =>
            OsdTools.SampleArchiveMotion(PathOf(project), Sha(project), commands,[0,3],default));
    }
}
