using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal static class MillingCollisionPairs
{
    internal const string Description = "Массив точечных исключений [{\"node1\":\"AxisZ\",\"node2\":\"Schema\"}]. " +
        "Указывайте только явно согласованные пары по точным ID двух узлов со своей геометрией OSD. " +
        "Исключаются все контакты этих моделей по всему ходу, без дочерних узлов. См. machine.collision_pairs.";

    internal readonly record struct Pair(string Node1, string Node2);

    internal static bool IsError(string code) => code is
        "COLLISION_PAIRS_FORMAT" or "COLLISION_PAIR_SAME_NODE" or "COLLISION_PAIR_DUPLICATE"
        or "COLLISION_NODE_UNKNOWN" or "COLLISION_NODE_AMBIGUOUS" or "COLLISION_NODE_NO_MODEL"
        or "COLLISION_PAIRS_READBACK_FAILED";

    // The SDK can fail to decode a lone UTF-16 surrogate before the tool receives its JsonElement.
    // Inspect only failed calls and let the SDK handle unrelated exceptions.
    internal static McpMessageHandler HandleInvalidText(McpMessageHandler next) => async (context, token) =>
    {
        try { await next(context, token); }
        catch (InvalidOperationException) when (
            context.JsonRpcMessage is JsonRpcRequest { Method: "tools/call", Params: JsonObject args } request &&
            args["name"]?.GetValue<string>() is "create_milling_draft" or "create_milling_draft_from_assembly" &&
            args["arguments"]?["collisionPairs"] is JsonArray pairs && InvalidTextCode(pairs) is { } code)
        {
            await context.Server.SendMessageAsync(new JsonRpcResponse
            {
                Id = request.Id,
                Result = JsonSerializer.SerializeToNode(new CallToolResult
                {
                    IsError = true, Content = [new TextContentBlock { Text = code }]
                })
            }, token);
        }
    };

    private static string? InvalidTextCode(JsonArray pairs)
    {
        foreach (var pair in pairs.OfType<JsonObject>())
        {
            try
            {
                foreach (var (name, value) in pair)
                {
                    if (name is not ("node1" or "node2") || value?.GetValueKind() != JsonValueKind.String) continue;
                    try { _ = value.GetValue<string>(); }
                    catch (InvalidOperationException) { return "COLLISION_NODE_UNKNOWN"; }
                }
            }
            catch (InvalidOperationException) { return "COLLISION_PAIRS_FORMAT"; }
        }
        return null;
    }

    internal static Pair[] Parse(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Undefined) return [];
        if (input.ValueKind != JsonValueKind.Array) throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
        var result = new List<Pair>();
        var seen = new HashSet<Pair>();
        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
            string? node1 = null, node2 = null;
            foreach (var property in item.EnumerateObject())
            {
                string name;
                try { name = property.Name; }
                catch (InvalidOperationException ex) { throw new InvalidDataException("COLLISION_PAIRS_FORMAT", ex); }
                switch (name)
                {
                    case "node1" when node1 == null: node1 = ReadNodeId(property.Value); break;
                    case "node2" when node2 == null: node2 = ReadNodeId(property.Value); break;
                    default: throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
                }
            }
            if (node1 == null || node2 == null) throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
            if (node1 == node2) throw new InvalidDataException("COLLISION_PAIR_SAME_NODE");
            if (!seen.Add(string.CompareOrdinal(node1, node2) < 0 ? new(node1, node2) : new(node2, node1)))
                throw new InvalidDataException("COLLISION_PAIR_DUPLICATE");
            result.Add(new(node1, node2));
        }
        return result.ToArray();
    }

    private static string ReadNodeId(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
        try
        {
            var id = value.GetString();
            if (string.IsNullOrWhiteSpace(id)) throw new InvalidDataException("COLLISION_PAIRS_FORMAT");
            return XmlConvert.VerifyXmlChars(id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or XmlException)
        {
            throw new InvalidDataException("COLLISION_NODE_UNKNOWN", ex);
        }
    }

    internal static void CheckTargets(XmlNode schema, Pair[] pairs, IEnumerable<string> modelImages)
    {
        var modelPaths = modelImages.Select(name => $"Images/{name}").ToHashSet(StringComparer.Ordinal);
        var ids = schema.SelectNodes(".//SCType[@ID]")!.Cast<XmlElement>()
            .Select(node => (Id: node.GetAttribute("ID"), Node: (XmlNode)node))
            .Append((Id: "Schema", Node: schema)).ToLookup(entry => entry.Id, entry => entry.Node, StringComparer.Ordinal);
        foreach (var id in pairs.SelectMany(pair => new[] { pair.Node1, pair.Node2 }).Distinct(StringComparer.Ordinal))
        {
            var matches = ids[id].ToArray();
            if (matches.Length == 0) throw new InvalidDataException("COLLISION_NODE_UNKNOWN");
            if (matches.Length != 1) throw new InvalidDataException("COLLISION_NODE_AMBIGUOUS");
            var path = matches[0].SelectSingleNode("ImageFile/@DefaultValue")?.Value?.Replace('\\', '/');
            if (path == null || !modelPaths.Contains(path)) throw new InvalidDataException("COLLISION_NODE_NO_MODEL");
        }
    }

    internal static void CheckXml(XmlNode root, Pair[] expected)
    {
        var arrays = root.SelectNodes("Simulation/CDIgnoreList/SCArray")!;
        if (arrays.Count != 1) throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");
        var rows = arrays[0]!.SelectNodes("*")!;
        if (rows.Count != expected.Length) throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");
        for (int i = 0; i < expected.Length; i++)
        {
            var row = rows[i]!;
            if (row.Name != "CollisionPair" || row.SelectNodes("*")!.Count != 2 ||
                !Matches("Node1", expected[i].Node1) || !Matches("Node2", expected[i].Node2))
                throw new InvalidDataException("COLLISION_PAIRS_READBACK_FAILED");

            bool Matches(string name, string id)
            {
                var nodes = row.SelectNodes(name)!;
                return nodes.Count == 1 && nodes[0]!.SelectNodes("*")!.Count == 2 &&
                    nodes[0]!.SelectSingleNode("NodeID")?.InnerText == id &&
                    nodes[0]!.SelectSingleNode("WithChildren")?.InnerText == "False";
            }
        }
    }
}
