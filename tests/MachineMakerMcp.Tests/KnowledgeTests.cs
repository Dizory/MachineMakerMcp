using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public class KnowledgeTests
{
    const string Commit = "c7a48ef0439429e90867ef194472cf394261d485";
    const string ChannelCommit = "6c174cd9fd91705df06ff69043a188e9649b1421";
    const string CardCommit = "36a19da14bf751ecc0e20c254f1b0378b060ada3";
    const string FirstTenTopicCommit = "158bb2a434a9e6bbfe7190efc7a5d5d3d3f7be21";
    static int Revision(string id) => id is "swiss.operation_channel" or "machine.reference_points" ? 2 : 1;
    const string SevenTopicCommit = "a80263d5a3e8ec73bbe55bb732a399df7ea387b1";
    const string SixTopicCommit = "7ea663225446b800da4ea3680a231fada5dcf8ed";
    const string OriginalCommit = "81535d455b20fa839ee65c6b85d9294a1b62b366";
    const string Id = "osd.no_primitives";
    static readonly Dictionary<string, (string Hash, string Source)> Approved = new(StringComparer.Ordinal)
    {
        ["assembly.exchange"] = ("6955c327f45886ca614160fb8fff80d7f25d8ba2cbfaf7a9dc24632d12c01856", SixTopicCommit),
        ["cldata.axis_matching"] = ("b3b7dad94339144a923da216b00a7cbc1bcff72a03a9302d3643f14e1ae4eff2", SixTopicCommit),
        ["geometry.collision_hulls"] = ("5cfea64afaa4633637a53dc697e8b2f2b2adc5e1bc1d24ac5d22f0fd8bb1e299", SixTopicCommit),
        ["machine.card"] = ("b8ccf225367cdd1b25ab88e52e71fa88cbb9486d638f11887933d3354a66f68a", CardCommit),
        ["machine.collision_pairs"] = ("3e37e01001dce241e8a707bdc1ddb464bb61c68c660c8e3e4e0180e637c466f1", "f8dc2e248a5fc58f06c254b330da46dc8100e465"),
        ["machine.editor_version"] = ("6720aa647c5b126cd40142a4839ceeef54f4625b5343098d34702a845f66b821", "444b783d02a4701551441825b43a06eefb01fc69"),
        ["machine.reference_points"] = ("081772bc4be2c7f4b30390396b43a713a3f148faa6989ee902168a4307e091e3", "351e3f26db2e9e2e7b4a80f16db194a9b7a8e54f"),
        ["osd.no_primitives"] = ("49bfba0a1b590cc2e35d73b911290728c6fe97574c015d62871f0bd083ca3894", OriginalCommit),
        ["osd.solidcraft_roundtrip"] = ("c0601e0929769118ba737a688274503e52d469e06bc41f9f0291b3141de23e32", "a78fd4039ba5488ddf90b513adfd16915859ba14"),
        ["step.assembly"] = ("318b53c121d3e3ffebe8dcd7bdf63dd8692908c5cad200873028ac6f92392901", SixTopicCommit),
        ["swiss.manual_b"] = ("b9fea671c7fe564a4f8c51f35f835f915b5ff58b8d966310dc1f498fa244ddd8", SixTopicCommit),
        ["swiss.tool_connectors"] = ("94e803acfcf833c9c2cf4e59a6d7a41aee6320ecaa342876d9fa84ab6b584d76", SevenTopicCommit),
        ["swiss.operation_channel"] = ("c12d82eafab176fb4ca39c1fd84567439bd51d4c0fca01aff894914f077c07f1", ChannelCommit),
        ["swiss.tool1_enabled"] = ("6b7186e5d7ca75bafa33effa4c78db074ebe4ac9ea5a73fb849ea7103c886ad3", FirstTenTopicCommit),
        ["swiss.tool_placement"] = ("55e87d5ad7dc3ad872cbb9947201dc4abe4bd9599950604e860491e0d28fc12b", FirstTenTopicCommit),
    };

    [Fact]
    public void EmbeddedFilesMatchApprovedBytesAndHaveAttribution()
    {
        var notice = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "knowledge", "NOTICE.md"));
        Assert.Contains(Commit, notice);
        foreach (var (id, approval) in Approved)
        {
            using var stream = typeof(KnowledgeTools).Assembly.GetManifestResourceStream($"knowledge.{id}.json");
            Assert.NotNull(stream);
            Assert.Equal(approval.Hash, Convert.ToHexStringLower(SHA256.HashData(stream)));
            var source = approval.Source;
            Assert.Contains($"[`{id}`](https://github.com/anzory/MachineMaker19-Research/blob/{source}/knowledge/topics/{id}.json) | anzory | {Revision(id)} |", notice);
        }
    }

    [Fact]
    public async Task FindsDiagnosticOfflineAndRecoversAfterUnknownId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var entry = Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MachineTools).Assembly.Location;
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "Knowledge tests", Command = "dotnet", Arguments = [entry],
            WorkingDirectory = Path.GetTempPath()
        }), cancellationToken: timeout.Token);
        Assert.Contains("mm_knowledge_list", client.ServerInstructions);
        Assert.Contains("mm_knowledge(id)", client.ServerInstructions);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(Id, tools.Single(x => x.Name == "inspect_osd").Description);
        foreach (var name in new[] { "mm_knowledge_list", "mm_knowledge" })
            Assert.True(tools.Single(x => x.Name == name).ProtocolTool.Annotations?.ReadOnlyHint);

        async Task<string> Call(string name, string? id = null, bool error = false)
        {
            var result = await client.CallToolAsync(name,
                id == null ? null : new Dictionary<string, object?> { ["id"] = id },
                cancellationToken: timeout.Token);
            var text = result.Content.OfType<TextContentBlock>().Single().Text!;
            Assert.Equal(error, result.IsError == true);
            return text;
        }

        var list = JsonSerializer.Deserialize<JsonElement>(await Call("mm_knowledge_list"));
        Assert.Equal(Commit, list.GetProperty("sourceCommit").GetString());
        Assert.False(list.TryGetProperty("sourceOverrides", out _));
        var summaries = list.GetProperty("topics").EnumerateArray()
            .ToDictionary(t => t.GetProperty("id").GetString()!, StringComparer.Ordinal);
        Assert.Equal(Approved.Keys.Order(), summaries.Keys.Order());
        string[] Find(string code) => summaries.Where(pair => pair.Value.GetProperty("codes")
            .EnumerateArray().Any(item => item.GetString() == code)).Select(pair => pair.Key).ToArray();
        Assert.Equal(Id, Assert.Single(Find("OSD_NO_PRIMITIVES")));
        foreach (var code in new[] { "mesh_fallback", "mesh_repair" })
            Assert.Equal("osd.solidcraft_roundtrip", Assert.Single(Find(code)));
        Assert.Equal("step.assembly", Assert.Single(Find("converter_error")));
        Assert.Equal("assembly.exchange", Assert.Single(Find("MISSING_AT_EXPORT")));
        foreach (var code in new[] { "card-image-unset", "card-image-missing", "card-group-unset" })
            Assert.Equal("machine.card", Assert.Single(Find(code)));
        foreach (var code in new[] { "FRAME_FORMAT", "REFERENCE_FORMAT", "REFERENCE_PAIR_REQUIRED", "REFERENCE_CONFLICT" })
            Assert.Equal("machine.reference_points", Assert.Single(Find(code)));
        Assert.Empty(Find("missing_at_export"));
        Assert.Empty(Find("converter"));
        foreach (var id in new[] { "geometry.collision_hulls", "machine.collision_pairs", "machine.editor_version", "swiss.manual_b", "cldata.axis_matching", "swiss.tool_connectors",
            "swiss.operation_channel", "swiss.tool1_enabled", "swiss.tool_placement" })
            Assert.Empty(summaries[id].GetProperty("codes").EnumerateArray());
        foreach (var unknown in new[] { "OSD.NO_PRIMITIVES", "../knowledge/NOTICE.md", "swiss.unknown" })
            Assert.Contains(unknown, await Call("mm_knowledge", unknown, true));

        // Request a new topic immediately after three errors in the same session.
        foreach (var (id, summary) in summaries.OrderByDescending(pair => pair.Key == "machine.reference_points"))
        {
            Assert.Equal(4, summary.EnumerateObject().Count());
            Assert.Equal(Revision(id), summary.GetProperty("revision").GetInt32());
            var full = JsonSerializer.Deserialize<JsonElement>(await Call("mm_knowledge", id));
            Assert.Equal(Commit, full.GetProperty("sourceCommit").GetString());
            var topic = full.GetProperty("topic");
            foreach (var key in new[] { "id", "revision", "title", "codes" })
                Assert.True(JsonElement.DeepEquals(summary.GetProperty(key), topic.GetProperty(key)));
            using var stream = typeof(KnowledgeTools).Assembly.GetManifestResourceStream($"knowledge.{id}.json")!;
            Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(stream), topic));
        }
    }
}
