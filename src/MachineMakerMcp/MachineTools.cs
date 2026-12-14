using System.Buffers.Binary;
using System.ComponentModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class MachineTools
{
    public static string Version => typeof(MachineTools).Assembly.GetName().Version!.ToString(3);
    internal static readonly string Root = Environment.GetEnvironmentVariable("MM19_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Sprut Technology", "SprutCAM", "Version 19", "MachineMaker");
    static readonly string Managed = Path.Combine(Root, "MachineMaker_Data", "Managed");
    static readonly string[] Libraries = ["MachineCore.Math.dll", "Newtonsoft.Json.dll", "MachineCore.dll"];
    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly Lazy<MethodInfo> Reader = new(() =>
    {
        foreach (var lib in Libraries)
            Assembly.LoadFrom(Path.Combine(Managed, lib));
        var type = Assembly.LoadFrom(Path.Combine(Managed, "MachineCore.dll"))
            .GetType("Assets.Scripts.Model.OSD.OSDReader", throwOnError: true)!;
        return type.GetMethod("Read", [typeof(byte[]), typeof(CancellationToken)]) ??
            throw new MissingMethodException("MachineCore OSDReader.Read");
    });

    [McpServerTool(Name = "machine_status", ReadOnly = true),
     Description("Проверить версию MCP и наличие библиотек MachineMaker 19 без запуска графического интерфейса.")]
    public static string Status() => JsonSerializer.Serialize(new
    {
        version = Version, installation = Root,
        readerAvailable = Libraries.All(name => File.Exists(Path.Combine(Managed, name))),
        osdMaker = File.Exists(Path.Combine(Root, "OSDMaker", "bin", "OSDMaker.dll")),
        chMaker = File.Exists(Path.Combine(Root, "CHMaker", "CHMaker.dll"))
    });

    [McpServerTool(Name = "inspect_osd", ReadOnly = true),
     Description("Прочитать локальную геометрию OSD v2 через MachineCore 19. Возвращает статистику сетки и матрицу по строкам. Для потока только с метаданными сообщает OSD_NO_PRIMITIVES. Справка в mm_knowledge по ID osd.no_primitives.")]
    public static async Task<string> Inspect(
        [Description("Полный локальный путь к существующему файлу .osd")] string path,
        CancellationToken cancellationToken)
        => await ReadOsd(path, null, cancellationToken);

    [McpServerTool(Name = "inspect_osd_lines", ReadOnly = true),
     Description("Проверить линейные блоки OSD v2 без MachineCore. Считает отрезки, пустые блоки, непарные вершины и записи SnapLine. Границы по всем вершинам линий до применения Matrix. Единицы и видимость не определяются.")]
    public static async Task<string> InspectOsdLines(
        [Description("Полный локальный путь к существующему файлу .osd")] string path,
        CancellationToken cancellationToken)
    {
        try
        {
            return await WithOsd(path, cancellationToken, bytes =>
            {
                var lines = new OsdLines();
                bool metadataOnly = IsMetadataOnly(bytes, lines, cancellationToken);
                return Task.FromResult(lines.Report(metadataOnly));
            });
        }
        catch (InvalidDataException) { throw new McpException("OSD_INVALID"); }
    }

    private static async Task<string> WithOsd(string path, CancellationToken cancellationToken,
        Func<byte[], Task<string>> inspect)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".osd", StringComparison.OrdinalIgnoreCase)
            || Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Нужен абсолютный локальный путь к .osd");
        await Gate.WaitAsync(cancellationToken);
        try
        {
            await using var file = File.OpenRead(path);
            if (file.Length is < 105 or > 32 * 1024 * 1024)
                throw new InvalidDataException("Допустимый размер OSD от 105 байт до 32 МиБ.");
            var bytes = new byte[(int)file.Length];
            await file.ReadExactlyAsync(bytes, cancellationToken);
            return await inspect(bytes);
        }
        finally { Gate.Release(); }
    }

    internal static Task<string> ReadOsd(string path, string? expectedHash, CancellationToken cancellationToken,
        Action<ReadOnlySpan<byte>>? verify = null, bool verifyMetadata = false)
        => WithOsd(path, cancellationToken, bytes =>
            ReadOsdBytes(bytes, expectedHash, cancellationToken, verify, verifyMetadata));

    // Called under WithOsd's gate, or in the single-job worker on its bounded output snapshot.
    internal static async Task<string> ReadOsdBytes(byte[] bytes, string? expectedHash,
        CancellationToken cancellationToken, Action<ReadOnlySpan<byte>>? verify = null, bool verifyMetadata = false)
    {
        if (expectedHash != null && Convert.ToHexStringLower(SHA256.HashData(bytes)) != expectedHash)
            throw new McpException("OSD_DIGEST_MISMATCH");
        if (IsMetadataOnly(bytes))
        {
            if (verifyMetadata) verify?.Invoke(bytes);
            throw new McpException("OSD_NO_PRIMITIVES: поток OSD содержит только метаданные без геометрии.");
        }
        verify?.Invoke(bytes);
        var task = (Task)Reader.Value.Invoke(null, [bytes, cancellationToken])!;
        await task.ConfigureAwait(false);
        dynamic mesh = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var matrix = new double[16];
        for (int i = 0; i < 16; i++) matrix[i] = mesh.Matrix[i / 4, i % 4];
        return JsonSerializer.Serialize(new
        {
            version = (int)mesh.OGLVersion, vertices = (int)mesh.Vertices.Count,
            normals = (int)mesh.Normals.Count, groups = (int)mesh.GroupedIndicesByColor.Count,
            lines = (int)mesh.Lines.Count, snaps = (int)mesh.SnapObjects.Count,
            matrixRowMajor = matrix
        });
    }

    internal static int NextRecord(ReadOnlySpan<byte> data, int offset)
    {
        ReadOnlySpan<int> sizes = [4, 0, 12, 12, 12, 1, 64, 128, 48, 72, 104];
        int op = data[offset];
        if (op >= sizes.Length || data.Length - offset - 1 < sizes[op])
            throw new InvalidDataException($"Некорректная запись OSD по смещению {offset}.");
        return offset + 1 + sizes[op];
    }

    // Validate record boundaries before handing the stream to the native-format reader.
    internal static bool IsMetadataOnly(ReadOnlySpan<byte> data, OsdLines? lines = null, CancellationToken token = default)
    {
        if (data[..100].IndexOf("OpenGL stream file (version 2.00)"u8) < 0 ||
            (lines != null && BinaryPrimitives.ReadInt32LittleEndian(data[101..]) != 2))
            throw new InvalidDataException("Поддерживается OSD версии 2.");
        int mode = 0, vertices = 0, primitives = 0;
        bool metadataOnly = data.Length > 105;
        for (int i = 105; i < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int end = NextRecord(data, i);
            int op = data[i++];
            // Box, Matrix and ShadeWireMode can occur without a mesh (Mira2).
            if (op is not (5 or 6 or 7)) metadataOnly = false;
            if (op == 0)
            {
                int next = BinaryPrimitives.ReadInt32LittleEndian(data[i..]);
                if (mode != 0 || next is < 1 or > 6 || ++primitives > 250_000)
                    throw new InvalidDataException("Недопустимый примитив OSD.");
                mode = next;
                vertices = 0;
            }
            if (op == 3)
            {
                lines?.AddVertex(mode, vertices, data[i..end]);
                if (mode != 0) vertices++;
            }
            if (op == 9) lines?.AddSnapLine();
            if (op == 1)
            {
                if (mode == 0 || (mode >= 4 && vertices < 3) || (mode == 4 && vertices % 3 != 0))
                    throw new InvalidDataException("Недопустимое окончание примитива.");
                lines?.EndBlock(mode, vertices);
                mode = 0;
            }
            i = end;
        }
        // Only report an empty stream after validating every record boundary.
        if (metadataOnly && BinaryPrimitives.ReadInt32LittleEndian(data[101..]) == 2)
            return true;
        if (mode != 0 || primitives == 0) throw new InvalidDataException("Нет завершённой сетки OSD.");
        return false;
    }

    [McpServerTool(Name = "compare_osd_placement", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Сравнить два OSD 2.00 до и после обмена с SolidCraft. Проверить SHA-256, " +
        "начальную Matrix, поток после Matrix, число привязок Snap и границы поверхности с учётом Matrix. " +
        "Схема станка не применяется. Совпадение границ не гарантирует совпадения формы.")]
    public static async Task<string> CompareOsdPlacement(
        [Description("Локальный путь к исходному OSD")] string beforePath,
        [Description("SHA-256 всех исходных байтов, 64 строчные шестнадцатеричные цифры")] string beforeSha256,
        [Description("Локальный путь к результату обмена")] string afterPath,
        [Description("SHA-256 всех байтов результата, 64 строчные шестнадцатеричные цифры")] string afterSha256,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var before = await Snapshot(beforePath, beforeSha256);
            var after = await Snapshot(afterPath, afterSha256);
            return OsdExchange.Compare(before, after, cancellationToken);
        }
        catch (InvalidDataException) { throw new McpException("OSD_INVALID"); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { throw new McpException("OSD_NOT_FOUND"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { throw new McpException("OSD_READ_FAILED"); }
        finally { Gate.Release(); }

        async Task<byte[]> Snapshot(string path, string digest)
        {
            if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower))
                throw new McpException("OSD_DIGEST_FORMAT");
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".osd", StringComparison.OrdinalIgnoreCase))
                throw new McpException("OSD_PATH");
            var local = LocalSnapshot.LocalPath(path, "OSD_PATH");
            var data = await LocalSnapshot.Read(local, "OSD", cancellationToken, 32 * 1024 * 1024);
            if (Convert.ToHexStringLower(SHA256.HashData(data)) != digest)
                throw new McpException("OSD_DIGEST_MISMATCH");
            return data;
        }
    }
}
