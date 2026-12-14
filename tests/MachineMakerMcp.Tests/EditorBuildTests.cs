using System.Xml;

namespace MachineMakerMcp.Tests;

public sealed class EditorBuildTests
{
    [Fact]
    public void RequiresAllThreeDigestsFromOneReviewedBuild()
    {
        const string settings19 = "08f2c6e5cee7ccc02c273ff9eb4cd15dcec5b0a3c3ee564e6a485a2c98676741";
        const string settings20 = "7cbc65a111690b47f0fce0b6304e28f384f6b5aeadeb715d3528446aa9de6963";
        const string assembly19 = "c23ca03c3b24da86b1da8117cb12e1cce2f97a910394e6f0f5dbf0b22f0216c3";
        const string assembly20 = "9d18f839888cada989fcf94c022e410d9fca2a0cdca0e56c4e60d87168e8b9ad";
        const string core = "ee2cac92812e484efb5fd934864408ce7fcedd44538d717203b4037910797a48";
        Assert.Equal("19.0.0.5", EditorBuild.Match(settings19, assembly19, core));
        Assert.Equal("20.0.1.7", EditorBuild.Match(settings20, assembly20, core));
        Assert.Null(EditorBuild.Match(settings19, assembly20, core));
        Assert.Null(EditorBuild.Match(settings20, assembly19, core));
        Assert.Null(EditorBuild.Match(settings19, assembly19, new string('0', 64)));
        Assert.Null(EditorBuild.Match(settings20, "", core));
    }

    [Fact]
    public void UnknownFilesOrFolderNamesCannotSupplyAnEditorVersion()
    {
        var temp = Directory.CreateTempSubdirectory("mm-editor-");
        try
        {
            var root = Path.Combine(temp.FullName, "Version 20", "MachineMaker");
            var data = Path.Combine(root, "MachineMaker_Data");
            var managed = Directory.CreateDirectory(Path.Combine(data, "Managed")).FullName;
            var core = Path.Combine(managed, "MachineCore.dll");
            Assert.Null(EditorBuild.Identify(root, core));
            File.WriteAllText(core, "dummy");
            File.WriteAllText(Path.Combine(managed, "Assembly-CSharp.dll"), "dummy");
            File.WriteAllText(Path.Combine(data, "globalgamemanagers"), "20.0.1.7");
            Assert.Null(EditorBuild.Identify(root, core));
            Assert.Null(EditorBuild.Identify(root, Path.Combine(temp.FullName, "MachineCore.dll")));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void OnlyOneDirectTagWithTheExpectedReleaseIsAccepted()
    {
        const string tag = """
            <SCType ID="MachineMakerVersion" Type="String" Enabled="False" IsNightBuildVersion="False" DefaultValue="19.0.0.5"/>
            """;
        static void Verify(string xml, string? version)
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml($"<Machine>{xml}</Machine>");
            EditorBuild.VerifyXml(doc.DocumentElement!, version);
        }
        Verify("", null);
        Verify(tag, "19.0.0.5");
        Assert.Throws<InvalidDataException>(() => Verify(tag, null));
        foreach (var bad in new[] { "", tag + tag, $"<Schema>{tag}</Schema>", tag.Replace("String", "Integer"),
            tag.Replace("19.0.0.5", "20.0.1.7"), tag.Replace("Enabled=\"False\"", "Enabled=\"True\""),
            tag.Replace("IsNightBuildVersion", "Unknown"), tag.Replace("IsNightBuildVersion=\"False\"", "IsNightBuildVersion=\"True\"") })
            Assert.Equal(EditorBuild.Error, Assert.Throws<InvalidDataException>(() => Verify(bad, "19.0.0.5")).Message);
    }
}
