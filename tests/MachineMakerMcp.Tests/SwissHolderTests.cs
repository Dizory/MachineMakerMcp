namespace MachineMakerMcp.Tests;

public class SwissHolderTests
{
    private static readonly SwissNative.HolderReadback Expected = new(
        0,
        6,
        new SwissNative.Holder(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true),
        new SwissNative.Holder(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true));

    [Theory]
    [InlineData(0, 6, true)]
    [InlineData(1, 6, true)]
    [InlineData(-1, 6, false)]
    [InlineData(0, 5, false)]
    [InlineData(0, 7, false)]
    public void ReadbackChecksSocketAndToolBlockCounts(
        int socketNodeCount, int toolBlockCount, bool isValid)
    {
        var readback = Expected with
        {
            SocketNodeCount = socketNodeCount,
            ToolBlockCount = toolBlockCount
        };

        Assert.Equal(isValid, readback.IsValid());
    }

    [Theory]
    [InlineData(nameof(SwissNative.Holder.Number))]
    [InlineData(nameof(SwissNative.Holder.Axis))]
    [InlineData(nameof(SwissNative.Holder.Block))]
    [InlineData(nameof(SwissNative.Holder.NodeType))]
    [InlineData(nameof(SwissNative.Holder.Connection))]
    [InlineData(nameof(SwissNative.Holder.Enabled))]
    public void ReadbackRejectsAnyIncorrectHolderField(string field)
    {
        var wrongX1Turn = ChangeField(Expected.X1Turn, field);
        var wrongBTools1 = ChangeField(Expected.BTools1, field);

        Assert.False((Expected with { X1Turn = wrongX1Turn }).IsValid());
        Assert.False((Expected with { BTools1 = wrongBTools1 }).IsValid());
    }

    [Fact]
    public void ReadbackRejectsEitherMissingHolder()
    {
        Assert.False((Expected with { X1Turn = null! }).IsValid());
        Assert.False((Expected with { BTools1 = null! }).IsValid());
    }

    private static SwissNative.Holder ChangeField(SwissNative.Holder holder, string field) =>
        field switch
        {
            nameof(SwissNative.Holder.Number) => holder with { Number = holder.Number + 1 },
            nameof(SwissNative.Holder.Axis) => holder with { Axis = "Y1" },
            nameof(SwissNative.Holder.Block) => holder with { Block = "X1DriveBlockNode" },
            nameof(SwissNative.Holder.NodeType) => holder with { NodeType = "SocketNode" },
            nameof(SwissNative.Holder.Connection) => holder with { Connection = "Movable" },
            nameof(SwissNative.Holder.Enabled) => holder with { Enabled = false },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null)
        };
}
