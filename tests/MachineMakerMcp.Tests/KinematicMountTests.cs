using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicMountTests
{
    [Fact]
    public async Task MountsAPositionerWithModelsAndASelectorOnAnExistingSlide()
    {
        var folder = Directory.CreateTempSubdirectory("mm-mount-");
        try
        {
            using var source = JsonDocument.Parse("""
                {"name":"Fixture","nodes":[{"id":"Base","kind":"base"},
                 {"id":"Slide","kind":"linear","parent":"Base","direction":[1,0,0],"address":"X","min":0,"max":100}]}
                """);
            KinematicTree.ForPreview(source.RootElement, out var xml);
            string path = Path.Combine(folder.FullName, "Fixture.xml");
            xml.Save(path);
            var template = new { path, sha256 = OsdTools.Hash(File.ReadAllBytes(path)) };
            using var setup = JsonDocument.Parse("""
                {"dimensions":{"baseSize":[200,100,20],"tableDiameter":60,"tableThickness":10,
                 "cradleSize":[140,80,40],"cradleWallThickness":10},
                 "cradle":{"address":"A","origin":[0,0,50],"min":-45,"max":90},
                 "table":{"address":"C","origin":[0,0,-10],"unlimited":true},"holder":{"number":1,"origin":[5,0,0]}}
                """);
            using var device = JsonDocument.Parse(OsdTools.GenerateWorkpiecePositioner(setup.RootElement, removable: true));
            var generated = device.RootElement;
            try
            {
                var branch = generated.GetProperty("draftArguments").GetProperty("definition");
                var edit = new { op = "mount", parent = "Slide", branch };
                JsonElement Request(params object[] edits) => JsonSerializer.SerializeToElement(
                    new { name = "Mounted fixture", template, images = new { }, edits });
                await Assert.ThrowsAsync<McpException>(() => OsdTools.PreviewKinematicTemplate(Request(edit, edit)));
                var definition = Request(edit);
                var pose = JsonSerializer.SerializeToElement(new { X = 10, A = 90, C = 90 });
                using var preview = JsonDocument.Parse(await OsdTools.PreviewKinematicTemplate(definition, pose));
                var holder = preview.RootElement.GetProperty("nodes").EnumerateArray()
                    .Single(n => n.GetProperty("id").GetString() == "PositionerWorkpiece");
                var xyz = holder.GetProperty("coordinatesMm");
                Assert.Equal(10, xyz[0].GetDouble(), 7);
                Assert.Equal(0, xyz[1].GetDouble(), 7);
                Assert.Equal(55, xyz[2].GetDouble(), 7);
                using var draft = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
                var result = draft.RootElement;
                try
                {
                    Assert.Equal(3, result.GetProperty("images").GetArrayLength());
                    Assert.True(result.GetProperty("bakedImageFrames").TryGetProperty("PositionerCradle", out _));
                    var saved = XDocument.Load(result.GetProperty("path").GetString()!);
                    Assert.Equal(3, saved.Descendants("ImageFile").Count());
                    Assert.Equal("Positioner", (string?)saved.Descendants("ActiveNode").Single().Attribute("DefaultValue"));
                    Assert.Equal(template.sha256, OsdTools.Hash(File.ReadAllBytes(path)));
                }
                finally { Directory.Delete(result.GetProperty("folder").GetString()!, true); }
            }
            finally { Directory.Delete(generated.GetProperty("folder").GetString()!, true); }
        }
        finally { folder.Delete(true); }
    }
}
