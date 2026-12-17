using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

const string remote = "https://gitflic.ru/project/ardent/machinemakermcp.git";
string home = Path.GetFullPath(Environment.GetEnvironmentVariable("MM_MCP_CACHE") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MachineMakerMcp", "cache"));
Directory.CreateDirectory(home);
var statePath = Path.Combine(home, "active.json");
var lastCheck = Path.Combine(home, "check");
var offline = args.Contains("--offline") || Environment.GetEnvironmentVariable("MM_MCP_AUTOUPDATE") == "0";
var previous = args.Contains("--previous");
var check = args.Contains("--update-only");
State? active = ReadState();
if (!previous && (check || (!offline && (active == null || !File.Exists(Entry(active.Current)) ||
    File.GetLastWriteTimeUtc(lastCheck) < DateTime.UtcNow.AddHours(-6)))))
{
    try
    {
        using var sync = new FileStream(Path.Combine(home, "updating.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None);
        active = ReadState();
        Update();
        File.WriteAllText(lastCheck, "");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("MachineMakerMcp update: " + ex.Message);
        if (check) return 2;
    }
}
if (active is null)
{
    Console.Error.WriteLine("No installed server. Check access to GitFlic and run --update-only.");
    return 1;
}
var selected = previous ? active.Previous : active.Current;
if (!previous && !File.Exists(Entry(active.Current))) selected = active.Previous;
if (selected == null || !File.Exists(Entry(selected)))
{
    Console.Error.WriteLine("Requested server version is unavailable.");
    return 1;
}
if (check)
{
    Console.Error.WriteLine($"Ready: {selected}");
    return 0;
}
var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, ArgumentList = { Entry(selected) } };
using var server = Process.Start(start)!;
server.WaitForExit();
return server.ExitCode;

string Entry(string version) => Path.Combine(home, Version.Parse(version).ToString(3), "MachineMakerMcp.dll");
State? ReadState() => File.Exists(statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllBytes(statePath)) : null;

void Update()
{
    // A killed shallow fetch may leave Git's lock behind. Never delete or
    // overwrite a lock, even while we hold our own exclusive updater lease.
    string repo = SelectFeed();
    if (!File.Exists(Path.Combine(repo,"HEAD"))) Run("git", home, "init", "--bare", "--quiet", repo);
    bool canStartOffline = active != null && File.Exists(Entry(active.Current));
    int timeoutMs = check || !canStartOffline ? 90_000 : 8_000;
    RunWithTimeout(timeoutMs, "git", repo, "-c", "credential.helper=", "fetch", "--quiet", "--depth=1", "--no-tags", remote, "refs/heads/stable");
    byte[] Blob(string file) => Run("git", repo, "cat-file", "blob", "FETCH_HEAD:" + file);
    byte[] json = Blob("manifest.json");
    using var rsa = RSA.Create();
    using var key = new StreamReader(typeof(State).Assembly.GetManifestResourceStream("release.spki")!);
    rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key.ReadToEnd()), out _);
    if (!rsa.VerifyData(json, Blob("manifest.sig"), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
        throw new InvalidDataException("Invalid release signature.");
    var release = JsonSerializer.Deserialize<Release>(json)!;
    var version = Version.Parse(release.Version);
    // Product is the signed protocol identity, independent of the Git host.
    if (version.ToString(3) != release.Version || release.Product != "Dizory/MachineMakerMcp")
        throw new InvalidDataException("Invalid release metadata.");
    if (active != null)
    {
        var current = Version.Parse(active.Current);
        if (version < current) throw new InvalidOperationException("Downgrade rejected.");
        if (version == current)
        {
            if (release.Sha256 != active.Sha256) throw new InvalidOperationException("Changed release rejected.");
            if (File.Exists(Entry(active.Current))) return;
        }
    }
    byte[] archive = Blob("server.zip");
    if (Convert.ToHexString(SHA256.HashData(archive)) != release.Sha256)
        throw new InvalidDataException("Archive digest mismatch.");
    string pending = Path.Combine(home, ".prepare-" + Guid.NewGuid().ToString("N"));
    try
    {
        using (var stream = new MemoryStream(archive))
            ZipFile.ExtractToDirectory(stream, pending);
        var info = Run("dotnet", pending, Path.Combine(pending, "MachineMakerMcp.dll"), "--self-test");
        if (Encoding.UTF8.GetString(info).Trim() != release.Version)
            throw new InvalidDataException("Server self-test failed.");
        string final = Path.Combine(home, release.Version);
        if (Directory.Exists(final)) Directory.Move(final, final + ".old-" + Guid.NewGuid().ToString("N"));
        Directory.Move(pending, final);
        var before = active?.Current == release.Version ? active?.Previous : active?.Current;
        var state = new State(release.Version, before, release.Sha256);
        File.WriteAllBytes(statePath + ".tmp", JsonSerializer.SerializeToUtf8Bytes(state));
        File.Move(statePath + ".tmp", statePath, true);
        active = state;
    }
    finally
    {
        if (Directory.Exists(pending)) Directory.Delete(pending, true);
    }
}

string SelectFeed()
{
    for (int i = 0; ; i++)
    {
        string path = Path.Combine(home, i == 0 ? "feed.git" : $"feed-{i}.git");
        if (!File.Exists(Path.Combine(path, "shallow.lock")) &&
            !File.Exists(Path.Combine(path, "FETCH_HEAD.lock")) &&
            !File.Exists(Path.Combine(path, "config.lock"))) return path;
    }
}

// Git must never read MCP requests from stdin or write progress to the protocol stream.
static byte[] Run(string program, string cwd, params string[] arguments) =>
    RunWithTimeout(8_000, program, cwd, arguments);

static byte[] RunWithTimeout(int timeoutMs, string program, string cwd, params string[] arguments)
{
    var start = new ProcessStartInfo(program)
    {
        WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
    };
    start.Environment["GIT_TERMINAL_PROMPT"] = "0";
    start.Environment["GCM_INTERACTIVE"] = "Never";
    foreach (var arg in arguments) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    process.StandardInput.Close();
    using var buffer = new MemoryStream();
    var copy = process.StandardOutput.BaseStream.CopyToAsync(buffer);
    var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    if (!process.WaitForExit(timeoutMs))
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        process.WaitForExit(2_000);
        throw new TimeoutException($"{program} timed out after {timeoutMs / 1000}s. Retry with --update-only.");
    }
    copy.GetAwaiter().GetResult();
    discard.GetAwaiter().GetResult();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{program} failed ({process.ExitCode}).");
    return buffer.ToArray();
}

record Release(string Product, string Version, string Sha256);
record State(string Current, string? Previous, string Sha256);
