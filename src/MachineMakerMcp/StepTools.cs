using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

[McpServerToolType]
public static class StepTools
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly StepSession Session = new();
    private const string Manifest = StepSession.Manifest;
    private const int InspectionLimit = StepWorker.GeneralSourceLimit;

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task<byte[]> ReadSource(string path, int limit, CancellationToken token)
    {
        if (string.IsNullOrEmpty(path) || !(path.EndsWith(".step", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".stp", StringComparison.OrdinalIgnoreCase)))
            throw new McpException("STEP_PATH");
        string local;
        try { local = LocalSnapshot.LocalPath(path, "STEP_PATH"); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { throw new McpException("STEP_NOT_FOUND"); }
        return await LocalSnapshot.Read(local, "STEP", token, limit);
    }

    [McpServerTool(Name = "inspect_step_source", ReadOnly = true, Destructive = false),
     Description("Прочитать локальный STEP до 512 МиБ без конвертера. Возвращает SHA-256 всех байтов, размер, " +
        "структурные признаки Part 21. osdConversionTool относится к своим STEP, importSupported только к контрольному import_step_assembly. " +
        "Счётчики записей не определяют число деталей. Единицы неизвестны. Геометрия не проверяется.")]
    public static async Task<string> InspectStepSource(
        [Description("Абсолютный локальный путь к .step или .stp")] string path,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            byte[] data = await ReadSource(path, InspectionLimit, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string sourceSha256 = Digest(data);
            string? profile = StepWorker.Profile(sourceSha256, data.Length);
            var part21 = StepPart21.Inspect(data, cancellationToken);
            return JsonSerializer.Serialize(new
            {
                schema = "mm.step-source/1", sourceSha256, size = data.Length, profile,
                osdConversionTool = part21.EntityRecords > 0 ? "convert_step_to_osd" : null,
                importSupported = profile != null,
                importBlocker = data.Length > StepWorker.SourceLimit ? "STEP_TOO_LARGE" :
                    profile == null ? "STEP_FIXTURE_REQUIRED" : null,
                units = "unknown", converterRun = false, part21
            }, JsonSerializerOptions.Web);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        { throw new McpException("STEP_READ_FAILED"); }
        finally { Gate.Release(); }
    }

    [McpServerTool(Name = "inspect_step_structure", ReadOnly = true, Destructive = false),
     Description("Развернуть дерево вхождений STEP по прямым связям NEXT_ASSEMBLY_USAGE_OCCURRENCE. " +
        "Передайте SHA-256 из inspect_step_source. Возвращает числовые пути от корня в порядке записей. " +
        "Без конвертера. Геометрия, единицы, позы и соответствие OSD не проверяются.")]
    public static Task<string> InspectStepStructure(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.Structure, cancellationToken);

    [McpServerTool(Name = "inspect_step_placements", ReadOnly = true, Destructive = false),
     Description("Прочитать размещения STEP без конвертера. Для поддерживаемых связей и единиц СИ выдаёт " +
        "матрицы из локальных координат в систему корня в мм. Укажите SHA-256 из inspect_step_source. " +
        "Геометрия и соответствие OSD не проверяются. Не применяйте эти матрицы повторно к экспорту OSD.")]
    public static Task<string> InspectStepPlacements(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.Placements, cancellationToken);

    [McpServerTool(Name = "inspect_step_facets", ReadOnly = true, Destructive = false),
     Description("Получить треугольники из треугольных и выпуклых плоских четырёхугольных граней FACETED_BREP " +
        "в конечных вхождениях поддерживаемой STEP-сборки " +
        "без конвертера. Возвращает вершины в системе корня в мм. Укажите SHA-256 из inspect_step_source. " +
        "Масштаб и поза уже учтены. Топология тела и соответствие OSD не проверяются.")]
    public static Task<string> InspectStepFacets(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.Facets, cancellationToken);

    [McpServerTool(Name = "inspect_step_facet_metrics", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Измерить каждое вхождение FACETED_BREP в корне сборки STEP без записи OSD. " +
        "Габариты в мм, площадь в мм², рёбра исходных контуров по ID точек. Ориентированный объём в мм³ " +
        "доступен только при согласованных парах рёбер. Замкнутость тела не подтверждается.")]
    public static Task<string> InspectStepFacetMetrics(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.FacetMetrics, cancellationToken);

    [McpServerTool(Name = "create_step_facet_images", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать временные OSD из треугольников и выпуклых плоских четырёхугольников STEP без нативного конвертера. " +
        "Передайте SHA-256 из inspect_step_source. Один файл на конечное вхождение, до 256 файлов. " +
        "Вершины уже в мм в системе корня, Matrix единичная. Скопируйте нужные файлы до конца сеанса. " +
        "Топология и пригодность для симуляции не проверены.")]
    public static Task<string> CreateStepFacetImages(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.FacetImages, cancellationToken);

    [McpServerTool(Name = "create_step_facet_package", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Подготовить временные OSD и mm.assembly/1 из треугольников и выпуклых плоских четырёхугольников STEP без конвертера. " +
        "Укажите SHA-256 из inspect_step_source. Вершины уже в мм в системе сборки. " +
        "Для проверки компоновки передайте manifestPath, layout.manifestSha256 и привязки по nodeId. " +
        "Скопируйте нужные файлы до конца сеанса. Топология тела и движения не проверяются.")]
    public static Task<string> CreateStepFacetPackage(
        [Description("Абсолютный локальный путь к .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ProcessAssembly(path, sourceSha256, Operation.FacetPackage, cancellationToken);

    private enum Operation { Structure, Placements, Facets, FacetMetrics, FacetImages, FacetPackage }

    private static Task<string> ProcessAssembly(string path, string sourceSha256, Operation operation,
        CancellationToken cancellationToken) =>
        WithCheckedSource(path, sourceSha256, cancellationToken, async input =>
        {
            if (operation == Operation.Structure)
                return StepPart21.Parse(input, cancellationToken).Serialize(sourceSha256, cancellationToken);
            if (operation == Operation.Placements)
            {
                var model = new StepPlacements();
                var tree = StepPart21.Parse(input, cancellationToken, model).Expand(cancellationToken);
                return model.Resolve(tree, cancellationToken).Serialize(sourceSha256);
            }
            var geometry = StepPart21.ReadFacets(input, cancellationToken);
            if (operation == Operation.Facets) return geometry.Serialize(sourceSha256);
            if (operation == Operation.FacetMetrics)
                return JsonSerializer.Serialize(new
                {
                    schema = "mm.step-facet-metrics/1",
                    sourceSha256,
                    units = "mm",
                    geometry.SourceToMm,
                    frame = "assembly-root",
                    converterRun = false,
                    topologyChecked = false,
                    geometry.TriangleCount,
                    parts = geometry.Parts.Select(part => StepFacetMetrics.Measure(part, cancellationToken)).ToArray()
                }, JsonSerializerOptions.Web);
            return await Session.CreateFacetImages(geometry, sourceSha256, cancellationToken,
                includeManifest: operation == Operation.FacetPackage);
        });

    private static async Task<string> WithCheckedSource(string path, string sourceSha256,
        CancellationToken cancellationToken, Func<byte[], Task<string>> process)
    {
        ValidateDigest(sourceSha256, cancellationToken);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var input = await ReadSource(path, InspectionLimit, cancellationToken);
            if (Digest(input) != sourceSha256) throw new McpException("STEP_DIGEST_MISMATCH");
            return await process(input);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        { throw new McpException("STEP_READ_FAILED"); }
        finally { Gate.Release(); }
    }

    private static void ValidateDigest(string sourceSha256, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceSha256 is not { Length: 64 } || !sourceSha256.All(char.IsAsciiHexDigitLower))
            throw new McpException("STEP_DIGEST_FORMAT");
    }

    [McpServerTool(Name = "convert_step_to_osd", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Преобразовать STEP в OSD внутри MCP. Для FACETED_BREP есть встроенный разбор плоских граней, для других поддерживаемых BREP нужен комплектный модуль геометрии. " +
        "Передайте SHA-256 из inspect_step_source. Создаёт отдельный каталог с манифестом и до 4096 OSD. " +
        "Проверьте complete, масштаб и локальные координаты. Для create_kinematic_draft используйте models[].image. " +
        "Оси и связи задаются отдельно. SprutCAM не запускается.")]
    public static Task<string> ConvertStepToOsd(
        [Description("Абсолютный локальный путь к доверенному .step или .stp")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default,
        [Description("Сохранить отдельные тела BREP в одном вхождении как разные OSD, не разделяя оболочки одного тела.")] bool splitBodies = false) =>
        ImportSource(path, sourceSha256, true, cancellationToken, splitBodies);

    [McpServerTool(Name = "import_step_assembly", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Автономный импорт контрольных STEP, поддержанных встроенным разбором граней. " +
        "Поддерживаются Pair, Twin CD и Twin DC в мм, см и м. Манифест и OSD временные до конца сеанса. " +
        "Единицы неизвестны. Для проверки " +
        "передайте manifestPath и layout.manifestSha256 в inspect_machine_layout.")]
    public static Task<string> ImportStepAssembly(
        [Description("Абсолютный локальный путь к контрольному .step или .stp")] string path,
        [Description("SHA-256 всех байтов STEP, 64 строчные шестнадцатеричные цифры")] string sourceSha256,
        CancellationToken cancellationToken = default) =>
        ImportSource(path, sourceSha256, false, cancellationToken);

    private static async Task<string> ImportSource(string path, string sourceSha256, bool general,
        CancellationToken cancellationToken, bool splitBodies = false)
    {
        ValidateDigest(sourceSha256, cancellationToken);
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var input = await ReadSource(path, general ? InspectionLimit : StepWorker.SourceLimit, cancellationToken);
            if (Digest(input) != sourceSha256) throw new McpException("STEP_DIGEST_MISMATCH");
            if (general)
            {
                if (StepPart21.Inspect(input, cancellationToken).EntityRecords == 0)
                    throw new McpException("STEP_STRUCTURE_FORMAT");
            }
            else if (!StepWorker.Supports(sourceSha256, input.Length)) throw new McpException("STEP_FIXTURE_REQUIRED");
            return await Import(input, sourceSha256, "builtin", general, cancellationToken, splitBodies);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidDataException or JsonException or ArgumentException)
        { throw new McpException("STEP_IMPORT_FAILED"); }
        finally { Gate.Release(); }
    }


    private static async Task ConvertInChild(string job, string scratch, string version, string digest, bool general,
                                             CancellationToken token, bool splitBodies)
    {
        var host = Environment.ProcessPath;
        var assembly = typeof(StepTools).Assembly.Location;
        if (host == null || !Path.IsPathFullyQualified(host) ||
            !Path.GetFileName(host).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(assembly) || !File.Exists(assembly))
            throw new McpException("STEP_HOST_REQUIRED");
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = job, RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true, ArgumentList = { assembly,
                splitBodies ? "--step-bodies-worker" : general ? "--step-osd-worker" : "--step-worker", version, digest }
        };
        foreach (string key in new[] { "TEMP", "TMP", "TMPDIR" }) start.Environment[key] = scratch;
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new McpException("STEP_WORKER_FAILED");
        try
        {
            child.StandardInput.Close();
            var output = child.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            var errors = child.StandardError.ReadToEndAsync(token);
            await child.WaitForExitAsync(token);
            await Task.WhenAll(output, errors);
            if (child.ExitCode == 2)
            {
                string reason = (await errors).Trim();
                throw new McpException(reason.StartsWith("STEP_", StringComparison.Ordinal) && reason.Length <= 65
                    ? reason : "STEP_STANDALONE_UNSUPPORTED");
            }
            if (child.ExitCode != 0) throw new McpException("STEP_WORKER_FAILED");
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (child.HasExited) { }
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> Import(byte[] input, string digest, string version, bool general,
        CancellationToken caller, bool splitBodies)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
        timeout.CancelAfter(TimeSpan.FromSeconds(general ? 900 : 60));
        var token = timeout.Token;
        DirectoryInfo? stage = Directory.CreateTempSubdirectory("MachineMakerStepJob-");
        DirectoryInfo? result = null;
        try
        {
            string job = stage.CreateSubdirectory("job").FullName;
            string scratch = stage.CreateSubdirectory("scratch").FullName;
            string source = Path.Combine(job, "pair.step");
            string export = Path.Combine(job, "export");
            await File.WriteAllBytesAsync(source, input, token);
            await ConvertInChild(job, scratch, version, digest, general, token, splitBodies);

            // Never rerun the converter to validate an export. Even the Box bytes can change.
            foreach (string dir in new[] { stage.FullName, job, export })
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
                    throw new McpException("STEP_OUTPUT_INVALID");
            if (Digest(await LocalSnapshot.Read(source, "STEP", token, input.Length)) != digest)
                throw new McpException("STEP_DIGEST_MISMATCH");
            string candidate = Path.Combine(stage.FullName, Manifest);
            File.Move(Path.Combine(export, Manifest), candidate);
            byte[] bytes = await LocalSnapshot.Read(candidate, "STEP_OUTPUT", token, general ? StepWorker.ManifestLimit : 4 * 1024 * 1024);
            var rebuilt = StepWorker.BuildManifest(job, version, digest, general);
            if (!bytes.AsSpan().SequenceEqual(rebuilt)) throw new McpException("STEP_OUTPUT_INVALID");
            var package = AssemblyTools.CheckStepManifest(bytes, confirmed: general);
            var (nodes, diagnostics, images, occurrences) = package;
            token.ThrowIfCancellationRequested();

            // Only verified images and the exact manifest leave staging. Never return logs, STEP or the raw tree.
            result = Directory.CreateTempSubdirectory("MachineMakerStep-");
            var models = new List<object>();
            foreach (var (name, expected) in images)
            {
                byte[] osd = general
                    ? await LocalSnapshot.Read(Path.Combine(export, name), "STEP_OUTPUT", token, StepWorker.ImageLimit)
                    : await LocalSnapshot.Read(Path.Combine(export, name), "STEP_OUTPUT", token);
                if (Digest(osd) != expected) throw new McpException("STEP_OUTPUT_INVALID");
                string destination = Path.Combine(result.FullName, name);
                if (general)
                {
                    var mesh = OsdExchange.Read(osd, token, out _);
                    models.Add(new
                    {
                        nodeId = occurrences.Single(o => o.Model == name).NodeId,
                        image = new { path = destination, sha256 = expected, allowEmptyAxis = mesh.metadataOnly },
                        mesh.surfaceVertices, mesh.min, mesh.max, mesh.matrixRowMajor, appearance = package.Appearance[name]
                    });
                }
                await File.WriteAllBytesAsync(destination, osd, token);
            }
            string path = Path.Combine(result.FullName, Manifest);
            string pin = Digest(bytes);
            var summary = general ? JsonSerializer.Serialize(new
            {
                schema = "mm.step-osd/1", sourceSha256 = digest, manifestPath = path, manifestSha256 = pin,
                units = "mm", frame = "assembly-root", converter = "built-in", splitBodies,
                nodeCount = nodes, modelCount = images.Count, diagnosticCount = diagnostics,
                complete = diagnostics == 0, models
            }, JsonSerializerOptions.Web) : JsonSerializer.Serialize(new
            {
                manifestPath = path, manifestSha256 = pin, sourceSha256 = digest, temporary = true,
                units = "unknown", nodeCount = nodes, modelCount = images.Count,
                diagnosticCount = diagnostics, geometryChecked = false
            });
            if (Encoding.UTF8.GetByteCount(summary) > (general ? StepWorker.ManifestLimit : 4096))
                throw new McpException("STEP_RESULT_SIZE");
            await RemoveStage(stage);
            stage = null;
            await File.WriteAllBytesAsync(path, bytes, token);
            token.ThrowIfCancellationRequested();
            // Standalone OSD files survive EOF, like create_kinematic_draft outputs.
            // Only the original control profiles can enter the Swiss confirmation flow.
            if (!general)
            {
                images.Add(Manifest, pin);
                Session.Register(result.FullName, images, digest);
            }
            result = null;
            return summary;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new McpException("STEP_TIMEOUT"); }
        finally
        {
            try { if (stage != null) await RemoveStage(stage); }
            finally { if (result != null) await RemoveStage(result); }
        }
    }

    internal static async Task RemoveStage(DirectoryInfo stage)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { stage.Delete(recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) when (attempt < 8) { await Task.Delay(100); }
        }
    }

    [McpServerTool(Name = "inspect_step_geometry", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Измерить вершины OSD до подтверждения единиц STEP. Возвращает границы, размеры и уникальные " +
        "точки по вхождениям в порядке манифеста. Единицы остаются неизвестными. Сопоставьте координаты " +
        "с контрольными размерами исходной сборки до вызова confirm_step_units.")]
    public static async Task<string> InspectStepGeometry(
        [Description("Точный manifestPath из import_step_assembly в этом сеансе.")] string path,
        [Description("Исходный manifestSha256 из того же ответа импорта.")] string manifestSha256,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.InspectGeometry(path, manifestSha256, cancellationToken); }
        finally { Gate.Release(); }
    }

    [McpServerTool(Name = "confirm_step_units", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("После независимой проверки размеров явно подтвердить миллиметры в OSD исходного импорта STEP " +
        "этого сеанса. Создаёт отдельный временный комплект без пересчёта геометрии. Для инспекции " +
        "заново сверьте назначения с новым manifestPath и manifestSha256.")]
    public static async Task<string> ConfirmStepUnits(
        [Description("Точный manifestPath из import_step_assembly в этом сеансе.")] string path,
        [Description("Исходный manifestSha256 из того же ответа импорта.")] string manifestSha256,
        [Description("Только mm после проверки масштаба вершин OSD.")] string units,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.Confirm(path, manifestSha256, units, cancellationToken); }
        finally { Gate.Release(); }
    }

    private const string ConfirmedPath = "Точный manifestPath из confirm_step_units в этом сеансе.";
    private const string ConfirmedPin = "Новый manifestSha256 из того же подтверждения.";
    private const string SwissSetup = "Как в preview_swiss_manual_b. initialDeg и designDeg от 0 до 90°, три координаты " +
        "centerInX1Mm и положительная толщина thicknessMm.";
    private const string SwissPose = "Общая поза сборки при равных углах. Объект с frame=X1, units=mm и жёсткой матрицей " +
        "matrixRowMajor из 16 чисел по строкам. Исходные размещения уже учтены в вершинах OSD.";
    private const string SwissBindings = "Массив объектов с nodeId и branch (fixed или rotating). " +
        "Назначьте каждое вхождение ровно один раз.";

    [McpServerTool(Name = "preview_swiss_facet_placements", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статически разместить треугольные детали STEP на неподвижной и поворотной частях Swiss " +
        "Type A (X2 - Y). Восстанавливает комплект в памяти и сверяет оба хеша до привязок. " +
        "Возвращает позы и вершины в X1 и локальные матрицы для AxisX1 и AxisB. " +
        "Без записи файлов, конвертера и проверки движений в CAM.")]
    public static Task<string> PreviewSwissFacetPlacements(
        [Description("Абсолютный локальный путь к исходному .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 исходных байтов STEP из create_step_facet_package")] string sourceSha256,
        [Description("Проверенный manifestSha256 из того же комплекта create_step_facet_package")] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        ValidateDigest(manifestSha256, cancellationToken);
        return WithCheckedSource(path, sourceSha256, cancellationToken, input =>
        {
            var geometry = StepPart21.ReadFacets(input, cancellationToken);
            var (parts, paths) = StepSession.PrepareSwissFacets(geometry, sourceSha256, manifestSha256, cancellationToken);
            return Task.FromResult(SwissTools.PreviewFacets(setup, assemblyToX1, bindings, sourceSha256,
                manifestSha256, parts, paths, geometry.TriangleCount, cancellationToken));
        });
    }

    [McpServerTool(Name = "create_swiss_facet_images", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать по одному временному OSD для каждой непустой ветви AxisX1 и AxisB из треугольного STEP. " +
        "Как в preview_swiss_facet_placements. Матрицы уже записаны в локальных координатах родителей. " +
        "Скопируйте нужные файлы до окончания сеанса. Без конвертера, XML станка и проверки движений в CAM.")]
    public static Task<string> CreateSwissFacetImages(
        [Description("Абсолютный локальный путь к исходному .step или .stp до 512 МиБ")] string path,
        [Description("SHA-256 исходных байтов STEP из create_step_facet_package")] string sourceSha256,
        [Description("Проверенный manifestSha256 из того же комплекта create_step_facet_package")] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        ValidateDigest(manifestSha256, cancellationToken);
        return WithCheckedSource(path, sourceSha256, cancellationToken, input =>
            Session.CreateSwissFacetImages(StepPart21.ReadFacets(input, cancellationToken), sourceSha256,
                manifestSha256, setup, assemblyToX1, bindings, cancellationToken));
    }

    [McpServerTool(Name = "create_swiss_facet_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать временный черновик Swiss Type A (X2 - Y) внутри MCP. Только эталон " +
        "pair-distinct.step. Задайте жёсткую позу сборки в X1 при равных углах и назначьте все три " +
        "вхождения, хотя бы одно на каждую ветвь. В setup можно добавить holderPositionsMm с тройками " +
        "lathe7 и axial11 в локальных координатах соответствующих блоков, по умолчанию обе [1,2,3] мм. " +
        "Центр B в X1 и положительная толщина в мм " +
        "должны точно сохраняться в XML, оба угла от 0 до 90° в Single и XML. Без проверки в CAM и редакторе.")]
    public static Task<string> CreateSwissFacetDraft(
        [Description("Абсолютный локальный путь к эталонному pair-distinct.step, 5778 байт")] string path,
        [Description("SHA-256 исходных байтов STEP из create_step_facet_package")] string sourceSha256,
        [Description("Проверенный manifestSha256 из того же комплекта create_step_facet_package")] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        ValidateDigest(manifestSha256, cancellationToken);
        return WithCheckedSource(path, sourceSha256, cancellationToken, input =>
            SwissWorker.CreateFacet(new SwissFacetDraft.Job(input, sourceSha256, manifestSha256, setup,
                assemblyToX1, bindings), cancellationToken));
    }

    [McpServerTool(Name = "preview_swiss_step_placements", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Статически разместить детали подтверждённой STEP-сборки в X1 для Swiss Type A (X2 - Y). " +
        "Возвращает матрицы и точки двух ветвей ручной B. Не создаёт станок и не проверяет движения в CAM.")]
    public static Task<string> PreviewSwissStepPlacements(
        [Description(ConfirmedPath)] string path, [Description(ConfirmedPin)] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
        => PlaceSwiss(path, manifestSha256, setup, assemblyToX1, bindings, cancellationToken, localize: false);

    [McpServerTool(Name = "localize_swiss_step_placements", ReadOnly = true, Destructive = false, Idempotent = true),
     Description("Вычислить локальные позы деталей подтверждённой STEP-сборки относительно AxisX1 и AxisB " +
        "для Swiss Type A (X2 - Y). Для перехода в X1 умножьте локальную позу слева на матрицу родителя. " +
        "Файлы не создаются. Движения в CAM не проверяются.")]
    public static Task<string> LocalizeSwissStepPlacements(
        [Description(ConfirmedPath)] string path, [Description(ConfirmedPin)] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
        => PlaceSwiss(path, manifestSha256, setup, assemblyToX1, bindings, cancellationToken, localize: true);

    private static async Task<string> PlaceSwiss(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, CancellationToken cancellationToken, bool localize)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.PlaceSwiss(path, manifestSha256, setup, assemblyToX1, bindings, cancellationToken, localize); }
        finally { Gate.Release(); }
    }

    [McpServerTool(Name = "create_swiss_step_images", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать временные копии OSD подтверждённой STEP-сборки в локальных координатах AxisX1 и AxisB " +
        "для Swiss Type A (X2 - Y). До завершения сеанса скопируйте нужные файлы и сохраните привязки из ответа. " +
        "Без XML станка и проверки движений в CAM.")]
    public static async Task<string> CreateSwissStepImages(
        [Description(ConfirmedPath)] string path, [Description(ConfirmedPin)] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.CreateSwissImages(path, manifestSha256, setup, assemblyToX1, bindings, cancellationToken); }
        finally { Gate.Release(); }
    }

    [McpServerTool(Name = "create_swiss_step_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать временный черновик Swiss Type A (X2 - Y) из подтверждённого контрольного Pair в мм. " +
        "Только одна деталь fixed и одна rotating. Центр B в X1 и положительная толщина блока в мм " +
        "должны точно сохраняться в XML, иначе SWISS_DIMENSION_PRECISION. " +
        "initialDeg и designDeg от 0 до 90° включительно. Каждый угол должен точно сохраняться в Single и XML. " +
        "Подходит шаг 0.0625°. При потере точности SWISS_ANGLE_PRECISION. Гнёзда №7 и №11 из контрольного примера. " +
        "MCP проверяет структуру записанной схемы. Без проверки редактора, движений в CAM и CH.")]
    public static async Task<string> CreateSwissStepDraft(
        [Description(ConfirmedPath)] string path, [Description(ConfirmedPin)] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.CreateSwissDraft(path, manifestSha256, setup, assemblyToX1, bindings, cancellationToken); }
        finally { Gate.Release(); }
    }

    [McpServerTool(Name = "create_swiss_grouped_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Создать временный черновик Swiss Type A из подтверждённого Twin CD или DC в мм. " +
        "Укажите две детали fixed и две rotating. На каждой половине две детали объединяются в один OSD " +
        "с общей локальной матрицей, без отдельных дочерних узлов. В images четыре вхождения и два пути. " +
        "Углы и размеры должны точно сохраняться, как в create_swiss_step_draft. " +
        "Проверка структуры средствами MCP, без проверки в редакторе и CAM, без движений и CH.")]
    public static async Task<string> CreateSwissGroupedDraft(
        [Description(ConfirmedPath)] string path, [Description(ConfirmedPin)] string manifestSha256,
        [Description(SwissSetup)] JsonElement setup, [Description(SwissPose)] JsonElement assemblyToX1,
        [Description(SwissBindings)] JsonElement bindings, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try { return await Session.CreateSwissDraft(path, manifestSha256, setup, assemblyToX1, bindings,
            cancellationToken, grouped: true); }
        finally { Gate.Release(); }
    }

    internal static async Task EndSession()
    {
        await Gate.WaitAsync();
        try { await Session.EndSession(); }
        finally { Gate.Release(); }
    }
}
