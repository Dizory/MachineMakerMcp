namespace MachineMakerMcp;

internal static partial class KinematicStepRebind
{
    private sealed record Occurrence(string NodeId, int NamePath, string Path, string Sha256);

    private sealed class Package(Occurrence[] occurrences, HashSet<int> uniqueNamePaths)
    {
        internal readonly Dictionary<string, Occurrence> ByFile = occurrences.ToDictionary(o => o.Path, StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string, Occurrence> ByNode = occurrences.ToDictionary(o => o.NodeId, StringComparer.Ordinal);
        internal readonly Dictionary<int, Occurrence[]> ByNamePath = occurrences.Where(o => o.NamePath != 0)
            .GroupBy(o => o.NamePath).ToDictionary(group => group.Key, group => group.ToArray());
        internal readonly HashSet<int> UniqueNamePaths = uniqueNamePaths;
        private readonly Dictionary<string, OsdExchange.Summary> images = new(StringComparer.Ordinal);

        internal async Task<OsdExchange.Summary> Image(Occurrence occurrence, CancellationToken token)
        {
            if (images.TryGetValue(occurrence.NodeId, out var known)) return known;
            string local = ResolveLocalPath(occurrence.Path, "KINEMATIC_STEP_REBIND_OSD");
            byte[] data = await LocalSnapshot.Read(local, "KINEMATIC_STEP_REBIND_OSD", token, StepWorker.ImageLimit);
            if (OsdTools.Hash(data) != occurrence.Sha256) throw Error(occurrence.NodeId, "OSD SHA-256 differs from the manifest");
            try
            {
                var summary = OsdExchange.Read(data, token, out _);
                images.Add(occurrence.NodeId, summary);
                return summary;
            }
            catch (InvalidDataException)
            {
                throw Error(occurrence.NodeId, "invalid OSD");
            }
        }
    }

    private static async Task<Package> ReadPackage(string path, string pin,
        Dictionary<(int Parent, string Name), int> pathIds, CancellationToken token)
    {
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".mm.json", StringComparison.OrdinalIgnoreCase))
            throw Error("manifestPath", "expected a local .mm.json file");
        string local = ResolveLocalPath(path, "KINEMATIC_STEP_REBIND_MANIFEST");
        byte[] raw = await LocalSnapshot.Read(local, "KINEMATIC_STEP_REBIND_MANIFEST", token, StepWorker.ManifestLimit);
        var manifest = AssemblyTools.ParsePinnedManifest(raw, pin);
        var step = AssemblyTools.CheckStepManifest(raw, confirmed: manifest.Units == "mm");
        if (step.Diagnostics != 0 || step.Images.Count == 0 || step.Occurrences.Length != step.Images.Count)
            throw Error("manifest", "expected a complete conversion with one OSD per model occurrence");

        string folder = Path.GetDirectoryName(local)!;
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        var occurrences = new List<Occurrence>();
        foreach (var node in manifest.Nodes)
        {
            token.ThrowIfCancellationRequested();
            int parent = node.Parent == null ? -1 : names[node.Parent];
            int name = 0;
            // Intern full sequences of names across both manifests. IDs only locate parents within each manifest.
            if (parent != 0 && !string.IsNullOrWhiteSpace(node.Name))
            {
                var key = (parent, node.Name);
                if (!pathIds.TryGetValue(key, out name)) pathIds.Add(key, name = pathIds.Count + 1);
            }
            names.Add(node.Id, name);
            if (node.Model != null)
                occurrences.Add(new(node.Id, name, Path.Combine(folder, node.Model), step.Images[node.Model]));
        }
        var unique = names.Values.Where(path => path != 0).GroupBy(path => path)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet();
        return new Package(occurrences.ToArray(), unique);
    }

    private static string ResolveLocalPath(string path, string code)
    {
        try { return LocalSnapshot.LocalPath(path, code + "_PATH"); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { throw Error(code, "file not found"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw Error(code, "local path could not be opened"); }
    }
}
