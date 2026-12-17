using System.Diagnostics;
using System.Text.Json;

namespace MachineMakerMcp;

// Launchers through 0.32.0 update the server, but cannot update themselves.
// Redirect only their dedicated bare fetch cache. Never edit a user's other
// repositories, Git profile, launcher executable or signature verification.
internal static class LegacyUpdateFeed
{
    private const string Old = "https://github.com/Dizory/MachineMakerMcp";
    private const string Target = "https://gitflic.ru/project/ardent/machinemakermcp.git";

    internal static void Migrate()
    {
        try
        {
            string home = Path.GetFullPath(Environment.GetEnvironmentVariable("MM_MCP_CACHE") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MachineMakerMcp", "cache"));
            string expected = Path.Combine(home, MachineTools.Version);
            if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), expected,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
            using var lease = new FileStream(Path.Combine(home, "updating.lock"), FileMode.Open,
                FileAccess.Write, FileShare.None);
            using var state = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, "active.json")));
            if (!state.RootElement.TryGetProperty("Current", out var current) ||
                current.GetString() != MachineTools.Version) return;
            foreach (var feed in Directory.EnumerateDirectories(home, "feed*.git"))
                Redirect(feed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A busy or read-only cache must not keep an installed server from starting.
            Console.Error.WriteLine("Update feed migration skipped. Retry at next start or reinstall the GitFlic launcher.");
        }
    }

    internal static void Redirect(string feed)
    {
        string name = Path.GetFileNameWithoutExtension(feed);
        if (name != "feed" && !(name.StartsWith("feed-", StringComparison.Ordinal) &&
            int.TryParse(name.AsSpan(5), out int n) && n > 0 && name == $"feed-{n}")) return;
        string config = Path.Combine(feed, "config");
        string fetched = Path.Combine(feed, "FETCH_HEAD");
        if (!File.Exists(config) || !File.Exists(fetched) || !File.Exists(Path.Combine(feed, "HEAD")) ||
            new DirectoryInfo(feed).Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(config).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(fetched).HasFlag(FileAttributes.ReparsePoint)) return;
        string? head = File.ReadLines(fetched).FirstOrDefault();
        if (head == null || !(head.EndsWith(" " + Old, StringComparison.Ordinal) ||
            head.EndsWith(" " + Old + ".git", StringComparison.Ordinal))) return;
        string existing = File.ReadAllText(config);
        if (!existing.Contains("bare = true", StringComparison.OrdinalIgnoreCase) ||
            existing.Contains("[url ", StringComparison.OrdinalIgnoreCase) ||
            existing.Contains("[remote ", StringComparison.OrdinalIgnoreCase)) return;

        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "config", "--file", config, "--add", $"url.{Target}.insteadOf", Old + ".git" }
        };
        using var git = Process.Start(start)!;
        git.StandardInput.Close();
        if (!git.WaitForExit(3000))
        {
            git.Kill();
            throw new IOException("Git config timed out.");
        }
        if (git.ExitCode != 0) throw new IOException("Cannot update the legacy feed.");
    }
}
