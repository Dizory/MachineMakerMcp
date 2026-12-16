using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class SplitSwissGraphTests
{
    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public async Task SingleSwissGraphKeepsHoldersAndRecoversSpecialRowsAfterLossOfZipMetadata()
    {
        JsonElement definition = Json(OsdTools.GenerateSplitSwissLayout()).GetProperty("definition");
        var project = Json(await OsdTools.CreateMmaProject(default,definition,includeScheme:true,splitSwissGraph:true));
        Assert.Equal("SwissTypeMachineBuilding",project.GetProperty("project").GetProperty("mode").GetString());
        Assert.Equal(0,Assert.Single(project.GetProperty("graphRecipes").EnumerateArray()).GetInt32());
        string path = project.GetProperty("path").GetString()!;
        var detach = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() =>
            OsdTools.EditNativeGraph(path,project.GetProperty("sha256").GetString()!,
                Json("""[{"op":"move","node":"AxisC1","parent":"Base"}]"""),default));
        Assert.Contains("GRAPH_MECHANISM_ROLE",detach.Message);
        using (var zip = ZipFile.Open(path,ZipArchiveMode.Update))
        {
            foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("MCP/")).ToArray()) e.Delete();
            using var stream = zip.GetEntry("mechanismDescription_v2.xml")!.Open();
            var doc = XElement.Load(stream);
            XNamespace z = "http://schemas.microsoft.com/2003/10/Serialization/";
            var ids = doc.DescendantsAndSelf().Where(e => e.Attribute(z+"Id") != null).ToDictionary(e => e.Attribute(z+"Id")!.Value);
            XElement Follow(XElement e) => e.Attribute(z+"Ref") is { } r ? ids[r.Value] : e;
            XElement Child(XElement p,string key) => Follow(p.Elements().Single(e => e.Name.LocalName == key));
            var owner = Follow(Child(doc,"Mechanisms").Elements().Single());
            Assert.Equal(9,doc.Descendants().Count(e => e.Name.LocalName == "Address"));
            Assert.Equal("B1",Child(Child(Child(owner,"B"),"AxisParameters"),"Address").Value);
            var second = Child(owner,"BTools2BlockNode");
            var incoming = Child(second,"ConnectionPlaces").Elements().Select(Follow)
                .Select(p => Child(p,"Connection")).Single(j => Child(Child(j,"Child"),"Owner")==second);
            var axis = Child(Child(incoming,"Parent"),"Owner");
            Assert.Equal("B2",Child(Child(axis,"AxisParameters"),"Address").Value);
            var joint = Child(axis,"ConnectionPlaces").Elements().Select(Follow)
                .Select(p => Child(p,"Connection")).Single(j => Child(Child(j,"Child"),"Owner")==axis);
            Child(joint,"Max").Value = "63";
            Assert.Equal(4,Child(doc,"SubMachines").Elements().Count());
            stream.SetLength(0);
            stream.Position=0;
            doc.Save(stream,SaveOptions.DisableFormatting);
        }
        var result = Json(await OsdTools.RecoverGraphProject(path,OsdTools.Hash(File.ReadAllBytes(path)),default,["B2"]));
        Assert.Equal(63,result.GetProperty("graphRecovery").GetProperty("axisChanges").GetProperty("B2").GetProperty("max").GetDouble());
        var scheme = XElement.Load(result.GetProperty("scheme").GetProperty("path").GetString()!);
        var rows = scheme.Descendants("SCType").Where(n=>(string?)n.Attribute("Type") == "SubMachine5x").ToArray();
        Assert.Equal(4,rows.Length);
        Assert.Contains(rows, r => (string?)r.Element("R1AxisID")?.Attribute("DefaultValue") == "AxisB2");
        Assert.Equal("SwissTypeMachineBuilding",result.GetProperty("project").GetProperty("mode").GetString());
    }
}
