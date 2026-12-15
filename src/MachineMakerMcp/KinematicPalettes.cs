using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

internal static class KinematicPalettes
{
    private const string Error = "KINEMATIC_VISUAL_PALETTE";
    private const int MaxBytes = 256 * 1024;
    private const int MaxEntries = 128;

    internal enum Mode { Robot, Milling, Swiss, LatheMilling }

    internal sealed record Palette(string Name, Mode AssemblyMode, float[] First, float[] Last, float[] Default,
        float[][] Positions, float[][] LinearAxes, float[] Enclosure, float[][] AdditionalAxes)
    {
        internal float[] RobotLink(int index) => index == Positions.Length - 1 ? Last :
            index < Positions.Length - 1 ? Positions[index] : Default;
    }

    internal static Palette[] Load()
    {
        try
        {
            string path = LocalSnapshot.LocalPath(Path.Combine(MachineTools.Root, "MachineMaker_Data", "Skins.settings"), Error + "_PATH");
            using var stream = File.OpenRead(path);
            if ((File.GetAttributes(stream.SafeFileHandle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new McpException(Error + "_PATH");
            if (stream.Length is < 1 or > MaxBytes) throw new McpException(Error + "_FORMAT");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new McpException(Error + "_READ_FAILED");
            return Parse(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new McpException(Error + "_NOT_FOUND");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new McpException(Error + "_READ_FAILED");
        }
    }

    internal static Palette[] Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxBytes) throw new McpException(Error + "_FORMAT");
        if (bytes.Span.StartsWith("\ufeff"u8)) bytes = bytes[3..];
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 12
            });
            var skins = Fields(document.RootElement).GetValueOrDefault("Skins");
            if (skins.ValueKind != JsonValueKind.Array || skins.GetArrayLength() > MaxEntries) throw Invalid();
            var names = new HashSet<(Mode, string)>();
            return skins.EnumerateArray().Select(entry =>
            {
                var fields = Fields(entry);
                var nameField = fields.GetValueOrDefault("Name");
                if (nameField.ValueKind != JsonValueKind.String || nameField.GetString() is not { Length: > 0 and <= 96 } name ||
                    string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) throw Invalid();
                var modeField = fields.GetValueOrDefault("SupportedInAssemblyMode");
                var mode = Mode.Robot;
                if (modeField.ValueKind != JsonValueKind.Undefined)
                {
                    if (modeField.ValueKind != JsonValueKind.Number || !modeField.TryGetInt32(out int number) ||
                        !Enum.IsDefined((Mode)number)) throw Invalid();
                    mode = (Mode)number;
                }
                if (!names.Add((mode, name))) throw Invalid();
                float[] Color(string field) => ParseColor(fields.GetValueOrDefault(field));
                float[][] Colors(string field)
                {
                    var value = fields.GetValueOrDefault(field);
                    if (value.ValueKind == JsonValueKind.Undefined) return [];
                    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxEntries) throw Invalid();
                    return value.EnumerateArray().Select(ParseColor).ToArray();
                }
                return new Palette(name, mode, Color("FirstNodeColorStr"), Color("LastNodeColorStr"), Color("DefaultColorStr"),
                    Colors("ColorsStr"), [Color("AxisXColorStr"), Color("AxisYColorStr"), Color("AxisZColorStr")],
                    Color("EnclosureColorStr"), Colors("AdditionalAxesColors"));
            }).ToArray();
        }
        catch (JsonException)
        {
            throw Invalid();
        }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Invalid();
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in item.EnumerateObject())
            if (!result.TryAdd(value.Name, value.Value)) throw Invalid();
        return result;
    }

    private static float[] ParseColor(JsonElement field)
    {
        if (field.ValueKind == JsonValueKind.Undefined || field.ValueKind == JsonValueKind.String && field.GetString() == "")
            return [1, 1, 1];
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } text || text.Length is not (3 or 6))
            throw Invalid();
        var result = new float[3];
        int width = text.Length / result.Length;
        for (int i = 0; i < result.Length; i++)
        {
            if (!byte.TryParse(text.AsSpan(i * width, width), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte component))
                throw Invalid();
            result[i] = (width == 1 ? component * 17 : component) / 255f;
        }
        return result;
    }

    private static McpException Invalid() => new(Error + "_FORMAT");
}

public static partial class OsdTools
{
    [McpServerTool(Name = "list_visual_palettes", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Прочитать названия палитр MachineMaker 19 из локальных настроек оформления. Используйте имя в visual.palette.")]
    public static string ListVisualPalettes() => JsonSerializer.Serialize(new
    {
        palettes = KinematicPalettes.Load().Select(palette => new
        {
            name = palette.Name, group = palette.AssemblyMode.ToString(),
            canApply = palette.AssemblyMode != KinematicPalettes.Mode.Swiss
        }).ToArray()
    });
}
