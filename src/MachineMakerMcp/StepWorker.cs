using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace MachineMakerMcp;

// Each conversion writes into a new private export folder.
internal static class StepWorker
{
    internal const string Pair = "ba441a7c8096fdaf5e0a82a1860688ba11be547af091eb50131e10b2ef5db2e0";
    private const string PairCm = "a9d85e3bbdb4fc190ef883058bfea3fdd08f1b7519cc421fb61e348d92c6fa59";
    private const string PairM = "20d1aebcb24b5ae5657fd4c8c1f5d0884e65dacff328edc54a8474dcfc1577a8";
    private const string TwinCD = "8bae99c6ddae43a9904cf45b4a56e4a44ee44e2850f580bfe159c07ef1dff4fa";
    private const string TwinDC = "4c2e763240e47b81ec93aa621cd5a10544b3a0da5eac1bced3114508ffd57a54";
    private const string TwinCmCD = "e088ee606236ea1990f43f3464501fc15abfb0b926cfbfed15f976d665c1341b";
    private const string TwinCmDC = "1a283b28d2d2c5eb35e860b5f292cc289e6ae455ab4133ecf381f029a7aabdc3";
    private const string TwinMCD = "eaf65756e92a8ba264f21d8788e24e7488acdd56833e1ced542ca8c157268b39";
    private const string TwinMDC = "cdb20163ceb01925551fb6540a75172deaa09e61ff55f5a36f17a0dfab0a04b0";
    internal const int SourceLimit = 4998;
    internal const int GeneralSourceLimit = 512 * 1024 * 1024;
    internal const int ImageLimit = 128 * 1024 * 1024;
    internal const int TriangleLimit = 2_000_000;
    internal const int ModelLimit = 4096;
    internal const int NodeLimit = 32768;
    internal const int ManifestLimit = 32 * 1024 * 1024;
    internal const long TotalImageLimit = 2L * 1024 * 1024 * 1024;
    private const int FileLimit = 4 * 1024 * 1024;
    private const int LogLimit = 65_536;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> LogNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "(LogSTEP).txt", "LogSTEP.txt", "pair.step(LogSTEP).txt", "pair(LogSTEP).txt",
        "pair.step (LogSTEP).txt", "pair (LogSTEP).txt"
    };

    private static (int Length, int Models, int Nodes19, int Nodes20, string? Profile) Fixture(string digest) => digest switch
    {
        Pair => (3757, 2, 4, 6, "Pair-mm"),
        PairCm => (3757, 2, 4, 6, "Pair-cm"),
        PairM => (3751, 2, 4, 6, "Pair-m"),
        TwinCD => (SourceLimit, 4, 10, 14, "Twin-CD-mm"),
        TwinDC => (SourceLimit, 4, 10, 14, "Twin-DC-mm"),
        TwinCmCD => (SourceLimit, 4, 10, 14, "Twin-CD-cm"),
        TwinCmDC => (SourceLimit, 4, 10, 14, "Twin-DC-cm"),
        TwinMCD => (4992, 4, 10, 14, "Twin-CD-m"),
        TwinMDC => (4992, 4, 10, 14, "Twin-DC-m"),
        _ => default
    };

    internal static string? Profile(string digest, int length)
    {
        var fixture = Fixture(digest);
        return fixture.Length == length ? fixture.Profile : null;
    }

    internal static bool Supports(string digest, int length) => Profile(digest, length) != null;

    internal static bool IsMillimeterTwin(string digest) => digest is TwinCD or TwinDC;

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static (int Models, int Nodes) Shape(string version, string digest)
    {
        var (length, models, nodes19, nodes20, _) = Fixture(digest);
        if (length == 0)
            throw new InvalidDataException();
        return version switch
        {
            "19" => (models, nodes19),
            "20" => (models, nodes20),
            _ => throw new InvalidDataException()
        };
    }

    internal static int Run(string version, string sourceSha256, bool general = false, bool splitBodies = false)
    {
        if (version != "builtin") return 2;

        try
        {
            string job = Environment.CurrentDirectory;
            string input = VerifySource(job, sourceSha256, general, out var sourceBytes);
            if (Directory.EnumerateFileSystemEntries(job).Take(2).SingleOrDefault() != input)
                return 1;

            string output = Path.Combine(job, "export");
            StepStandalone.Export(sourceBytes, output, splitBodies);
            sourceBytes = [];

            VerifySource(job, sourceSha256, general, out _);
            byte[] manifest = BuildManifest(job, version, sourceSha256, general);
            using var file = new FileStream(Path.Combine(output, "pair.mm.json"), FileMode.CreateNew, FileAccess.Write);
            file.Write(manifest);
            return 0;
        }
        catch (McpException error)
        {
            if (Regex.IsMatch(error.Message, @"\ASTEP_[A-Z0-9_]{1,60}\z")) Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return 1; }
    }

    private static string VerifySource(string job, string expectedDigest, bool general, out byte[] source)
    {
        int length = general ? GeneralSourceLimit : Fixture(expectedDigest).Length;
        if (length == 0)
            throw new InvalidDataException();
        string path = LocalSnapshot.LocalPath(Path.Combine(job, "pair.step"), "STEP_PATH");
        source = Read(path, length);
        if ((!general && source.Length != length) || Digest(source) != expectedDigest ||
            (general && StepPart21.Inspect(source, CancellationToken.None).EntityRecords == 0))
            throw new InvalidDataException();
        return path;
    }


    internal static byte[] BuildManifest(string job, string version, string sourceSha256, bool general = false)
    {
        bool millimeters = general && version == "builtin";
        if (version == "builtin") general = true;
        var (modelCount, nodeCount) = general ? (ModelLimit, NodeLimit) : Shape(version, sourceSha256);
        // Both callers verify the private source before rebuilding the manifest.
        string source = LocalSnapshot.LocalPath(Path.Combine(job, "pair.step"), "STEP_PATH");
        var root = new DirectoryInfo(Path.GetDirectoryName(source)!);
        var output = new DirectoryInfo(Path.Combine(root.FullName, "export"));
        var models = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var logs = new List<(int Order, FileInfo File)>();
        FileInfo? tree = null;
        foreach (var directory in new[] { root, output })
        {
            bool isRoot = directory == root;
            var logNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException();
                if (isRoot && item is DirectoryInfo && item.Name == "export")
                    continue;
                if (item is not FileInfo file)
                    throw new InvalidDataException();
                if (isRoot && file.Name == "pair.step")
                    continue;
                if (LogNames.Contains(file.Name) && logNames.Add(file.Name))
                    logs.Add((isRoot ? 0 : 1, file));
                else if (!isRoot && tree == null && file.Name == "pair.step.JSON")
                    tree = file;
                else if (!isRoot && models.Count < modelCount && Regex.IsMatch(file.Name, @"\A[0-9a-f]{32}\.OSD\z"))
                    models.Add(file.Name, file);
                else
                    throw new InvalidDataException();
            }
        }

        if (tree == null || models.Count == 0 || (!general && models.Count != modelCount))
            throw new InvalidDataException();
        if (general && models.Values.Sum(f => f.Length) > TotalImageLimit)
            throw new InvalidDataException();

        string jsonText = StrictUtf8.GetString(Read(tree.FullName, general ? ManifestLimit : FileLimit));
        using var json = JsonDocument.Parse(StripBom(jsonText),
            new JsonDocumentOptions { MaxDepth = general ? 96 : 16, AllowDuplicateProperties = false });
        var nodes = new List<object>(nodeCount);
        var orderedModels = new List<FileInfo>(modelCount);
        var looks = new Dictionary<string, StepAppearance>();
        void Visit(JsonElement entry, string id, string? parent)
        {
            if (nodes.Count >= nodeCount || entry.ValueKind != JsonValueKind.Object ||
                entry.EnumerateObject().Any(p => p.Name is not ("Name" or "Model" or "Items") && !(millimeters && p.Name == "Appearance")))
                throw new InvalidDataException();
            string? name = entry.GetProperty("Name").GetString();
            string? model = entry.GetProperty("Model").GetString();
            if (string.IsNullOrEmpty(model))
                model = null;
            else
            {
                // Match Model against enumerated names before opening any OSD.
                if (!models.Remove(model, out var file))
                    throw new InvalidDataException();
                orderedModels.Add(file);
            }
            if (entry.TryGetProperty("Appearance", out var value))
            {
                if (model == null || value.Deserialize<StepAppearance>() is not { } appearance)
                    throw new InvalidDataException();
                appearance.Validate();
                looks.Add(model, appearance);
            }
            nodes.Add(new { id, parent, name, model });
            var children = entry.GetProperty("Items");
            if (children.ValueKind == JsonValueKind.String && children.GetString() == "")
                return;
            int index = 0;
            foreach (var child in children.EnumerateArray())
                Visit(child, $"{id}/Items/{index++}", id);
        }

        Visit(json.RootElement, "", null);
        if (models.Count != 0 || (!general && nodes.Count != nodeCount))
            throw new InvalidDataException();
        var diagnostics = new List<object>();
        foreach (var (_, file) in logs.OrderBy(log => log.Order)
                     .ThenBy(log => log.File.Name, StringComparer.OrdinalIgnoreCase))
            CollectErrors(file, diagnostics);
        var assets = orderedModels.Select(file =>
        {
            string sha256 = Digest(Read(file.FullName, general ? ImageLimit : FileLimit));
            return looks.TryGetValue(file.Name, out var appearance)
                ? (object)new { path = file.Name, sha256, ch = "not_requested", appearance = JsonSerializer.SerializeToElement(appearance, JsonSerializerOptions.Web) }
                : new { path = file.Name, sha256, ch = "not_requested" };
        }).ToArray();
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(
            new { schema = "mm.assembly/1", units = millimeters ? "mm" : "unknown", nodes, models = assets, diagnostics });
        if (manifest.Length > (general ? ManifestLimit : FileLimit))
            throw new InvalidDataException();
        return manifest;
    }

    private static byte[] Read(string path, int limit = FileLimit) =>
        LocalSnapshot.Read(path, "STEP", CancellationToken.None, limit).GetAwaiter().GetResult();

    private static string StripBom(string text) => text.StartsWith('\uFEFF') ? text[1..] : text;

    private static void CollectErrors(FileInfo log, List<object> diagnostics)
    {
        byte[] bytes = Read(log.FullName);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            text = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetString(bytes);
        }

        text = StripBom(text);
        int line = 1;
        // Match the probe's line boundaries, including a single line ending for CRLF.
        for (int i = 0; i < text.Length; line++)
        {
            if (text.AsSpan(i).StartsWith("ERR:", StringComparison.Ordinal))
            {
                if (diagnostics.Count >= LogLimit)
                    throw new InvalidDataException();
                diagnostics.Add(new { code = "converter_error", line });
            }
            int end = text.AsSpan(i).IndexOfAny("\n\r\v\f\u001c\u001d\u001e\u0085\u2028\u2029");
            if (end < 0)
                break;
            i += end + 1;
            if (text[i - 1] == '\r' && i < text.Length && text[i] == '\n')
                i++;
        }
    }
}
