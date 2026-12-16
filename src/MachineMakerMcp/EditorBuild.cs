using System.Xml;

namespace MachineMakerMcp;

// PlayerSettings.bundleVersion and IsNightBuildVersion were checked on these exact builds.
// https://github.com/Dizory/MachineMaker19-Research/blob/a95e8672f13d5b3b9f5ef51cfd7330caceae8ad9/contracts/layout/editor-builds.json
internal static class EditorBuild
{
    internal const string Error = "EDITOR_VERSION_READBACK_FAILED";
    internal const string Node = "MachineMakerVersion";
    internal const string NightFlag = "IsNightBuildVersion";
    internal const string CoreEe2cac = "ee2cac92812e484efb5fd934864408ce7fcedd44538d717203b4037910797a48";

    internal static string? Match(string settings, string assembly, string core) => (settings, assembly, core) switch
    {
        ("08f2c6e5cee7ccc02c273ff9eb4cd15dcec5b0a3c3ee564e6a485a2c98676741",
         "c23ca03c3b24da86b1da8117cb12e1cce2f97a910394e6f0f5dbf0b22f0216c3",
         CoreEe2cac) => "19.0.0.5",
        ("7cbc65a111690b47f0fce0b6304e28f384f6b5aeadeb715d3528446aa9de6963",
         "9d18f839888cada989fcf94c022e410d9fca2a0cdca0e56c4e60d87168e8b9ad",
         CoreEe2cac) => "20.0.1.7",
        _ => null
    };


    internal static void VerifyXml(XmlNode machine, string? version)
    {
        var entries = machine.SelectNodes(".//SCType[@ID='MachineMakerVersion']")!;
        if (version == null && entries.Count == 0) return;
        if (version == null || entries.Count != 1 || entries[0] is not XmlElement entry ||
            entry.ParentNode != machine || entry.GetAttribute("Type") != "String" ||
            entry.GetAttribute("Enabled") != "False" || entry.GetAttribute(NightFlag) != "False" ||
            entry.GetAttribute("DefaultValue") != version)
            throw new InvalidDataException(Error);
    }
}
