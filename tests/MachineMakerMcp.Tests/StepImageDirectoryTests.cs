using System.Security.Cryptography;

namespace MachineMakerMcp.Tests;

public sealed class StepImageDirectoryTests
{
    [Fact]
    public void CleanupPreservesReplacementWithSameBytesAndEditedFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var output = StepImageDirectory.Create();
        byte[] bytes = "synthetic"u8.ToArray();
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string FileAt(string name) => Path.Combine(output.Path, name);
        try
        {
            foreach (var name in new[] { "copy.OSD", "edited.OSD", "clean.OSD", "locked.OSD" })
                output.Write(name, bytes, hash);
            File.Move(FileAt("copy.OSD"), FileAt("original.OSD"));
            File.WriteAllBytes(FileAt("copy.OSD"), bytes);
            File.WriteAllText(FileAt("edited.OSD"), "different");
            using (File.Open(FileAt("locked.OSD"), FileMode.Open, FileAccess.Read, FileShare.None))
                output.Cleanup();
            Assert.False(File.Exists(FileAt("clean.OSD")));
            Assert.Equal(bytes, File.ReadAllBytes(FileAt("copy.OSD")));
            Assert.Equal(bytes, File.ReadAllBytes(FileAt("original.OSD")));
            Assert.Equal(bytes, File.ReadAllBytes(FileAt("locked.OSD")));
            Assert.Equal("different", File.ReadAllText(FileAt("edited.OSD")));
        }
        finally
        {
            foreach (var name in new[] { "copy.OSD", "edited.OSD", "clean.OSD", "locked.OSD", "original.OSD" })
                File.Delete(FileAt(name));
            Directory.Delete(output.Path);
        }
    }

    [Fact]
    public void CleanupRemovesUnchangedSet()
    {
        if (!OperatingSystem.IsWindows()) return;
        var output = StepImageDirectory.Create();
        byte[] bytes = "synthetic"u8.ToArray();
        output.Write("clean.OSD", bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        output.Cleanup();
        Assert.False(Directory.Exists(output.Path));
    }
}
