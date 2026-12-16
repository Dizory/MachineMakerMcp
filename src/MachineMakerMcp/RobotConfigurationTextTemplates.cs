using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Server;
using Flips = MachineMakerMcp.RobotControllerConfigurationCodec.Flips;

namespace MachineMakerMcp;

public static partial class RobotConfigurationTemplates
{
    private const int TextLimit = 1024 * 1024;
    private const int TextMatchLimit = 100_000;
    private const int TextComparisonLimit = 16 * TextLimit;
    private const int TextTokenLimit = 128;

    [McpServerTool(Name = "map_robot_controller_configuration_text", ReadOnly = true, Idempotent = true),
     Description("Читать и строить текст конфигурации контроллера по точным литералам и именованным строковым полям. " +
        "Проверяет однозначность ветви и границ полей.")]
    public static string MapRobotControllerConfigurationText(
        [Description("Имя модели и варианта контроллера.")] string controller,
        [Description("Массив {flips,template}. template содержит строки-литералы и объекты {$field,width?}.")] JsonElement branches,
        [Description("Точный исходный текст для чтения.")] string? configuration = null,
        [Description("Явные flipA1, flipA3, flipA5 для записи.")] JsonElement? flips = null,
        [Description("Строковые значения всех полей при записи.")] JsonElement? fields = null)
    {
        if (string.IsNullOrWhiteSpace(controller) || branches.ValueKind != JsonValueKind.Array ||
            branches.GetArrayLength() is < 1 or > 8 || (configuration != null) == flips.HasValue ||
            (configuration != null && fields.HasValue))
            throw Error("expected a controller, one to eight branches, and either text or flips with any required fields");

        var profiles = new Dictionary<Flips, TextToken[]>();
        foreach (var row in branches.EnumerateArray())
        {
            var members = KinematicTree.Fields(row, "branches[]", "flips", "template");
            var branch = ReadFlips(members["flips"]);
            if (!profiles.TryAdd(branch, ParseTextTemplate(members["template"])))
                throw Error("branch flip tuples must be unique");
        }

        Flips? requested = null;
        Dictionary<string, string>? supplied = null;
        if (configuration == null)
        {
            requested = ReadFlips(flips!.Value);
            if (!profiles.TryGetValue(requested, out TextToken[]? tokens))
                throw Error("flip tuple is absent from the controller templates");
            supplied = ReadTextFields(fields);
            var expected = tokens.Where(token => token.Field != null).Select(token => token.Field!);
            if (!supplied.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
                throw Error("fields must contain exactly the placeholders of the selected branch");

            var rendered = new StringBuilder();
            foreach (TextToken token in tokens)
            {
                string text = token.Field == null ? token.Literal! : supplied[token.Field];
                if (token.Width is int width && text.Length != width)
                    throw Error("incorrect fixed width for field " + token.Field);
                if (text.Length > TextLimit - rendered.Length)
                    throw Error("rendered text exceeds the character limit");
                rendered.Append(text);
            }
            configuration = rendered.ToString();
        }

        if (configuration.Length > TextLimit) throw Error("configuration text exceeds the character limit");
        var (matched, values) = MatchText(profiles, configuration);
        if (requested != null && (requested != matched ||
            supplied!.Any(field => !values.TryGetValue(field.Key, out string? value) || value != field.Value)))
            throw Error("encoded text does not round-trip to the selected branch and fields");
        return JsonSerializer.Serialize(new
        {
            schema = "mm.controller-configuration-text/1", controller,
            configuration, flips = matched, fields = values
        }, JsonSerializerOptions.Web);
    }

    private static TextToken[] ParseTextTemplate(JsonElement template)
    {
        if (template.ValueKind != JsonValueKind.Array || template.GetArrayLength() is < 1 or > TextTokenLimit)
            throw Error("expected a text template with one to 128 tokens");
        var tokens = new List<TextToken>();
        int literalLength = 0;
        foreach (JsonElement element in template.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                string literal = element.GetString()!;
                if (literal.Length == 0) throw Error("literal tokens must be nonempty");
                literalLength += literal.Length;
                if (literalLength > TextLimit) throw Error("template literals exceed the character limit");
                tokens.Add(new TextToken(literal, null, null));
                continue;
            }

            var members = KinematicTree.Fields(element, "template[]", "$field", "width");
            if (members["$field"].ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(members["$field"].GetString()))
                throw Error("expected a nonempty string for $field");
            int? width = null;
            JsonElement value = members["width"];
            if (value.ValueKind != JsonValueKind.Undefined)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int length) ||
                    length is < 0 or > TextLimit)
                    throw Error("width must be a nonnegative integer within the character limit");
                width = length;
            }
            tokens.Add(new TextToken(null, members["$field"].GetString()!, width));
        }
        return [.. tokens];
    }

    private static Dictionary<string, string> ReadTextFields(JsonElement? fields)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fields == null) return result;
        if (fields.Value.ValueKind != JsonValueKind.Object) throw Error("fields must be an object");
        foreach (JsonProperty field in fields.Value.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.String || !result.TryAdd(field.Name, field.Value.GetString()!))
                throw Error("fields must contain unique string values");
        }
        return result;
    }

    private static (Flips Branch, Dictionary<string, string> Fields) MatchText(
        Dictionary<Flips, TextToken[]> profiles, string text)
    {
        int budget = TextMatchLimit;
        int comparisons = TextComparisonLimit;
        Flips? matched = null;
        Dictionary<string, string>? values = null;
        var captures = new Dictionary<string, (int Start, int Length)>(StringComparer.Ordinal);
        foreach (var (branch, tokens) in profiles)
        {
            var minimumSuffixLength = new int[tokens.Length + 1];
            for (int i = tokens.Length - 1; i >= 0; i--)
            {
                TextToken token = tokens[i];
                minimumSuffixLength[i] = minimumSuffixLength[i + 1] + (token.Literal?.Length ?? token.Width ?? 0);
            }
            Search(branch, tokens, minimumSuffixLength, 0, 0);
        }
        return matched == null ? throw Error("text matches no branch template") : (matched, values!);

        void Search(Flips branch, TextToken[] tokens, int[] minimumSuffixLength, int index, int start)
        {
            if (--budget < 0) throw Error("text matching search limit exceeded; use fixed widths or more specific literals");
            if (text.Length - start < minimumSuffixLength[index]) return;
            if (index == tokens.Length)
            {
                if (start != text.Length) return;
                if (matched != null)
                    throw Error(matched == branch
                        ? "text has more than one field decomposition"
                        : "text matches more than one branch template");
                matched = branch;
                values = captures.ToDictionary(field => field.Key,
                    field => text.Substring(field.Value.Start, field.Value.Length), StringComparer.Ordinal);
                return;
            }

            TextToken token = tokens[index];
            if (token.Literal is string literal)
            {
                if (At(start, literal))
                    Search(branch, tokens, minimumSuffixLength, index + 1, start + literal.Length);
                return;
            }

            string name = token.Field!;
            if (captures.TryGetValue(name, out var previous))
            {
                if ((token.Width == null || token.Width == previous.Length) &&
                    At(start, text.AsSpan(previous.Start, previous.Length)))
                    Search(branch, tokens, minimumSuffixLength, index + 1, start + previous.Length);
                return;
            }

            int maxLength = text.Length - start - minimumSuffixLength[index + 1];
            if (token.Width.HasValue || index + 1 == tokens.Length)
            {
                int length = token.Width ?? (text.Length - start);
                if (length <= maxLength) Capture(length);
                return;
            }

            // A following literal restricts the possible boundaries without excluding occurrences inside field text.
            if (tokens[index + 1].Literal is string delimiter)
            {
                int limit = start + maxLength + delimiter.Length;
                int cursor = start;
                while (cursor <= start + maxLength)
                {
                    int offset = text.AsSpan(cursor, limit - cursor).IndexOf(delimiter, StringComparison.Ordinal);
                    SpendComparisons(offset < 0 ? limit - cursor : offset + delimiter.Length);
                    if (offset < 0) break;
                    int end = cursor + offset;
                    Capture(end - start);
                    cursor = end + 1;
                }
            }
            else
            {
                for (int length = 0; length <= maxLength; length++) Capture(length);
            }

            void Capture(int length)
            {
                if (--budget < 0)
                    throw Error("text matching search limit exceeded; use fixed widths or more specific literals");
                int end = start + length;
                if (end > 0 && end < text.Length && char.IsHighSurrogate(text[end - 1]) &&
                    char.IsLowSurrogate(text[end])) return;
                captures.Add(name, (start, length));
                Search(branch, tokens, minimumSuffixLength, index + 1, end);
                captures.Remove(name);
            }
        }

        bool At(int start, ReadOnlySpan<char> expected)
        {
            SpendComparisons(expected.Length);
            return text.AsSpan(start).StartsWith(expected, StringComparison.Ordinal);
        }

        void SpendComparisons(int count)
        {
            comparisons -= count;
            if (comparisons < 0)
                throw Error("text matching search limit exceeded; use fixed widths or more specific literals");
        }
    }

    private readonly record struct TextToken(string? Literal, string? Field, int? Width);
}
