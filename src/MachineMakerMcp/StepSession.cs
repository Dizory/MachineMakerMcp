using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

// One stdio server per process. StepTools serializes all access to registered packages.
internal sealed class StepSession
{
    internal const string Manifest = "pair.mm.json";
    private const string FacetManifest = "assembly.mm.json";
    private const string Invalid = "STEP_OUTPUT_INVALID";
    private sealed record Package(string Directory, Dictionary<string, string> Files, string SourceSha256, bool Confirmed);
    private readonly Dictionary<string, Package> packages = new(StringComparer.Ordinal);
    // Managed images, even with a layout manifest, are never registered native STEP inputs.
    private readonly List<StepImageDirectory> imageDirectories = [];
    private int facetBatches;

    // Registration happens only after a successful import. The caller cannot supply a new source hash.
    internal void Register(string directory, Dictionary<string, string> files, string sourceSha256)
        => packages.Add(Path.Combine(directory, Manifest),
            new Package(directory, new Dictionary<string, string>(files, StringComparer.Ordinal), sourceSha256, false));

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] DeclareMillimetres(ReadOnlySpan<byte> original)
    {
        // CheckStepManifest already validated the document. Only accept the worker's compact encoding.
        ReadOnlySpan<byte> before = "\"units\":\"unknown\""u8;
        ReadOnlySpan<byte> after = "\"units\":\"mm\""u8;
        int offset = original.IndexOf(before);
        if (offset < 0 || offset != original.LastIndexOf(before)) throw new McpException(Invalid);
        return [.. original[..offset], .. after, .. original[(offset + before.Length)..]];
    }

    private static void CheckEntries(string directory, Dictionary<string, string> files)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new McpException(Invalid);
        int count = 0;
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (item is not FileInfo || !files.ContainsKey(item.Name) || ++count > files.Count)
                throw new McpException(Invalid);
        }
        if (count != files.Count) throw new McpException(Invalid);
    }

    private static async Task<byte[]> Snapshot(string path, CancellationToken token)
    {
        try { return await LocalSnapshot.Read(LocalSnapshot.LocalPath(path, Invalid), "STEP_OUTPUT", token); }
        catch (McpException) { throw new McpException(Invalid); }
    }

    internal sealed record VerifiedImport(string SourceSha256, byte[] Raw, AssemblyTools.StepManifest Document,
        Dictionary<string, byte[]> Contents);

    private async Task<VerifiedImport> ReadImport(string path, string manifestSha256, CancellationToken token,
        bool confirmed = false)
    {
        token.ThrowIfCancellationRequested();
        if (manifestSha256 is not { Length: 64 } || !manifestSha256.All(char.IsAsciiHexDigitLower))
            throw new McpException("STEP_DIGEST_FORMAT");
        if (string.IsNullOrEmpty(path) || !packages.TryGetValue(path, out var input) || input.Confirmed != confirmed)
            throw new McpException(confirmed ? "STEP_CONFIRMATION_REQUIRED" : "STEP_IMPORT_REQUIRED");
        if (input.Files[Manifest] != manifestSha256) throw new McpException("STEP_MANIFEST_MISMATCH");

        try
        {
            CheckEntries(input.Directory, input.Files);
            byte[] raw = await Snapshot(path, token);
            if (Digest(raw) != manifestSha256) throw new McpException("STEP_MANIFEST_MISMATCH");
            var document = AssemblyTools.CheckStepManifest(raw, confirmed);
            var images = document.Images;
            if (document.Diagnostics != 0 || images.Count is not (2 or 4) || input.Files.Count != images.Count + 1)
                throw new McpException(Invalid);
            var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var (name, hash) in images)
            {
                if (input.Files.GetValueOrDefault(name) != hash) throw new McpException(Invalid);
                byte[] osd = await Snapshot(Path.Combine(input.Directory, name), token);
                if (Digest(osd) != hash) throw new McpException("OSD_DIGEST_MISMATCH");
                contents.Add(name, osd);
            }
            CheckEntries(input.Directory, input.Files);
            return new VerifiedImport(input.SourceSha256, raw, document, contents);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { throw new McpException(Invalid); }
    }

    private sealed record MeasuredPart(string NodeId, string Model, string Sha256, StepGeometry Geometry);

    private static MeasuredPart[] Measure(VerifiedImport input, CancellationToken token)
    {
        var nodes = input.Document.Occurrences;
        if (nodes.Length != input.Contents.Count ||
            nodes.Select(n => n.Model).Distinct(StringComparer.Ordinal).Count() != nodes.Length)
            throw new McpException(Invalid);

        try
        {
            return nodes.Select(node =>
            {
                token.ThrowIfCancellationRequested();
                if (!input.Contents.TryGetValue(node.Model, out var raw)) throw new McpException(Invalid);
                return new MeasuredPart(node.NodeId, node.Model, input.Document.Images[node.Model], StepGeometry.Measure(raw));
            }).ToArray();
        }
        catch (InvalidDataException) { throw new McpException(Invalid); }
    }

    internal async Task<string> InspectGeometry(string path, string manifestSha256, CancellationToken token)
    {
        var input = await ReadImport(path, manifestSha256, token);
        var occurrences = Measure(input, token).Select(p => new
        {
            nodeId = p.NodeId, model = p.Model, sha256 = p.Sha256,
            surfaceVertices = p.Geometry.SurfaceVertices, lineVertices = p.Geometry.LineVertices,
            min = p.Geometry.Min, max = p.Geometry.Max, extent = p.Geometry.Extent, points = p.Geometry.Points
        });
        return JsonSerializer.Serialize(new
        {
            schema = "mm.step-geometry/1", sourceSha256 = input.SourceSha256, manifestSha256,
            frame = "osd-local", units = "unknown", occurrences,
            camVerified = false, motionChecked = false, chChecked = false
        });
    }

    internal static SwissTools.StepPart[] SwissParts(VerifiedImport input, CancellationToken token) =>
        Measure(input, token).Select(p =>
            new SwissTools.StepPart(p.NodeId, p.Model, p.Sha256, p.Geometry.Points)).ToArray();

    internal async Task<string> PlaceSwiss(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, CancellationToken token, bool localize)
    {
        var input = await ReadImport(path, manifestSha256, token, confirmed: true);
        var parts = SwissParts(input, token);
        return localize
            ? SwissTools.LocalizeStep(setup, assemblyToX1, bindings, input.SourceSha256, manifestSha256, parts)
            : SwissTools.PreviewStep(setup, assemblyToX1, bindings, input.SourceSha256, manifestSha256, parts);
    }

    internal async Task<string> CreateSwissDraft(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, CancellationToken token, bool grouped = false)
    {
        var input = await ReadImport(path, manifestSha256, token, confirmed: true);
        var job = new SwissWorker.Job(input.SourceSha256, manifestSha256, input.Raw, input.Contents,
            setup, assemblyToX1, bindings, grouped);
        return await SwissWorker.Create(job, token);
    }

    internal sealed record FacetFile(int[] Path, int DefinitionId, int SolidId, string File, string Sha256,
        int Size, int TriangleCount);

    private sealed record FacetBatch(List<FacetFile> Files, Dictionary<string, byte[]> Contents,
        Dictionary<string, string> Hashes, StepFacetPackage.Result? Package);

    private static FacetBatch BuildFacetBatch(StepFacets.Result geometry, string sourceSha256,
        CancellationToken token, bool includeManifest, List<double[][]>? points = null)
    {
        token.ThrowIfCancellationRequested();
        if (geometry.Parts.Count is < 1 or > StepFacets.MaxParts)
            throw new McpException("STEP_FACET_LIMIT");

        var files = new List<FacetFile>(geometry.Parts.Count);
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var part in geometry.Parts)
        {
            var vertices = points == null ? null : new double[part.Triangles.Length * 3][];
            var bytes = StepFacetImage.Encode(part, token, vertices);
            if (vertices != null) points!.Add(vertices);
            string name = FormattableString.Invariant($"part-{files.Count + 1:D4}.osd");
            files.Add(new(part.Path, part.DefinitionId, part.SolidId, name, Digest(bytes),
                bytes.Length, part.Triangles.Length));
            contents.Add(name, bytes);
        }

        var package = includeManifest
            ? StepFacetPackage.Build(geometry.Occurrences, files, sourceSha256, token) : null;
        var hashes = files.ToDictionary(f => f.File, f => f.Sha256, StringComparer.Ordinal);
        if (package != null)
        {
            contents.Add(FacetManifest, package.Bytes);
            hashes.Add(FacetManifest, Digest(package.Bytes));
        }

        return new(files, contents, hashes, package);
    }

    internal static (SwissTools.StepPart[] Parts, int[][] Paths) PrepareSwissFacets(StepFacets.Result geometry,
        string sourceSha256, string manifestSha256, CancellationToken token)
    {
        var (batch, parts) = CheckedSwissBatch(geometry, sourceSha256, manifestSha256, token, collectPoints: true);
        return (parts, batch.Files.Select(file => file.Path).ToArray());
    }

    private static (FacetBatch Batch, SwissTools.StepPart[] Parts) CheckedSwissBatch(StepFacets.Result geometry,
        string sourceSha256, string manifestSha256, CancellationToken token, bool collectPoints)
    {
        var points = collectPoints ? new List<double[][]>() : null;
        var batch = BuildFacetBatch(geometry, sourceSha256, token, includeManifest: true, points: points);
        if (batch.Hashes[FacetManifest] != manifestSha256)
            throw new McpException("STEP_MANIFEST_MISMATCH");

        var parts = new SwissTools.StepPart[batch.Files.Count];
        int index = 0;
        foreach (var node in batch.Package!.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if (node.Model is not { } model) continue;
            parts[index] = new(node.NodeId, model, batch.Hashes[model], points?[index] ?? []);
            index++;
        }
        return (batch, parts);
    }

    internal Task<string> CreateFacetImages(StepFacets.Result geometry, string sourceSha256,
        CancellationToken token, bool includeManifest)
    {
        token.ThrowIfCancellationRequested();
        if (facetBatches >= 64) throw new McpException("STEP_FACET_LIMIT");

        // Encode the whole batch before writing anything. A late precision error must
        // not leave a partial directory or register a native import.
        var (files, contents, hashes, package) = BuildFacetBatch(geometry, sourceSha256, token, includeManifest);
        return SaveFacets(contents, hashes, includeManifest ? 2048 : 160, token, directory =>
            package == null ? new
            {
                schema = "mm.step-facet-images/1", sourceSha256, units = "mm", geometry.SourceToMm,
                frame = "assembly-root", converterRun = false, topologyChecked = false,
                temporary = true, directory, geometry.TriangleCount, images = files
            } : new
            {
                schema = "mm.step-facet-package/1", sourceSha256, units = "mm", geometry.SourceToMm,
                frame = "assembly-root", converterRun = false, topologyChecked = false,
                temporary = true, directory, geometry.TriangleCount, images = files,
                manifestPath = Path.Combine(directory, FacetManifest),
                manifestSha256 = hashes[FacetManifest], package.Nodes
            });
    }

    internal static (SwissTools.StepLocalPlan Plan, SwissFacetImages Images) BuildSwissFacetImages(
        StepFacets.Result geometry, string sourceSha256, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, CancellationToken token)
    {
        var (batch, parts) = CheckedSwissBatch(geometry, sourceSha256, manifestSha256, token, collectPoints: false);
        var plan = SwissTools.BuildStepLocalPlan(setup, assemblyToX1, bindings, parts);
        try { return (plan, SwissFacetImages.Build(plan, batch.Files, batch.Contents, token)); }
        catch (InvalidDataException) { throw new McpException(Invalid); }
    }

    internal Task<string> CreateSwissFacetImages(StepFacets.Result geometry, string sourceSha256,
        string manifestSha256, JsonElement setup, JsonElement assemblyToX1, JsonElement bindings,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (facetBatches >= 64) throw new McpException("STEP_FACET_LIMIT");
        var (plan, result) = BuildSwissFacetImages(geometry, sourceSha256, manifestSha256,
            setup, assemblyToX1, bindings, token);
        var hashes = result.Images.ToDictionary(image => image.File, image => image.Sha256, StringComparer.Ordinal);
        return SaveFacets(result.Contents, hashes, 512, token, directory => new
        {
            schema = "mm.swiss-facet-images/1", template = "Type A (X2 - Y)", units = "mm",
            sourceSha256, manifestSha256, plan.EffectiveDeg, geometry.TriangleCount, temporary = true,
            directory, result.Images, result.Occurrences, converterRun = false, topologyChecked = false,
            camVerified = false, motionChecked = false, chChecked = false
        });
    }

    private async Task<string> SaveFacets(Dictionary<string, byte[]> contents, Dictionary<string, string> hashes,
        int maxKiB, CancellationToken token, Func<string, object> describe)
    {
        StepImageDirectory? output = null;
        try
        {
            token.ThrowIfCancellationRequested();
            output = StepImageDirectory.Create(facets: true);
            foreach (var (name, bytes) in contents)
            {
                token.ThrowIfCancellationRequested();
                output.Write(name, bytes, hashes[name]);
                var saved = await Snapshot(Path.Combine(output.Path, name), token);
                if (!saved.AsSpan().SequenceEqual(bytes)) throw new McpException(Invalid);
            }
            CheckEntries(output.Path, hashes);
            var response = JsonSerializer.Serialize(describe(output.Path), JsonSerializerOptions.Web);
            if (Encoding.UTF8.GetByteCount(response) > maxKiB * 1024)
                throw new McpException("STEP_RESULT_SIZE");
            token.ThrowIfCancellationRequested();
            imageDirectories.Add(output);
            facetBatches++;
            output = null;
            return response;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new McpException(Invalid); }
        finally { output?.Cleanup(); }
    }

    internal async Task<string> CreateSwissImages(string path, string manifestSha256, JsonElement setup,
        JsonElement assemblyToX1, JsonElement bindings, CancellationToken token)
    {
        var input = await ReadImport(path, manifestSha256, token, confirmed: true);
        var plan = SwissTools.BuildStepLocalPlan(setup, assemblyToX1, bindings, SwissParts(input, token));
        StepImageDirectory? output = null;
        try
        {
            // Prepare every image before creating the directory. The parent transform belongs to the axis.
            var copies = plan.Placements.ToDictionary(p => p.Model,
                p => StepImage.Place(input.Contents[p.Model], p.LocalMatrixRowMajor), StringComparer.Ordinal);
            var hashes = copies.ToDictionary(pair => pair.Key, pair => Digest(pair.Value), StringComparer.Ordinal);
            token.ThrowIfCancellationRequested();
            output = StepImageDirectory.Create();
            foreach (var part in plan.Placements)
            {
                token.ThrowIfCancellationRequested();
                string name = part.Model;
                output.Write(name, copies[name], hashes[name]);
                var bytes = await Snapshot(Path.Combine(output.Path, name), token);
                StepImage.Verify(input.Contents[name], bytes, part.LocalMatrixRowMajor);
                if (Digest(bytes) != hashes[name]) throw new McpException(Invalid);
            }
            CheckEntries(output.Path, hashes);
            var summary = JsonSerializer.Serialize(new
            {
                schema = "mm.swiss-step-images/1", template = "Type A (X2 - Y)", units = "mm",
                sourceSha256 = input.SourceSha256, manifestSha256, directory = output.Path, temporary = true,
                images = plan.Placements.Select(p => new
                {
                    nodeId = p.NodeId, branch = p.Branch, parentId = p.ParentId, model = p.Model,
                    sourceOsdSha256 = p.Sha256, sha256 = hashes[p.Model], localMatrixRowMajor = p.LocalMatrixRowMajor
                }),
                camVerified = false, motionChecked = false, chChecked = false
            });
            if (Encoding.UTF8.GetByteCount(summary) > 16384) throw new McpException("STEP_RESULT_SIZE");
            token.ThrowIfCancellationRequested();
            imageDirectories.Add(output);
            output = null;
            return summary;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new McpException(Invalid); }
        finally { output?.Cleanup(); }
    }

    internal async Task<string> Confirm(string path, string manifestSha256, string units, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (units != "mm") throw new McpException("STEP_UNITS_REQUIRED");
        var input = await ReadImport(path, manifestSha256, token);
        DirectoryInfo? output = null;
        try
        {
            var images = input.Document.Images;
            var contents = input.Contents;
            byte[] updated = DeclareMillimetres(input.Raw);
            string pin = Digest(updated);
            contents.Add(Manifest, updated);
            images.Add(Manifest, pin);

            output = Directory.CreateTempSubdirectory("MachineMakerStep-");
            foreach (var (name, data) in contents)
            {
                string file = Path.Combine(output.FullName, name);
                await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                                         4096, FileOptions.Asynchronous))
                    await stream.WriteAsync(data, token);
                if (Digest(await Snapshot(file, token)) != images[name]) throw new McpException(Invalid);
            }
            CheckEntries(output.FullName, images);
            string manifestPath = Path.Combine(output.FullName, Manifest);
            var summary = JsonSerializer.Serialize(new
            {
                sourceSha256 = input.SourceSha256, inputManifestSha256 = manifestSha256,
                manifestSha256 = pin, manifestPath, units, temporary = true
            });
            if (Encoding.UTF8.GetByteCount(summary) > 4096) throw new McpException("STEP_RESULT_SIZE");
            token.ThrowIfCancellationRequested();
            // Own the copy for cleanup, but never accept it as an original import.
            packages.Add(manifestPath, new Package(output.FullName, images, input.SourceSha256, true));
            output = null;
            return summary;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { throw new McpException(Invalid); }
        finally { if (output != null) await StepTools.RemoveStage(output); }
    }

    internal async Task EndSession()
    {
        foreach (var output in imageDirectories) output.Cleanup();
        imageDirectories.Clear();
        facetBatches = 0;
        foreach (var (directory, files, _, _) in packages.Values)
        {
            try
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var (name, hash) in files)
                {
                    try
                    {
                        string path = AssemblyTools.LocalFile(directory, name);
                        if (Digest(await LocalSnapshot.Read(path, "STEP_OUTPUT", CancellationToken.None)) == hash)
                            File.Delete(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or McpException)
                    {
                        // A missing, replaced or locked file must not strand the other snapshots.
                    }
                }
                Directory.Delete(directory, recursive: false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or McpException) { }
        }
        packages.Clear();
    }
}
