using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class NativeDeltaSchemeTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ExportsAndReadsNativeDeltaAxisAndCloneContract(int arms)
    {
        var source = StepImageDirectory.CreateKinematicDraft();
        var outputs = new HashSet<string>();
        try
        {
            byte[] mesh = OsdMeshWriter.Encode(new OsdMesh([[0, 0, 0], [1, 0, 0], [0, 1, 0]], [[0, 1, 2]]),
                ArchiveGraph.Identity(), "SprutCAM", [1, 1, 1], default);
            string meshSha = OsdTools.Hash(mesh);
            source.Write("rod.osd", mesh, meshSha);
            var images = JsonSerializer.SerializeToElement(new { rod1 = new { path = Path.Combine(source.Path, "rod.osd"), sha256 = meshSha } });
            var geometry = new KinematicDeltaGeometry(150, 45, 130, 450,
                Enumerable.Range(1, arms).Select(i => -50.0 - i).ToArray(), Enumerable.Range(1, arms).Select(i => 80.0 + i).ToArray());
            using var generated = JsonDocument.Parse(OsdTools.GenerateNativeDeltaRobot("Native Delta", geometry, 80, images, armCount: arms));
            var args = generated.RootElement.GetProperty("archiveArguments");
            var definition = args.GetProperty("definition");
            using var created = JsonDocument.Parse(await OsdTools.CreateMmmMechanism(definition, default,
                includeScheme: args.GetProperty("includeScheme").GetBoolean()));
            Assert.Equal(arms + 1, created.RootElement.GetProperty("axes").GetInt32());
            string path = Remember(created.RootElement);
            string sha = created.RootElement.GetProperty("sha256").GetString()!;
            var scheme = created.RootElement.GetProperty("scheme");
            string xmlPath = Remember(scheme);
            string xmlSha = scheme.GetProperty("sourceSha256").GetString()!;
            byte[] xml = await File.ReadAllBytesAsync(xmlPath);
            var restored = NativeDeltaScheme.Read(OsdTools.LoadDraftXml(xml));
            Assert.Equal(arms, restored.ArmCount);
            Assert.Equal(80.0, restored.RodSpacingMm);
            Assert.Equal(arms + 1, restored.Axes.Length);
            Assert.Equal("Delta_RAxis", restored.Axes[^1].Node);
            Assert.Equal("A" + (arms + 1), restored.Axes[^1].Address);
            Assert.Equal(geometry.MinAnglesDeg, restored.Axes.Take(arms).Select(axis => axis.Min!.Value));
            Assert.Equal(geometry.MaxAnglesDeg, restored.Axes.Take(arms).Select(axis => axis.Max!.Value));
            var upper = restored.Nodes.Where(node => node.Id == "Delta_UpperArm" || node.CloneOf == "Delta_UpperArm").ToArray();
            Assert.Equal(arms, upper.Length);
            for (int i = 0; i < upper.Length; i++)
            {
                Assert.Equal(150 * Math.Cos(i * Math.Tau / arms), upper[i].LocalMatrix[3], 8);
                Assert.Equal(150 * Math.Sin(i * Math.Tau / arms), upper[i].LocalMatrix[7], 8);
            }
            var rods = restored.Nodes.Where(node => node.Id == "Delta_Rod1").ToArray();
            Assert.Equal(arms, rods.Length);
            Assert.All(rods, rod => Assert.Equal(@"Images\Delta_Rod1.osd", rod.ImageFile));
            var collection = XDocument.Load(xmlPath);
            Assert.Contains(collection.Root!.Elements("SCType"), type => (string?)type.Attribute("Type") == "AbstractArticulatedRobot");
            Assert.DoesNotContain("Aux", collection.ToString());

            using var inspected = JsonDocument.Parse(await OsdTools.InspectNativeDeltaScheme(xmlPath, xmlSha, default));
            Assert.Equal("match", inspected.RootElement.GetProperty("contentHash").GetString());
            using var archive = ZipFile.OpenRead(scheme.GetProperty("archive").GetProperty("path").GetString()!);
            Assert.Contains(archive.Entries, entry => entry.FullName == "Images/Delta_Rod1.osd");
            Assert.Single(archive.Entries, entry => entry.FullName.EndsWith(".osd", StringComparison.OrdinalIgnoreCase));
            using var raw = ZipFile.OpenRead(path);
            Assert.Contains(raw.Entries, entry => entry.FullName == "MCP/scheme-0000.xml");

            if (arms == 5)
            {
                // External archives carry only the native mechanism and assets.
                var built = await ArchiveGraph.Build(definition, false, default);
                using var external = JsonDocument.Parse(AssemblyArchive.WriteNew(built with { Sources = [] }, true, default));
                string externalPath = Remember(external.RootElement);
                using var exported = JsonDocument.Parse(await OsdTools.ExportArchiveScheme(externalPath,
                    external.RootElement.GetProperty("sha256").GetString()!, default));
                using var checkedExport = JsonDocument.Parse(await OsdTools.InspectNativeDeltaScheme(Remember(exported.RootElement),
                    exported.RootElement.GetProperty("sourceSha256").GetString()!, default));
                Assert.Equal(6, checkedExport.RootElement.GetProperty("delta").GetProperty("axes").GetArrayLength());
            }
        }
        finally
        {
            source.Cleanup();
            foreach (string output in outputs) Directory.Delete(output, true);
        }

        string Remember(JsonElement report)
        {
            string path = report.GetProperty("path").GetString()!;
            outputs.Add(Path.GetDirectoryName(path)!);
            return path;
        }
    }
}
