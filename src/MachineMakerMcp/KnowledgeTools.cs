using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class KnowledgeTools
{
    // Only the pinned revision in knowledge/NOTICE.md is approved for inclusion.
    private const string SourceCommit = "81535d455b20fa839ee65c6b85d9294a1b62b366";
    private static readonly JsonElement Topic = LoadTopic();

    private static JsonElement LoadTopic()
    {
        using var stream = typeof(KnowledgeTools).Assembly
            .GetManifestResourceStream("knowledge.osd.no_primitives.json")
            ?? throw new InvalidOperationException("Отсутствует встроенная тема osd.no_primitives.");
        return JsonSerializer.Deserialize<JsonElement>(stream);
    }

    [McpServerTool(Name = "mm_knowledge_list", ReadOnly = true),
     Description("Список встроенных тем. Ищите точное совпадение кода диагностики в codes.")]
    public static string ListTopics()
    {
        var entry = new
        {
            id = Topic.GetProperty("id"),
            revision = Topic.GetProperty("revision"),
            title = Topic.GetProperty("title"),
            codes = Topic.GetProperty("codes")
        };
        return JsonSerializer.Serialize(new { sourceCommit = SourceCommit, topics = new[] { entry } });
    }

    [McpServerTool(Name = "mm_knowledge", ReadOnly = true),
     Description("Прочитать встроенную тему целиком по точному ID из mm_knowledge_list. Сеть не требуется.")]
    public static string GetTopic([Description("ID темы, например osd.no_primitives")] string id)
    {
        if (!string.Equals(id, Topic.GetProperty("id").GetString(), StringComparison.Ordinal))
            throw new McpException($"Неизвестный ID темы {JsonSerializer.Serialize(id)}. Вызовите mm_knowledge_list().");
        return JsonSerializer.Serialize(new { sourceCommit = SourceCommit, topic = Topic });
    }
}
