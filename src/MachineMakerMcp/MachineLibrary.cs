using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class MachineLibrary
{
    internal static string PathToTemplates()
    {
        // Only XML data is read. An explicit local directory also works without CAM.
        string? path = Environment.GetEnvironmentVariable("MM_MACHINE_LIBRARY");
        if (string.IsNullOrWhiteSpace(path))
        {
            string? cam = Environment.GetEnvironmentVariable("MM_CAM_EXE");
            if (string.IsNullOrWhiteSpace(cam) || !Path.IsPathFullyQualified(cam) ||
                Path.GetFullPath(cam).StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(cam) ||
                !Path.GetFileName(cam).Equals("sc.exe", StringComparison.OrdinalIgnoreCase) ||
                Directory.GetParent(cam)?.Parent is not { } root)
                throw new McpException("KINEMATIC_STANDARD_CAM_REQUIRED: set MM_MACHINE_LIBRARY to a local XML directory");
            path = Path.Combine(root.FullName, "Supplement", "Machines");
        }
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal) ||
            !Directory.Exists(path)) throw new McpException("KINEMATIC_STANDARD_LIBRARY");
        return Path.GetFullPath(path);
    }
}
