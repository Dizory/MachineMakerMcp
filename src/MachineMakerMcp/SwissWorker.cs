using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissWorker
{
    // Transport the exact confirmed snapshots. The child never opens an input path from the job.
    internal sealed record Job(string SourceSha256, string ManifestSha256, byte[] Manifest,
        Dictionary<string, byte[]> Contents, JsonElement Setup, JsonElement AssemblyToX1, JsonElement Bindings,
        bool Grouped = false);
    internal sealed record Plan(double Initial, double Design, double[] Center, double Thickness,
        SwissTools.StepLocalPart[] Parts,
        Dictionary<string, byte[]> Images, SwissTools.ManualB Setup, SwissFacetImages? Facets = null,
        bool IncludeSpindles = false, string[]? NodeRoles = null,
        SwissLinearLimits? LinearLimits = null, bool ReadY2 = false, string[]? ChStems = null,
        SwissToolChange? ToolChange = null);
    internal sealed record Receipt(string Directory, string Id, string Guid, SwissNative.ReadBack ReadBack,
        MillingInventory Inventory);
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal const string PrecisionError = "SWISS_ANGLE_PRECISION";
    internal const string DimensionPrecisionError = "SWISS_DIMENSION_PRECISION";
    internal const string HolderPrecisionError = "SWISS_HOLDER_PRECISION";

    // Keep the precision accepted by the legacy tool profiles. Tool1 coordinates
    // use Single text without the B-center zero threshold.
    internal static double HolderXmlValue(double value) => float.IsFinite((float)value)
        ? double.Parse(((float)value).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
        : double.NaN;

    internal static bool SupportedHolders(SwissTools.HolderPositions positions)
    {
        static bool Exact(double value) => HolderXmlValue(value) == value;
        return positions is { Lathe7.Length: 3, Axial11.Length: 3 } &&
            positions.Lathe7.All(Exact) && positions.Axial11.All(Exact);
    }

    internal static bool SupportedAngles(double initial, double design) =>
        ExactAngle(initial) && ExactAngle(design);

    private static bool ExactAngle(double degrees) => degrees is >= 0 and <= 90 && ExactJointValue(degrees);

    // Both rotary and linear joints store Single before the XML writer formats the value.
    internal static bool ExactJointValue(double value) => (float)value == value && ExactDimension(value);

    internal static bool SupportedDimensions(double[] centerInX1Mm, double thicknessMm) =>
        centerInX1Mm.Length == 3 && centerInX1Mm.All(ExactDimension) &&
        thicknessMm > 0 && ExactDimension(thicknessMm);

    private static bool ExactDimension(double value)
    {
        // The vector and thickness are Double. Only the XML writer passes through Single.
        // For example, 0.1 mm reloads exactly even though 0.1 degrees does not.
        float xmlValue = (float)value;
        if (!float.IsFinite(xmlValue) || Math.Abs(xmlValue) < 0.001f) return value == 0;
        string xml = xmlValue.ToString(CultureInfo.InvariantCulture);
        return double.Parse(xml, CultureInfo.InvariantCulture) == value;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Plan Prepare(Job job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (job.Grouped ? !StepWorker.IsMillimeterTwin(job.SourceSha256) : job.SourceSha256 != StepWorker.Pair)
            throw new McpException("SWISS_DRAFT_PROFILE");
        int perAxis = job.Grouped ? 2 : 1;
        if (Digest(job.Manifest) != job.ManifestSha256) throw new McpException("STEP_MANIFEST_MISMATCH");
        var doc = AssemblyTools.CheckStepManifest(job.Manifest, confirmed: true);
        if (doc.Diagnostics != 0 || doc.Images.Count != 2 * perAxis || job.Contents.Count != 2 * perAxis)
            throw new McpException("SWISS_DRAFT_PROFILE");
        foreach (var (name, hash) in doc.Images)
            if (!job.Contents.TryGetValue(name, out var raw) || raw is not { Length: 536 or 3587 } || Digest(raw) != hash)
                throw new McpException("OSD_DIGEST_MISMATCH");

        var input = new StepSession.VerifiedImport(job.SourceSha256, job.Manifest, doc, job.Contents);
        var local = SwissTools.BuildStepLocalPlan(job.Setup, job.AssemblyToX1, job.Bindings,
            StepSession.SwissParts(input, token));
        // The STEP profile is pinned to the original holder locations.
        if (job.Setup.TryGetProperty("holderPositionsMm", out _)) throw new McpException("SWISS_DRAFT_PROFILE");
        var parts = local.Placements;
        double initial = job.Setup.GetProperty("initialDeg").GetDouble();
        double design = job.Setup.GetProperty("designDeg").GetDouble();
        if (!SupportedAngles(initial, design)) throw new McpException(PrecisionError);
        double thickness = job.Setup.GetProperty("thicknessMm").GetDouble();
        double[] center = job.Setup.GetProperty("centerInX1Mm").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        if (!SupportedDimensions(center, thickness)) throw new McpException(DimensionPrecisionError);
        if (parts.Length != 2 * perAxis || parts.Count(p => p.ParentId == "AxisX1") != perAxis ||
            parts.Count(p => p.ParentId == "AxisB") != perAxis)
            throw new McpException("SWISS_DRAFT_PROFILE");
        // The Swiss template saves one ImageFile per built-in axis. Preserve occurrence
        // order within the two sections of each output, regardless of binding order.
        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var group in parts.GroupBy(p => p.ParentId))
        {
            var placed = group.Select(p => StepImage.Place(job.Contents[p.Model], p.LocalMatrixRowMajor)).ToArray();
            images.Add(group.Key, job.Grouped ? SwissGroupedImage.Combine(placed[0], placed[1]) : placed[0]);
        }
        return new Plan(initial, design, center, thickness, parts, images, local.Setup);
    }

    internal static Task<string> Create(Job job, CancellationToken token) =>
        Write(job, Prepare(job, token), job.SourceSha256, job.ManifestSha256,
            job.Grouped ? "mm.swiss-grouped-draft/1" : "mm.swiss-draft/1", token);

    internal static Task<string> CreateFacet(SwissFacetDraft.Job job, CancellationToken token) =>
        Write(job, SwissFacetDraft.Prepare(job, token), job.SourceSha256, job.ManifestSha256,
            "mm.swiss-facet-draft/1", token);

    internal static Task<string> CreateOsd(SwissOsdDraft.Job job, CancellationToken token) =>
        Write(job, SwissOsdDraft.Prepare(job, token), SwissOsdDraft.ManifestPin, SwissOsdDraft.ManifestPin,
            "mm.swiss-osd-draft/1", token);

    internal static Receipt ParseReceipt(string text, string workspace)
    {
        var result = JsonSerializer.Deserialize<Receipt>(text, Strict);
        if (result?.ReadBack?.HolderReadback?.IsValid() != true || !Path.IsPathFullyQualified(result.Directory) ||
            (result.ReadBack.X1ToBaseAtReadback is { } matrix && !AssemblyTools.IsRigid(matrix)) ||
            (result.ReadBack.HomeCoreSha256 != null && !SwissHomeFrame.Confirmed(result.ReadBack)) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(result.Directory)), workspace,
                StringComparison.OrdinalIgnoreCase) || !ReadbackSource(result.ReadBack))
            throw new McpException("SWISS_READBACK_FAILED");
        return result;

        static bool ReadbackSource(SwissNative.ReadBack data) => data.Source switch
        {
            SwissNative.BuiltIn => data.EditorVersion == null && data.HomeCoreSha256 == null &&
                (data.KinematicChains == null && data.X1ToBaseAtReadback == null || SwissHomeFrame.Confirmed(data)),
            null => data.EditorVersion is "19.0.0.5" or "20.0.1.7",
            _ => false
        };
    }

    private static async Task<Receipt> VerifyReceipt(string text, string workspace, Plan plan, CancellationToken token)
    {
        var result = ParseReceipt(text, workspace);
        if (result.ReadBack.Source != SwissNative.BuiltIn)
            throw new McpException("SWISS_READBACK_FAILED");
        var inventory = await SwissOutput.Verify(result.Directory, result.Id, result.Guid, result.ReadBack.EditorVersion,
            plan.Initial, plan.Design, plan.Center, plan.Thickness, plan.Images, token, plan.Setup.Holders,
            plan.IncludeSpindles, plan.NodeRoles, plan.ChStems, builtIn: true);
        if (inventory.Schema != result.Inventory.Schema || !inventory.Files.SequenceEqual(result.Inventory.Files))
            throw new McpException("SWISS_READBACK_FAILED");
        return result;
    }

    internal sealed record Skeleton(string Id, string Guid, byte[] Xml, string XmlSha256, SwissNative.ReadBack ReadBack,
        double Initial, double Design, double[] Center, double Thickness, SwissTools.HolderPositions Holders);

    internal static Task<Skeleton> CreateSkeleton(JsonElement setup, bool includeSpindles, string[] nodeRoles,
        bool readY2, CancellationToken cancellationToken, JsonElement? linearLimitsMm = null,
        string[]? chStems = null, JsonElement? toolChangeMm = null)
    {
        var job = new SwissControlPair.SkeletonJob(setup, includeSpindles, nodeRoles, readY2, linearLimitsMm,
            chStems, toolChangeMm);
        var plan = SwissControlPair.Prepare(job, cancellationToken);
        return DraftProcess.Run(true, job, TimeSpan.FromSeconds(60), cancellationToken, async (text, workspace, token) =>
        {
            var result = await VerifyReceipt(text, workspace, plan, token);
            var entry = result.Inventory.Files.Single(f => f.Path == result.Id + ".xml");
            var xml = await LocalSnapshot.Read(Path.Combine(result.Directory, entry.Path), "SWISS_OUTPUT", token);
            if (result.ReadBack.KinematicChains == null || xml.Length != entry.Size || Digest(xml) != entry.Sha256)
                throw new McpException("SWISS_READBACK_FAILED");
            if (plan.LinearLimits is { } limits)
            {
                limits.VerifyChains(result.ReadBack.KinematicChains);
                limits.VerifyXml(OsdTools.ReadSwissMachine(xml, "SWISS_LINEAR_LIMITS_READBACK"));
            }
            if (plan.ToolChange is { } change)
            {
                var machine = OsdTools.ReadSwissMachine(xml, "SWISS_READBACK_FAILED");
                var settings = machine.Elements("ToolChangeMachineState").ToArray();
                if (settings.Length != 1 || (string?)settings[0].Attribute("DefaultValue") != change.State)
                    throw new McpException("SWISS_READBACK_FAILED");
                if (change.OutsideLimits(result.ReadBack.KinematicChains).Length != 0)
                    throw new McpException(SwissToolChange.Outside);
            }
            return new Skeleton(result.Id, result.Guid, xml, entry.Sha256, result.ReadBack,
                plan.Initial, plan.Design, plan.Center, plan.Thickness, plan.Setup.Holders);
        }, keepWorkspace: false);
    }

    private static async Task<string> Write<T>(T job, Plan plan, string sourceSha256, string manifestSha256,
        string schema, CancellationToken cancellationToken)
    {
        return await DraftProcess.Run(true, job, TimeSpan.FromSeconds(60), cancellationToken, async (text, workspace, token) =>
        {
            var result = await VerifyReceipt(text, workspace, plan, token);
            var inventory = result.Inventory;
            var response = JsonSerializer.SerializeToNode(new
            {
                schema,
                template = "Type A (X2 - Y)", units = "mm",
                sourceSha256, manifestSha256, result.Directory, temporary = true, result.Id, result.Guid,
                xmlPath = Path.Combine(result.Directory, result.Id + ".xml"), result.ReadBack.EditorVersion,
                result.ReadBack.HolderReadback,
                restoredBlockEnabled = new
                {
                    x1Turn = result.ReadBack.TurnBlockEnabled, bTools1 = result.ReadBack.AxialBlockEnabled
                },
                source = SwissNative.BuiltIn, xmlReadbackVerified = true, machineCoreVerified = false,
                editorVersionStatus = "unavailable", editorVerified = false, camVerified = false,
                motionChecked = false, chChecked = false, inventory
            }, JsonSerializerOptions.Web)!.AsObject();
            if (job is SwissOsdDraft.Job)
            {
                var chains = result.ReadBack.KinematicChains ?? throw new McpException("SWISS_READBACK_FAILED");
                response["kinematicChains"] = JsonSerializer.SerializeToNode(chains, JsonSerializerOptions.Web);
            }
            if (plan.Facets is { } facets)
            {
                response["occurrences"] = JsonSerializer.SerializeToNode(facets.Occurrences, JsonSerializerOptions.Web);
                response["images"] = JsonSerializer.SerializeToNode(facets.Images.Select(image =>
                {
                    string model = $"Images/{image.File}";
                    return new
                    {
                        image.Branch, image.ParentId, model, sourceOsdSha256 = image.Sha256,
                        inventory.Files.Single(f => f.Path == model).Sha256, image.LocalMatrixRowMajor,
                        image.TriangleCount
                    };
                }), JsonSerializerOptions.Web);
            }
            else
            {
                response["images"] = JsonSerializer.SerializeToNode(plan.Parts.Select(p =>
                {
                    string model = $"Images/{p.ParentId}.osd";
                    return new
                    {
                        p.NodeId, p.Branch, p.ParentId, model, sourceOsdSha256 = p.Sha256,
                        inventory.Files.Single(f => f.Path == model).Sha256, p.LocalMatrixRowMajor
                    };
                }), JsonSerializerOptions.Web);
            }
            return response.ToJsonString();
        });
    }

    internal static Plan PrepareSkeleton(ReadOnlySpan<byte> payload)
    {
        var request = JsonSerializer.Deserialize<JsonElement>(payload);
        var job = request.Deserialize<SwissControlPair.SkeletonJob>(Strict) ?? throw new JsonException();
        // A JSON null must not silently erase a requested write when binding to JsonElement?.
        if (job.LinearLimitsMm is null && request.TryGetProperty(nameof(job.LinearLimitsMm), out _) ||
            job.ToolChangeMm is null && request.TryGetProperty(nameof(job.ToolChangeMm), out _))
            throw new JsonException();
        return SwissControlPair.Prepare(job, CancellationToken.None);
    }

    internal static async Task Run(string mode)
    {
        using var input = Console.OpenStandardInput();
        byte[] buffer = new byte[65537];
        int length = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length == buffer.Length) throw new McpException("SWISS_DRAFT_PROFILE");
        Plan plan;
        if (mode == "--swiss-skeleton-worker")
        {
            plan = PrepareSkeleton(buffer.AsSpan(0, length));
        }
        else if (mode == "--swiss-osd-worker")
        {
            var job = JsonSerializer.Deserialize<SwissOsdDraft.Job>(buffer.AsSpan(0, length), Strict)
                ?? throw new JsonException();
            plan = SwissOsdDraft.Prepare(job, CancellationToken.None);
        }
        else if (mode == "--swiss-facet-worker")
        {
            var job = JsonSerializer.Deserialize<SwissFacetDraft.Job>(buffer.AsSpan(0, length), Strict)
                ?? throw new JsonException();
            plan = SwissFacetDraft.Prepare(job, CancellationToken.None);
        }
        else
        {
            var job = JsonSerializer.Deserialize<Job>(buffer.AsSpan(0, length), Strict) ?? throw new JsonException();
            plan = Prepare(job, CancellationToken.None);
        }
        string id = "MM_" + Guid.NewGuid().ToString("N");
        string guid = Guid.NewGuid().ToString("B");
        string folder = Directory.CreateTempSubdirectory("Swiss-").FullName;
        string images = Directory.CreateDirectory(Path.Combine(folder, "Images")).FullName;
        foreach (var (name, data) in plan.Images)
        {
            using var file = new FileStream(Path.Combine(images, name + ".osd"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            file.Write(data);
        }
        var readBack = await SwissNative.Save(folder, id, guid, plan,
            includeChains: mode is "--swiss-osd-worker" or "--swiss-skeleton-worker");
        var inventory = await SwissOutput.Verify(folder, id, guid, readBack.EditorVersion, plan.Initial, plan.Design,
            plan.Center, plan.Thickness, plan.Images, CancellationToken.None, plan.Setup.Holders,
            plan.IncludeSpindles, plan.NodeRoles, plan.ChStems, builtIn: true);
        Console.WriteLine(JsonSerializer.Serialize(new Receipt(folder, id, guid, readBack, inventory)));
    }
}
