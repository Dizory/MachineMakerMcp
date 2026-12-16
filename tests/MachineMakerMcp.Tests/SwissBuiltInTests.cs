using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class SwissBuiltInTests
{
    [Fact]
    public async Task AssemblesAndAuditsTheSplitHeadOverStdio()
    {
        if (!OperatingSystem.IsWindows()) return;
        await SwissNativeServer.Run(async call =>
        {
            var example = await call("prepare_swiss_control_example",
                new JsonObject { ["splitHead"] = true });
            var arguments = example["assemblyArguments"]!.AsObject();
            arguments.Remove("generateCh");
            var assembly = await call("assemble_swiss_osd_package", arguments);
            Assert.Equal(SwissNative.BuiltIn, (string?)assembly["source"]);
            Assert.True((bool)assembly["xmlReadbackVerified"]!);
            Assert.False((bool)assembly["skeleton"]!["machineCoreVerified"]!);
            Assert.True((bool)assembly["axisComparison"]!["matches"]!);
            Assert.NotNull(assembly["basePose"]);
            var audit = await call("audit_machine_files", assembly["headAuditArguments"]!);
            Assert.False((bool)audit["complete"]!);
            Assert.All(audit["requiredBodies"]!.AsArray(), body => Assert.Equal("ch_required", (string?)body!["status"]));
            Assert.True((bool)audit["imageComparison"]!["matches"]!);
            Assert.True((bool)audit["xmlAxisComparison"]!["matches"]!);
        });
    }

    [Fact]
    public async Task WritesAndReadsTypeAWithoutNativeMetadata()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var setup = JsonDocument.Parse("""
            {"initialDeg":45.25,"designDeg":12.5,"centerInX1Mm":[12.5,-25.25,37.75],"thicknessMm":23.75,
             "holderPositionsMm":{"lathe7":[4,5,6],"axial11":[-7,8,9]}}
            """);
        using var travel = JsonDocument.Parse("""
            [{"role":"X1","min":-200,"max":100},{"role":"Z2","min":-30,"max":0}]
            """);
        using var change = JsonDocument.Parse("""{"x1":4,"z1":0,"z2":-20}""");
        var plan = SwissControlPair.Prepare(new(setup.RootElement, true, ["Base", "Y2"], true, travel.RootElement,
            ["AxisB", "Base"], change.RootElement), default);

        string id = "MM_" + Guid.NewGuid().ToString("N");
        string guid = Guid.NewGuid().ToString("B");
        var directory = Directory.CreateTempSubdirectory("SwissBuiltInTest-");
        var images = directory.CreateSubdirectory("Images");
        string xml = Path.Combine(directory.FullName, id + ".xml");
        try
        {
            foreach (var (stem, bytes) in plan.Images)
                await File.WriteAllBytesAsync(Path.Combine(images.FullName, stem + ".osd"), bytes);
            var result = await SwissNative.Save(directory.FullName, id, guid, plan, includeChains: true);
            Assert.Equal(SwissNative.BuiltIn, result.Source);
            Assert.Null(result.EditorVersion);
            Assert.Null(result.HomeCoreSha256);
            Assert.True(result.HolderReadback.IsValid());
            Assert.True(SwissHomeFrame.Confirmed(result));
            Assert.Equal(45.25, result.KinematicChains!.Axial11.Single(node => node.Role == "B").Joint!.Home);
            Assert.Equal(12.5, result.KinematicChains.Axial11.Single(node => node.Role == "B").Joint!.Design);
            Assert.Equal(0, result.KinematicChains.SubSpindle.Single(node => node.Role == "Z2").Joint!.Max);
            var inventory = await SwissOutput.Verify(directory.FullName, id, guid, result.EditorVersion,
                plan.Initial, plan.Design, plan.Center, plan.Thickness, plan.Images, default, plan.Setup.Holders,
                plan.IncludeSpindles, plan.NodeRoles, plan.ChStems, builtIn: true);
            Assert.Equal(plan.Images.Count + 1, inventory.Files.Length);

            var doc = XDocument.Load(xml);
            var machine = Assert.Single(doc.Root!.Elements());
            Assert.Equal("SwissLathe2ChannelTemplate", (string?)machine.Attribute("Type"));
            Assert.Equal("X1(4) Z1(0) Z2(-20)", (string?)machine.Element("ToolChangeMachineState")?.Attribute("DefaultValue"));
            Assert.DoesNotContain(doc.Descendants("SCType"),
                entry => (string?)entry.Attribute("ID") is "SchemeContentHash" or EditorBuild.Node);
            Assert.Contains(doc.Descendants("ImageFile"),
                image => (string?)image.Attribute("CHFileName") == @"Images\Base.ch" &&
                    (string?)image.Attribute("DefaultValue") == @"Images\Base.osd");
        }
        finally
        {
            foreach (string stem in plan.Images.Keys) File.Delete(Path.Combine(images.FullName, stem + ".osd"));
            File.Delete(xml);
            images.Delete();
            directory.Delete();
        }
    }
}
