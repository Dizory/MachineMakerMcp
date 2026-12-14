using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MachineMakerMcp.Tests;

public sealed class MillingCollisionPairsTests
{
    [Theory]
    [InlineData("null", "COLLISION_PAIRS_FORMAT")]
    [InlineData("{}", "COLLISION_PAIRS_FORMAT")]
    [InlineData("[null]", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ"}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node2":true}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node2":""}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"Node1":"AxisZ","node2":"Schema"}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node1":"AxisZ","node2":"Schema"}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node2":"Schema","withChildren":false}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node2":"\u0000"}]""", "COLLISION_NODE_UNKNOWN")]
    [InlineData("""[{"node1":"AxisZ","node2":"\uD800"}]""", "COLLISION_NODE_UNKNOWN")]
    [InlineData("""[{"node1":"\uDC00","node2":"Schema"}]""", "COLLISION_NODE_UNKNOWN")]
    [InlineData("""[{"node1":"AxisZ","\uD800":"Schema"}]""", "COLLISION_PAIRS_FORMAT")]
    [InlineData("""[{"node1":"AxisZ","node2":"AxisZ"}]""", "COLLISION_PAIR_SAME_NODE")]
    [InlineData("""[{"node1":"AxisZ","node2":"Schema"},{"node1":"AxisZ","node2":"Schema"}]""", "COLLISION_PAIR_DUPLICATE")]
    [InlineData("""[{"node1":"AxisZ","node2":"Schema"},{"node1":"Schema","node2":"AxisZ"}]""", "COLLISION_PAIR_DUPLICATE")]
    public void RejectsInvalidJson(string json, string code) =>
        Assert.Equal(code, Assert.Throws<InvalidDataException>(() =>
            MillingCollisionPairs.Parse(JsonSerializer.Deserialize<JsonElement>(json))).Message);

    [Theory]
    [InlineData("Z", "COLLISION_NODE_UNKNOWN")]
    [InlineData("AxisY", "COLLISION_NODE_NO_MODEL")]
    [InlineData("AxisX", "COLLISION_NODE_AMBIGUOUS")]
    public void ResolvesOnlyUnambiguousIdsWithOwnGeometry(string node, string code)
    {
        var doc = new XmlDocument { XmlResolver = null };
        doc.LoadXml("""
            <Schema><ImageFile DefaultValue="Images\Base.osd"/>
              <SCType ID="AxisY"><SCType ID="AxisX"><ImageFile DefaultValue="Images\X.osd"/></SCType></SCType>
              <SCType ID="AxisX"/>
            </Schema>
            """);
        Assert.Equal(code, Assert.Throws<InvalidDataException>(() => MillingCollisionPairs.CheckTargets(
            doc.DocumentElement!, [new("Schema", node)], ["Base.osd", "X.osd"])).Message);
    }

    [Fact]
    public async Task InvalidUtf16InRawRequestsReturnsPairErrorsAndKeepsSessionAlive()
    {
        // Write the JSON escapes directly. A typed client would reject or replace a lone surrogate.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MillingTools).Assembly.Location },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
        })!;
        try
        {
            await server.StandardInput.WriteLineAsync("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"pairs","version":"1"}}}
                """);
            Assert.True((await Receive(1)).TryGetProperty("capabilities", out _));
            await server.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await Check(2, "create_milling_draft", """{"node1":"AxisZ","node2":"\uD800"}""", "COLLISION_NODE_UNKNOWN");
            await Check(3, "create_milling_draft_from_assembly", """{"node1":"\uDC00","node2":"Schema"}""", "COLLISION_NODE_UNKNOWN");
            await Check(4, "create_milling_draft", """{"node1":"AxisZ","\uD800":"Schema"}""", "COLLISION_PAIRS_FORMAT");
            await Check(5, "create_milling_draft", """{"node1":"\uD800\uDC00","node2":"\uD800\uDC00"}""", "COLLISION_PAIR_SAME_NODE");
        }
        finally
        {
            server.StandardInput.Close();
            await server.WaitForExitAsync(limit.Token);
        }

        async Task Check(int id, string tool, string pair, string code)
        {
            await server.StandardInput.WriteLineAsync($$$"""
                {"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{"path":"unused.mm.json","layout":{},"poses":{},"collisionPairs":[{{{pair}}}]}} }
                """);
            var result = await Receive(id);
            Assert.True(result.GetProperty("isError").GetBoolean());
            Assert.Contains(code, result.GetProperty("content")[0].GetProperty("text").GetString());
        }

        async Task<JsonElement> Receive(int id)
        {
            var line = await server.StandardOutput.ReadLineAsync(limit.Token);
            var response = JsonSerializer.Deserialize<JsonElement>(line!);
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            return response.GetProperty("result");
        }
    }

    [Fact]
    public async Task WritesAndReadsExplicitPairsThroughStdio()
    {
        string? cam = Environment.GetEnvironmentVariable("MM_CAM_EXE");
        if (string.IsNullOrEmpty(cam)) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var folder = Directory.CreateTempSubdirectory("mm-pairs-test-");
        try
        {
            const string fixedNode = "/Items/0";
            string fixedId = "ZPart" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fixedNode)).AsSpan(0, 8));
            string path = Path.Combine(folder.FullName, "assembly.mm.json");
            var geometry = Triangle();
            var empty = Triangle(empty: true);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "triangle.osd"), geometry, limit.Token);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "empty.osd"), empty, limit.Token);
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "mm.assembly/1", units = "mm",
                nodes = new[] { "", fixedNode, "/Items/1", "/Items/2" }.Select(id =>
                    new { id, parent = id == "" ? null : "", name = "Part", model = id == "/Items/2" ? "empty.osd" : "triangle.osd" }),
                models = new[] { ("triangle.osd", geometry), ("empty.osd", empty) }.Select(file =>
                    new { path = file.Item1, sha256 = Convert.ToHexStringLower(SHA256.HashData(file.Item2)), ch = "not_requested" }),
                diagnostics = Array.Empty<object>()
            }), limit.Token);
            var layout = JsonSerializer.Deserialize<JsonElement>("""
                {"nodes":[{"id":"Base","parent":null},{"id":"Z","parent":"Base"},
                          {"id":"Y","parent":"Base"},{"id":"X","parent":"Y"}],
                 "bindings":[{"nodeId":"","target":"Base"},{"nodeId":"/Items/0","target":"Z"},
                             {"nodeId":"/Items/1","target":"Z"},{"nodeId":"/Items/2","target":"Y"}]}
                """);
            var poses = JsonSerializer.SerializeToElement(new
            {
                units = "mm",
                placements = new[] { "", fixedNode, "/Items/1", "/Items/2" }.Select(nodeId => new
                {
                    nodeId, matrixRowMajor = new[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }
                })
            });
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new()
            {
                Name = "Milling collision pairs test", Command = "dotnet",
                Arguments = [Environment.GetEnvironmentVariable("MM_TEST_SERVER") ?? typeof(MillingTools).Assembly.Location],
                EnvironmentVariables = new Dictionary<string, string?> { ["TEMP"] = folder.FullName, ["TMP"] = folder.FullName }
            }), cancellationToken: limit.Token);
            var args = new Dictionary<string, object?>
            {
                ["path"] = path, ["layout"] = layout, ["poses"] = poses, ["fixedNodeIds"] = new[] { fixedNode },
                ["allowEmptyAxes"] = new[] { "Y" }
            };
            foreach (var (node, code) in new[] {
                ("AxisY", "COLLISION_NODE_NO_MODEL"), ("AxisX", "COLLISION_NODE_NO_MODEL"),
                ("Z", "COLLISION_NODE_UNKNOWN") })
            {
                args["collisionPairs"] = new[] { new { node1 = "AxisZ", node2 = node } };
                var invalid = await client.CallToolAsync("create_milling_draft", args, cancellationToken: limit.Token);
                Assert.True(invalid.IsError);
                Assert.Contains(code, Assert.Single(invalid.Content.OfType<TextContentBlock>()).Text);
                Assert.Empty(folder.EnumerateDirectories("MM-*"));
            }
            args.Remove("collisionPairs");
            await CheckResult([]);
            args["collisionPairs"] = Array.Empty<string>();
            await CheckResult([]);
            args["collisionPairs"] = new[] { new { node1 = "Schema", node2 = fixedId }, new { node1 = "Schema", node2 = "AxisZ" } };
            await CheckResult([new("Schema", fixedId), new("Schema", "AxisZ")]);

            async Task CheckResult(MillingCollisionPairs.Pair[] pairs)
            {
                var result = await client.CallToolAsync("create_milling_draft", args, cancellationToken: limit.Token);
                var responseText = Assert.Single(result.Content.OfType<TextContentBlock>()).Text;
                Assert.False(result.IsError == true, responseText);
                var response = JsonSerializer.Deserialize<JsonElement>(responseText!);
                var xml = response.GetProperty("xml").GetString()!;
                Assert.Equal(folder.FullName, Directory.GetParent(xml)!.Parent!.Parent!.FullName);
                Assert.True(response.GetProperty("readBack").GetBoolean());
                var document = new XmlDocument { XmlResolver = null };
                var bytes = await File.ReadAllBytesAsync(xml, limit.Token);
                using var stream = new MemoryStream(bytes, writable: false);
                document.Load(stream);
                var root = document.SelectSingleNode("/SCCollection/SCType[@Type='AbstractMachine']")!;
                Assert.Equal("True", root.Attributes!["Enabled"]!.Value);
                var rows = root.SelectNodes("Simulation/CDIgnoreList/SCArray/CollisionPair")!.Cast<XmlNode>();
                Assert.Equal(pairs, rows.Select(row => new MillingCollisionPairs.Pair(
                    row.SelectSingleNode("Node1/NodeID")!.InnerText, row.SelectSingleNode("Node2/NodeID")!.InnerText)));
                Assert.All(rows, row =>
                {
                    Assert.Equal("False", row.SelectSingleNode("Node1/WithChildren")!.InnerText);
                    Assert.Equal("False", row.SelectSingleNode("Node2/WithChildren")!.InnerText);
                });
                if (pairs.Length == 0) Assert.Null(root.SelectSingleNode("Simulation/CDIgnoreList"));
                Assert.Single(document.SelectNodes("/SCCollection/SCType[@ID='SchemeContentHash']")!.Cast<XmlNode>());
                var core = Assembly.LoadFrom(Path.Combine(MachineTools.Root, "MachineMaker_Data", "Managed", "MachineCore.dll"));
                var serializer = core.GetType("Assets.Scripts.Serialization.MachineScheme.MachineSchemeSerializer", true)!;
                Assert.True((bool)serializer.GetMethod("CheckSchemeContentHash")!.Invoke(null, [document])!);
                var inventory = response.GetProperty("inventory").GetProperty("files").EnumerateArray()
                    .Single(row => row.GetProperty("path").GetString() == Path.GetFileName(xml));
                Assert.Equal(bytes.Length, inventory.GetProperty("size").GetInt32());
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), inventory.GetProperty("sha256").GetString());
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static byte[] Triangle(bool empty = false)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("+ The CAM: OpenGL stream file (version 2.00)"u8);
        buffer.Position = 101;
        writer.Write(2);
        writer.Write((byte)6);
        writer.Write(new byte[64]);
        writer.Write((byte)7);
        for (int i = 0; i < 16; i++) writer.Write(i % 5 == 0 ? 1d : 0d);
        writer.Write(new byte[] { 5, 1, 5, 0 });
        if (empty) return buffer.ToArray();
        writer.Write((byte)0);
        writer.Write(4);
        foreach (var (x, y) in new[] { (0f, 0f), (1f, 0f), (0f, 1f) })
        {
            writer.Write((byte)3);
            writer.Write(x);
            writer.Write(y);
            writer.Write(0f);
        }
        writer.Write((byte)1);
        return buffer.ToArray();
    }
}
