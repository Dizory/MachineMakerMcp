using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class PlmHttpCatalogTests
{
    [Fact]
    public async Task PinsRemoteRevisionAndShipsVerifiedPostprocessorWithNewDraft()
    {
        const string catalogUrl = "https://plm.example/catalog/current.json";
        const string fileUrl = "https://plm.example/catalog/exports/Cell.sppx";
        byte[] file = [1, 2, 3];
        byte[] Manifest(string path = "exports/Cell.sppx") => JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = PlmHttpCatalog.Schema,
            items = new[]
            {
                new { id = "cell", name = "Cell", version = "19", revision = "r8", fileName = "Cell.sppx",
                    relativePath = path, sha256 = OsdTools.Hash(file), size = file.Length }
            }
        });
        byte[] manifest = Manifest();
        string pin = OsdTools.Hash(manifest);
        var requests = new List<string>();
        PlmHttpCatalog Provider(byte[] catalog, byte[] payload, bool redirect = false) =>
            new(catalogUrl, new FakeHandler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Null(request.Headers.Authorization);
                Assert.Null(request.Content);
                string destination = request.RequestUri!.AbsoluteUri;
                requests.Add(destination);
                if (redirect)
                    return new HttpResponseMessage(HttpStatusCode.Redirect)
                        { Headers = { Location = new Uri("https://elsewhere.example/stolen") } };
                return destination switch
                {
                    catalogUrl => Response(catalog),
                    fileUrl => Response(payload),
                    _ => throw new InvalidOperationException(destination)
                };
            }));

        using (var provider = Provider(manifest, file))
        {
            var search = await provider.Read(default);
            Assert.Equal(pin, search.Sha256);
            Assert.Equal("r8", Assert.Single(search.Items).Revision);
            var stale = await Assert.ThrowsAsync<McpException>(() =>
                provider.Download(new string('0', 64), "cell", "19", "r8", default));
            Assert.EndsWith("STALE_CATALOG", stale.Message);
        }
        Assert.All(requests, uri => Assert.Equal(catalogUrl, uri));
        using (var redirect = Provider(manifest, file, redirect: true))
            Assert.EndsWith("HTTP_STATUS", (await Assert.ThrowsAsync<McpException>(() => redirect.Read(default))).Message);
        using (var traversal = Provider(Manifest("../exports/Cell.sppx"), file))
            Assert.EndsWith("CATALOG_ITEM", (await Assert.ThrowsAsync<McpException>(() => traversal.Read(default))).Message);
        using (var crossOrigin = Provider(Manifest("//elsewhere.example/Cell.sppx"), file))
            Assert.EndsWith("CATALOG_ITEM", (await Assert.ThrowsAsync<McpException>(() => crossOrigin.Read(default))).Message);
        Assert.All(requests, uri => Assert.Equal(catalogUrl, uri));
        using (var tampered = Provider(manifest, [3, 2, 1]))
            Assert.EndsWith("FILE_HASH", (await Assert.ThrowsAsync<McpException>(() =>
                tampered.Download(pin, "cell", "19", "r8", default))).Message);

        using var source = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Fixture","nodes":[{"id":"Base","kind":"base"}]}
            """)));
        var properties = JsonSerializer.SerializeToElement(new[]
        {
            new { path = "SPPPLMObject", value = new { editor = "PPPLMSelector",
                remote = new { catalogSha256 = pin, id = "cell", version = "19", revision = "r8" } } }
        });
        using var applied = JsonDocument.Parse(await OsdTools.ApplyMachinePropertyEditorsCore(
            source.RootElement.GetProperty("path").GetString()!,
            source.RootElement.GetProperty("sourceSha256").GetString()!, properties, true,
            () => Provider(manifest, file), default));
        var result = applied.RootElement;
        var post = result.GetProperty("postprocessor");
        string downloaded = post.GetProperty("path").GetString()!;
        Assert.Equal(OsdTools.Hash(file), post.GetProperty("sha256").GetString());
        Assert.Equal(file, await File.ReadAllBytesAsync(downloaded));
        var draft = result.GetProperty("draft");
        string xml = draft.GetProperty("path").GetString()!;
        Assert.Equal(Path.GetDirectoryName(xml), Path.GetDirectoryName(downloaded));
        Assert.Equal("Cell.sppx", (string?)XDocument.Load(xml).Descendants("SPPFile").Single().Attribute("DefaultValue"));
        using var zip = ZipFile.OpenRead(draft.GetProperty("archive").GetProperty("path").GetString()!);
        using var entry = zip.GetEntry("Cell.sppx")!.Open();
        using var verify = new MemoryStream();
        await entry.CopyToAsync(verify);
        Assert.Equal(file, verify.ToArray());
    }

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
