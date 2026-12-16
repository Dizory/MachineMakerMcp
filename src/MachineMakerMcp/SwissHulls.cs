using System.Xml;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class SwissHulls
{
    // OSD stores doubles, but some exporters compute rotations in single precision.
    // Bound the errors in RᵀR and det(R) while retaining the original matrix for CH verification.
    private const double OsdRotationTolerance = 3e-6;

    internal sealed record Result(string Model, string SourceOsdSha256, string Sha256, ChStream.Summary Geometry,
        string? Approximation = null, string? FallbackReason = null);

    internal static string NodePath(string stem) => stem switch
    {
        "AxisX1" => "AxisY1/AxisX1",
        "AxisB" => "AxisY1/AxisX1/AxisB",
        "AxisC1" => "AxisZ1/AxisC1",
        "AxisC2" => "AxisX2/AxisZ2/AxisC2",
        "Base" => "",
        "AxisY1" or "AxisY2" or "AxisZ1" or "AxisX2" or "AxisZ2" => SwissImageNodes.XmlPath(stem[4..]),
        _ => throw new InvalidDataException("SWISS_CH_BINDING")
    };

    internal static void VerifyReferences(XmlElement root, string[]? stems)
    {
        var pending = (stems ?? []).ToHashSet(StringComparer.Ordinal);
        foreach (XmlAttribute link in root.SelectNodes(".//@*[local-name()='CHFileName']")!)
        {
            if (link.Name != "CHFileName" || link.NamespaceURI != "" || link.OwnerElement is not { Name: "ImageFile" } image)
                throw new InvalidDataException("SWISS_CH_BINDING");
            string stem = Path.GetFileNameWithoutExtension(link.Value);
            if (!pending.Remove(stem) || link.Value != $@"Images\{stem}.ch" ||
                image.GetAttribute("DefaultValue") != $@"Images\{stem}.osd")
                throw new InvalidDataException("SWISS_CH_BINDING");
        }
        if (pending.Count != 0) throw new InvalidDataException("SWISS_CH_BINDING");
    }

    internal static double[] ValidateOsd(byte[] osd, CancellationToken token)
    {
        if (osd.Length > ChWorker.OsdLimit) throw new McpException(ChWorker.InputError);
        var info = OsdExchange.Read(osd, token, out _);
        if (info.metadataOnly || info.surfaceVertices < 3 ||
            !AssemblyTools.IsRigid(info.matrixRowMajor, OsdRotationTolerance))
            throw new McpException(ChWorker.InputError);
        return info.matrixRowMajor;
    }

    internal static ChStream.Summary Verify(byte[] ch, double[] matrix, CancellationToken token, int? preset = 1, bool editorRoundoff = false)
    {
        try
        {
            if (ch.Length > ChWorker.ChLimit) throw new InvalidDataException();
            var geometry = new ChGeometry(matrix, editorRoundoff);
            var summary = ChStream.Read(ch, token, geometry);
            if ((preset.HasValue && summary.Mode != preset) || geometry.MatrixPending || summary.Hulls != geometry.Hulls.Count)
                throw new InvalidDataException();
            return summary;
        }
        catch (InvalidDataException) { throw new McpException("CH_INVALID"); }
    }

    internal static async Task<Result[]> Generate(StepImageDirectory output, string[] stems,
        IReadOnlyDictionary<string, byte[]> placed, CancellationToken token, int preset = 1, int maxHulls = 1)
    {
        var results = new List<Result>();
        foreach (string stem in stems)
        {
            byte[] osd = placed[stem];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            ChWorker.Output built;
            try { built = await Task.Run(() => ChWorker.Generate(osd, preset, timeout.Token, maxHulls), timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new McpException("CH_TIMEOUT"); }
            token.ThrowIfCancellationRequested();
            byte[] ch = built.Data;
            string hash = OsdTools.Hash(ch);
            output.Write(stem + ".ch", ch, hash);
            results.Add(new($"Images/{stem}.ch", OsdTools.Hash(osd), hash, built.Geometry, built.Approximation, built.FallbackReason));
        }
        return results.ToArray();
    }
}
