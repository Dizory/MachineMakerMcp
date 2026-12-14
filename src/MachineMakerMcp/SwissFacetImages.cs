using System.Security.Cryptography;

namespace MachineMakerMcp;

// Each branch has one rigid local pose. Keep its triangle order independent
// of the order in which the user supplied the bindings.
internal sealed class SwissFacetImages
{
    internal sealed record Image(string Branch, string ParentId, string File, string Sha256, int Size,
        int TriangleCount, double[] LocalMatrixRowMajor);
    internal sealed record Occurrence(int[] Path, string NodeId, string Model, string SourceImageSha256,
        string Branch, string File, int FirstTriangle, int TriangleCount);

    internal List<Image> Images { get; } = [];
    internal Occurrence[] Occurrences { get; }
    internal Dictionary<string, byte[]> Contents { get; } = new(StringComparer.Ordinal);

    private SwissFacetImages(int count) => Occurrences = new Occurrence[count];

    internal static SwissFacetImages Build(SwissTools.StepLocalPlan plan, IReadOnlyList<StepSession.FacetFile> files,
        IReadOnlyDictionary<string, byte[]> contents, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (files.Count != plan.Placements.Length || files.Count is < 1 or > StepFacets.MaxParts)
            throw new InvalidDataException("Invalid STEP facet count.");

        var output = new SwissFacetImages(files.Count);
        int assigned = 0;
        foreach (var (branch, parent) in new[] { ("fixed", "AxisX1"), ("rotating", "AxisB") })
        {
            string name = parent + ".osd";
            double[]? local = null;
            int first = 0;
            var inputs = new List<byte[]>();
            for (int i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var placement = plan.Placements[i];
                if (placement.Branch != branch) continue;

                var file = files[i];
                local ??= placement.LocalMatrixRowMajor;
                if (placement.ParentId != parent || !placement.LocalMatrixRowMajor.AsSpan().SequenceEqual(local) ||
                    placement.Model != file.File || placement.Sha256 != file.Sha256 ||
                    !contents.TryGetValue(file.File, out var bytes))
                    throw new InvalidDataException("Inconsistent STEP placement.");

                inputs.Add(bytes);
                output.Occurrences[i] = new(file.Path, placement.NodeId, file.File, file.Sha256,
                    branch, name, first, file.TriangleCount);
                first += file.TriangleCount;
                assigned++;
            }

            if (local == null) continue;
            var image = StepFacetImage.Combine(inputs, local, token);
            string hash = Convert.ToHexStringLower(SHA256.HashData(image));
            output.Contents.Add(name, image);
            output.Images.Add(new(branch, parent, name, hash, image.Length, first, local));
        }

        if (assigned != files.Count) throw new InvalidDataException("Missing STEP facet assignment.");
        return output;
    }
}
