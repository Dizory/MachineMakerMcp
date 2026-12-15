using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SwissHomeFrameTests
{
    [Theory]
    [InlineData("19.0.0.5")]
    [InlineData("20.0.1.7")]
    public void ReadbackNeedsExplicitCoreEvidenceAndSharedAxes(string version)
    {
        string workspace = Path.GetFullPath("synthetic-worker");
        SwissNative.ReadBack Parse(SwissNative.ReadBack data) => SwissWorker.ParseReceipt(
            JsonSerializer.Serialize(new SwissWorker.Receipt(Path.Combine(workspace, "machine"),
                "test", "example", data, new(MillingInventory.Version, []))), workspace).ReadBack;

        var holders = new SwissNative.HolderReadback(0, 6,
            new(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true),
            new(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true));
        static SwissChainNode Linear(string name, double home, double design, double[] direction) =>
            new(Guid.NewGuid().ToString(), name, name, "Linear", null,
                new("mm", -50, 50, true, home, design, 1, false, "Continues", direction));
        SwissChainNode[] path = [
            new(Guid.NewGuid().ToString(), "Base", null, "Unset", null, null),
            Linear("Y1", 10, 4, [0,1,0]), Linear("X1", -2, 1, [1,0,0])];
        double[] pose = [1,0,0,-3, 0,1,0,6, 0,0,1,0, 0,0,0,1];
        var chains = new SwissChains(path, [.. path], [], []);
        var legacy = new SwissNative.ReadBack(version, true, true, holders, chains, pose);
        Assert.False(SwissHomeFrame.Confirmed(Parse(legacy)));
        var pinned = legacy with { HomeCoreSha256 = EditorBuild.CoreEe2cac };
        var accepted = Parse(pinned);
        Assert.True(SwissHomeFrame.Confirmed(accepted));
        Assert.Equal(pose, accepted.X1ToBaseAtReadback);

        void Reject(SwissNative.ReadBack invalid) =>
            Assert.Equal("SWISS_READBACK_FAILED", Assert.Throws<McpException>(() => Parse(invalid)).Message);
        Reject(pinned with { HomeCoreSha256 = new string('0', 64) });
        Reject(pinned with { X1ToBaseAtReadback = null });
        Reject(pinned with { KinematicChains = null });
        Reject(pinned with { KinematicChains = chains with { Lathe7 = [path[0], path[2], path[1]] } });
        chains.Axial11[1] = path[1] with { Connection = "Fixed" };
        Reject(pinned);
        chains.Axial11[1] = path[1] with { Guid = Guid.NewGuid().ToString() };
        Reject(pinned);
        chains.Axial11[1] = path[1] with { Joint = path[1].Joint! with { Home = 8 } };
        Reject(pinned);
    }

    public sealed record Place(object Owner, Link? Connection = null);
    public sealed record Link(Place Parent);
    public sealed class Node(object owner, object parent)
    {
        public string GUID { get; } = Guid.NewGuid().ToString();
        public object Owner { get; } = owner;
        public Place Connected { get; } = new(owner, new(new(parent)));
        public Place? First { get; set; }
        public object GetParent() => parent;
        public Place GetIncomingConnectionPlace(bool connected) => connected ? Connected : First ?? Connected;
    }

    [Fact]
    public void RecursionAndJointLookupMustUseSameInlet()
    {
        object machine = new(), parent = new();
        var child = new Node(machine, parent);
        Assert.True(SwissHomeFrame.Connected(machine, child, parent, child.GUID));
        Assert.False(SwissHomeFrame.Connected(machine, child, new object(), child.GUID));
        Assert.False(SwissHomeFrame.Connected(new object(), child, parent, child.GUID));
        child.First = new(child);
        Assert.False(SwissHomeFrame.Connected(machine, child, parent, child.GUID));
    }
}
