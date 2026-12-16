namespace MachineMakerMcp;

internal static class SwissHomeFrame
{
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
        (data.Source == SwissNative.BuiltIn && data.HomeCoreSha256 == null && data.EditorVersion == null ||
         data.Source == null && data.HomeCoreSha256 == EditorBuild.CoreEe2cac) &&
        data.X1ToBaseAtReadback is { } matrix && AssemblyTools.IsRigid(matrix) &&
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
