using System.ComponentModel;
using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "search_plm_postprocessors", ReadOnly = true, Idempotent = true),
     Description("Искать постпроцессоры в настроенном HTTP-каталоге PLM. Возвращает SHA-256 каталога, версии и ревизии для точного выбора.")]
    public static Task<string> SearchPlmPostprocessors(string? query = null, CancellationToken cancellationToken = default) =>
        Run(cancellationToken, async () =>
        {
            if (query is { Length: > 128 }) throw PlmHttpCatalog.Error("QUERY");
            using var provider = PlmHttpCatalog.FromEnvironment();
            var result = await provider.Read(cancellationToken);
            return new
            {
                schema = PlmHttpCatalog.Schema, catalogSha256 = result.Sha256,
                items = result.Items.Where(i => string.IsNullOrEmpty(query) ||
                    i.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    i.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(i => new { i.Id, i.Name, i.Version, i.Revision, i.FileName, i.Sha256, i.Size })
            };
        });

    [McpServerTool(Name = "download_plm_postprocessor", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Скачать выбранную версию и ревизию постпроцессора из закреплённого HTTP-каталога. Возвращает проверенную локальную копию.")]
    public static Task<string> DownloadPlmPostprocessor(string catalogSha256, string id, string version, string revision,
        CancellationToken cancellationToken = default) => Run(cancellationToken, async () =>
    {
        using var provider = PlmHttpCatalog.FromEnvironment();
        var artifact = await provider.Download(catalogSha256, id, version, revision, cancellationToken);
        var folder = StepImageDirectory.CreateKinematicDraft();
        try { return SavePlmFile(folder, artifact); }
        catch { folder.Cleanup(); throw; }
    });

    private static object SavePlmFile(StepImageDirectory folder, PlmHttpCatalog.Artifact artifact)
    {
        var item = artifact.Item;
        folder.Write(item.FileName, artifact.Bytes, item.Sha256);
        return new { item.Id, item.Version, item.Revision, item.FileName, item.Sha256,
            path = Path.Combine(folder.Path, item.FileName), item.Size };
    }

    private static async Task<PlmHttpCatalog.Artifact> ResolveRemotePlm(JsonElement value,
        Func<PlmHttpCatalog> createProvider, CancellationToken token)
    {
        var fields = KinematicTree.Fields(value, "value", "editor", "remote");
        var choice = KinematicTree.Fields(fields["remote"], "remote", "catalogSha256", "id", "version", "revision");
        using var provider = createProvider();
        return await provider.Download(KinematicTree.ReadText(choice["catalogSha256"], "catalogSha256"),
            KinematicTree.ReadText(choice["id"], "id"), KinematicTree.ReadText(choice["version"], "version"),
            KinematicTree.ReadText(choice["revision"], "revision"), token);
    }
}

internal sealed class PlmHttpCatalog : IDisposable
{
    internal const string Schema = "mm.plm-http/1";
    private const int ArtifactLimit = 32 * 1024 * 1024;
    private const int CatalogLimit = 1024 * 1024;
    private readonly Uri catalog;
    private readonly HttpClient client;

    internal sealed record Item(string Id, string Name, string Version, string Revision, string FileName,
        string RelativePath, string Sha256, int Size);
    private sealed record Manifest(string Schema, Item[] Items);
    internal sealed record Catalog(string Sha256, Item[] Items);
    internal sealed record Artifact(Item Item, byte[] Bytes);

    internal static PlmHttpCatalog FromEnvironment() => new(Environment.GetEnvironmentVariable("MM_PLM_CATALOG_URL"),
        new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });

    internal PlmHttpCatalog(string? url, HttpMessageHandler handler)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !string.IsNullOrEmpty(address.UserInfo) ||
            !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment) ||
            !(address.Scheme == "https" || address.Scheme == "http" && address.IsLoopback) ||
            !SafePath(address.AbsolutePath[1..]) || !address.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            handler.Dispose();
            throw Error("SOURCE");
        }
        catalog = address;
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<Catalog> Read(CancellationToken token)
    {
        var data = await Get(catalog, CatalogLimit, null, token);
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(data, JsonSerializerOptions.Web); }
        catch (JsonException) { throw Error("CATALOG"); }
        if (manifest is not { Schema: Schema, Items.Length: <= 1024 }) throw Error("CATALOG");
        var versions = new HashSet<(string, string, string)>();
        foreach (var item in manifest.Items)
        {
            if (item == null || !Label(item.Id) || !Label(item.Name) || !Label(item.Version) || !Label(item.Revision) ||
                !SafePath(item.RelativePath) || !SafePath(item.FileName) || item.FileName.Contains('/') ||
                item.RelativePath.Split('/')[^1] != item.FileName ||
                Path.GetExtension(item.FileName).ToLowerInvariant() is not (".sppx" or ".spp") ||
                item.Size is < 1 or > ArtifactLimit || !Digest(item.Sha256) ||
                !versions.Add((item.Id, item.Version, item.Revision)))
                throw Error("CATALOG_ITEM");
            try { LocalSnapshot.PathParts(@"C:\" + item.FileName, "PLM"); }
            catch (McpException) { throw Error("CATALOG_ITEM"); }
        }
        return new(OsdTools.Hash(data), manifest.Items);
    }

    internal async Task<Artifact> Download(string catalogSha256, string id, string version, string revision, CancellationToken token)
    {
        if (!Digest(catalogSha256) || !Label(id) || !Label(version) || !Label(revision)) throw Error("SELECTION");
        var snapshot = await Read(token);
        if (!snapshot.Sha256.Equals(catalogSha256, StringComparison.OrdinalIgnoreCase)) throw Error("STALE_CATALOG");
        var item = snapshot.Items.SingleOrDefault(i => i.Id == id && i.Version == version && i.Revision == revision)
            ?? throw Error("SELECTION");
        Uri file = new(catalog, item.RelativePath);
        if (!string.Equals(file.GetLeftPart(UriPartial.Authority), catalog.GetLeftPart(UriPartial.Authority), StringComparison.Ordinal) ||
            !file.AbsolutePath.StartsWith(catalog.AbsolutePath[..(catalog.AbsolutePath.LastIndexOf('/') + 1)], StringComparison.Ordinal))
            throw Error("TARGET");
        var bytes = await Get(file, item.Size, item.Size, token);
        if (!OsdTools.Hash(bytes).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase)) throw Error("FILE_HASH");
        return new(item with { Sha256 = item.Sha256.ToLowerInvariant() }, bytes);
    }

    private async Task<byte[]> Get(Uri address, int limit, int? expected, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count != 0)
                throw Error("HTTP_STATUS");
            if (response.Content.Headers.ContentLength is { } length && (length > limit || expected is { } exact && length != exact))
                throw Error("SIZE");
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (output.Length + count > limit) throw Error("SIZE");
                output.Write(buffer, 0, count);
            }
            if (expected is { } size && output.Length != size) throw Error("SIZE");
            return output.ToArray();
        }
        catch (HttpRequestException) { throw Error("TRANSPORT"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw Error("TIMEOUT"); }
    }

    private static bool SafePath(string? text) => text is { Length: > 0 and <= 512 } &&
        text.Split('/').All(segment => segment is { Length: > 0 and <= 128 } && segment[0] != '.' && segment[^1] != '.' &&
            segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));

    private static bool Label(string? value) => value is { Length: > 0 and <= 256 } && !value.Any(char.IsControl);
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    public void Dispose() => client.Dispose();
    internal static McpException Error(string reason) => new("KINEMATIC_PLM_HTTP_" + reason);
}
