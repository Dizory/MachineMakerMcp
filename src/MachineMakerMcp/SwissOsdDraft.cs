using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    [McpServerTool(Name = "create_swiss_osd_draft", ReadOnly = false, Destructive = false, Idempotent = false),
     Description("Записать временный Swiss Type A (X2 - Y) через MachineCore и повторно прочитать его. " +
        "Только контрольный пакет из двух OSD с привязками Snap. Те же аргументы, что у preview_swiss_osd_package. " +
        "Файлы в assembly-zero, мм. Гнёзда 7 и 11. Без проверки в редакторе и CAM.")]
    public static async Task<string> CreateSwissOsdDraft(
        [Description("Локальный путь к контрольному *.mm.json.")] string path,
        [Description("SHA-256 исходного манифеста.")] string manifestSha256,
        [Description("Как в preview_swiss_manual_b. Оба угла от 0 до 90 градусов.")] JsonElement setup,
        [Description("Поза сборки при равных углах, frame=X1, units=mm, matrixRowMajor.")] JsonElement assemblyToX1,
        [Description("Две привязки {nodeId,branch}, /Items/0 fixed и /Items/1 rotating.")] JsonElement bindings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (manifestSha256 != SwissOsdDraft.ManifestPin) throw new McpException("SWISS_DRAFT_PROFILE");
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase))
            throw new McpException("ASSEMBLY_PATH");
        var local = LocalSnapshot.LocalPath(path, "ASSEMBLY_PATH");
        var manifest = await LocalSnapshot.Read(local, "ASSEMBLY", cancellationToken, 4096);
        var document = AssemblyTools.ParsePinnedManifest(manifest, manifestSha256);
        var images = new List<byte[]>();
        foreach (var model in document.Models)
            images.Add(await Snapshot(Path.Combine(Path.GetDirectoryName(local)!, model.Path),
                model.Sha256, cancellationToken, limit: 701));
        return await SwissWorker.CreateOsd(new(manifest, images.ToArray(), setup, assemblyToX1, bindings),
            cancellationToken);
    }
}

internal static class SwissOsdDraft
{
    // Only the synthetic pair built in verify_swiss_osd_package.py can reach MachineCore.
    internal const string ManifestPin = "2307f7ff420a7622164a48dac3d5c30d8f9ff786e06e589b083f01e374c27932";
    private const string ProfileError = "SWISS_DRAFT_PROFILE";
    private static readonly SwissTools.StepPart[] Parts =
    [
        new("/Items/0", "part-0001.osd", "f0bfa45f3e60d7e44fb7fe05251507ca8b73e8272b906a7b47ee5b62624708eb", []),
        new("/Items/1", "part-0002.osd", "0ad2e3d523d0650dc7f7978508f004918bceabe8bdb0033b490582250541c9d5", [])
    ];

    internal sealed record Job(byte[] Manifest, byte[][] Images, JsonElement Setup, JsonElement AssemblyToX1,
        JsonElement Bindings);

    // Both paths have already validated the setup and built the same local placement plan.
    internal sealed class XmlParameters(JsonElement setup)
    {
        internal double Initial { get; } = setup.GetProperty("initialDeg").GetDouble();
        internal double Design { get; } = setup.GetProperty("designDeg").GetDouble();
        internal double Thickness { get; } = setup.GetProperty("thicknessMm").GetDouble();
        internal double[] Center { get; } = setup.GetProperty("centerInX1Mm").EnumerateArray()
            .Select(v => v.GetDouble()).ToArray();

        internal IEnumerable<string> PrecisionErrors(SwissTools.HolderPositions holders)
        {
            if (!SwissWorker.SupportedAngles(Initial, Design)) yield return SwissWorker.PrecisionError;
            if (!SwissWorker.SupportedDimensions(Center, Thickness)) yield return SwissWorker.DimensionPrecisionError;
            if (!SwissWorker.SupportedHolders(holders)) yield return SwissWorker.HolderPrecisionError;
        }
    }

    internal static SwissWorker.Plan Prepare(Job job, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (OsdTools.Hash(job.Manifest) != ManifestPin || job.Images.Length != Parts.Length)
            throw new McpException(ProfileError);
        var matrices = new double[Parts.Length][];
        for (int i = 0; i < Parts.Length; i++)
        {
            if (job.Images[i] is not { Length: 701 } bytes || OsdTools.Hash(bytes) != Parts[i].Sha256)
                throw new McpException(ProfileError);
            matrices[i] = OsdExchange.Read(bytes, token, out _).matrixRowMajor;
        }

        var plan = SwissTools.BuildOsdLocalPlan(job.Setup, job.AssemblyToX1, job.Bindings, Parts, matrices);
        if (plan.Placements[0].Branch != "fixed" || plan.Placements[1].Branch != "rotating")
            throw new McpException(ProfileError);
        var xml = new XmlParameters(job.Setup);
        if (xml.PrecisionErrors(plan.Setup.Holders).FirstOrDefault() is { } error)
            throw new McpException(error);

        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (int i = 0; i < Parts.Length; i++)
        {
            var part = plan.Placements[i];
            images.Add(part.ParentId, OsdRigid.SetPose(job.Images[i], part.LocalMatrixRowMajor, token));
        }
        return new(xml.Initial, xml.Design, xml.Center, xml.Thickness, plan.Placements, images, plan.Setup);
    }
}
