namespace MachineMakerMcp;

// The inspected, non-virtual GetNodeRealWorldD(node, null) path uses the loaded
// movable joint's Home at each level. No such claim for a different build or tree.
internal static class SwissHomeFrame
{
    private static readonly Guid ModuleId = new("04b5a5ef-9b5c-49a0-85e9-63129f9d04ae");

    internal static string? Confirm(MachineCoreHost host, object mechanism, object x1,
        SwissChains chains, SwissRelativeFrame frames)
    {
        if (host.VerifiedCoreSha256 != EditorBuild.CoreEe2cac ||
            mechanism.GetType() != host.Core(MachineCoreHost.Model + "Mechanisms.SwissType2FBMachine") ||
            mechanism.GetType().Module.ModuleVersionId != ModuleId || !SharedPath(chains)) return null;

        object root = ((dynamic)mechanism).BaseNode;
        object? y1 = ((dynamic)x1).GetParent();
        // An outgoing place on a root with no incoming place may omit its Location.
        if (y1 == null || !ReferenceEquals((object)((dynamic)root).Owner, mechanism) ||
            !frames.World(root).AsSpan().SequenceEqual([1d,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1])) return null;
        return Connected(mechanism, y1, root, chains.Lathe7[1].Guid) &&
            Connected(mechanism, x1, y1, chains.Lathe7[2].Guid) ? host.VerifiedCoreSha256 : null;
    }

    internal static bool Connected(object mechanism, object child, object parent, string guid)
    {
        dynamic node = child;
        // Parent recursion uses the first inlet, pose evaluation the first connected one.
        dynamic inlet = node.GetIncomingConnectionPlace(true);
        return inlet is not null && (string)node.GUID == guid && ReferenceEquals((object)node.Owner, mechanism) &&
            ReferenceEquals((object)inlet, (object)node.GetIncomingConnectionPlace(false)) &&
            ReferenceEquals((object)inlet.Connection.Parent.Owner, parent) &&
            ReferenceEquals((object)node.GetParent(), parent);
    }

    internal static bool Confirmed(SwissNative.ReadBack data) =>
        data.HomeCoreSha256 == EditorBuild.CoreEe2cac && data.X1ToBaseAtReadback != null &&
        data.KinematicChains is { } chains && SharedPath(chains);

    private static bool SharedPath(SwissChains chains)
    {
        static bool Linear(SwissChainNode? n, string axis) =>
            n is { Connection: "Linear", Joint: { Units: "mm" } j } &&
            n.Axis == axis && n.Role == axis && double.IsFinite(j.Home) && double.IsFinite(j.Design);
        static bool Path(SwissChainNode[] path) =>
            path is [{ Role: "Base", Joint: null }, var y, var x, ..] && Linear(y, "Y1") && Linear(x, "X1");
        if (!Path(chains.Lathe7) || !Path(chains.Axial11)) return false;
        var ids = new HashSet<Guid>();
        for (int i = 0; i < 3; i++)
        {
            var a = chains.Lathe7[i];
            var b = chains.Axial11[i];
            if (!Guid.TryParse(a.Guid, out var id) || id == Guid.Empty || !ids.Add(id) ||
                a.Guid != b.Guid || a.Joint?.Home != b.Joint?.Home || a.Joint?.Design != b.Joint?.Design)
                return false;
        }
        return true;
    }
}
