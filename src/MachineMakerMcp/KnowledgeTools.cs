using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class KnowledgeTools
{
    private const string SourceCommit = "6c174cd9fd91705df06ff69043a188e9649b1421";
    private static readonly Dictionary<string, string> SourceOverrides = new(StringComparer.Ordinal)
    {
        ["machine.card"] = "36a19da14bf751ecc0e20c254f1b0378b060ada3"
    };
    private static readonly Dictionary<string, JsonElement> Topics = LoadTopics();

    private static Dictionary<string, JsonElement> LoadTopics()
    {
        var assembly = typeof(KnowledgeTools).Assembly;
        var topics = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!name.StartsWith("knowledge.", StringComparison.Ordinal) ||
                !name.EndsWith(".json", StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            var topic = JsonSerializer.Deserialize<JsonElement>(stream);
            var id = topic.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(id) || name != $"knowledge.{id}.json")
                throw new InvalidDataException($"Некорректный ID встроенной темы в {name}.");
            topics.Add(id, topic);
        }
        return topics;
    }

    [McpServerTool(Name = "mm_knowledge_list", ReadOnly = true),
     Description("Встроенные темы справки. Выберите тему по ID, заголовку или точному коду в codes. У тем без диагностики codes пуст.")]
    public static string ListTopics()
    {
        var topics = Topics.Values.Select(topic => new
        {
            id = topic.GetProperty("id"),
            revision = topic.GetProperty("revision"),
            title = topic.GetProperty("title"),
            codes = topic.GetProperty("codes")
        });
        return JsonSerializer.Serialize(new { sourceCommit = SourceCommit, sourceOverrides = SourceOverrides, topics });
    }

    [McpServerTool(Name = "mm_knowledge", ReadOnly = true),
     Description("Прочитать встроенную тему целиком по точному ID из mm_knowledge_list. Сеть не требуется.")]
    public static string GetTopic([Description("ID темы, например osd.no_primitives")] string id)
    {
        if (id is null || !Topics.TryGetValue(id, out var topic))
            throw new McpException($"Неизвестный ID темы {JsonSerializer.Serialize(id)}. Вызовите mm_knowledge_list().");
        return JsonSerializer.Serialize(new { sourceCommit = SourceOverrides.GetValueOrDefault(id, SourceCommit), topic });
    }
}
