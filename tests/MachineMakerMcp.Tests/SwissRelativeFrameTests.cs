using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public class SwissRelativeFrameTests
{
    [Fact]
    public void ReadbackUsesOneSnapshotPerNodeAcrossBothDirections()
    {
        var basis = new object();
        var node = new object();
        int calls = 0;
        var frames = new SwissRelativeFrame(item =>
        {
            calls++;
            double x = ReferenceEquals(item, basis) ? 4 : 9;
            return new double[,] { { 1, 0, 0, x }, { 0, 1, 0, 0 }, { 0, 0, 1, 0 }, { 0, 0, 0, 1 } };
        });
        Assert.Equal(5, frames.RelativeTo(basis, node)[3]);
        Assert.Equal(-5, frames.RelativeTo(node, basis)[3]);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void WorkerAcceptsOldReceiptAndOnlyRigidReadbackMatrices()
    {
        var workspace = Path.GetFullPath("synthetic-worker");
        var holders = new SwissNative.HolderReadback(0, 6,
            new(7, "X1", "X1TurnBlockNode", "ToolHolderNode", "Fixed", true),
            new(11, "B", "BTools1BlockNode", "ToolHolderNode", "Fixed", true));
        string Receipt(double[]? matrix) => JsonSerializer.Serialize(new SwissWorker.Receipt(
            Path.Combine(workspace, "machine"), "test", "example",
            new("19.0.0.5", true, true, holders, new([], [], [], []), matrix),
            new(MillingInventory.Version, [])));

        var legacy = Receipt(null);
        Assert.DoesNotContain("X1ToBase", legacy);
        Assert.Null(SwissWorker.ParseReceipt(legacy, workspace).ReadBack.X1ToBaseAtReadback);
        var pose = Identity();
        pose[7] = 17.25;
        var text = Receipt(pose);
        Assert.Equal(pose, SwissWorker.ParseReceipt(text, workspace).ReadBack.X1ToBaseAtReadback);
        Assert.Throws<JsonException>(() => SwissWorker.ParseReceipt(
            text.Replace("X1ToBaseAtReadback", "X1ToBaseAtHome"), workspace));
        pose[0] = -1;
        var error = Assert.Throws<McpException>(() => SwissWorker.ParseReceipt(Receipt(pose), workspace));
        Assert.Equal("SWISS_READBACK_FAILED", error.Message);
    }

    [Fact]
    public void ComputeExpressesNodePoseInRotatedAndTranslatedBasis()
    {
        double[] basisToWorld =
        [
            0, -1, 0, 3,
            1, 0, 0, 7,
            0, 0, 1, -2,
            0, 0, 0, 1
        ];
        double[] nodeToWorld =
        [
            1, 0, 0, 8,
            0, 0, -1, 4,
            0, 1, 0, 6,
            0, 0, 0, 1
        ];
        double[] expected =
        [
            0, 0, -1, -3,
            -1, 0, 0, -5,
            0, 1, 0, 8,
            0, 0, 0, 1
        ];

        Assert.Equal(expected, SwissRelativeFrame.Compute(basisToWorld, nodeToWorld));
        Assert.Equal(Identity(), SwissRelativeFrame.Compute(basisToWorld, basisToWorld));
    }

    [Theory]
    [InlineData(0, 2)] // Scale
    [InlineData(0, -1)] // Reflection
    [InlineData(1, 1)] // Shear
    [InlineData(12, 1)] // Non-affine last row
    [InlineData(3, double.NaN)]
    [InlineData(7, double.PositiveInfinity)]
    public void ComputeRejectsInvalidMatricesInEitherArgument(int index, double value)
    {
        var invalid = Identity();
        invalid[index] = value;

        AssertFrameMismatch(invalid, Identity());
        AssertFrameMismatch(Identity(), invalid);
    }

    [Fact]
    public void ComputeRejectsIncorrectMatrixLength()
    {
        AssertFrameMismatch(Identity()[..15], Identity());
        AssertFrameMismatch(Identity(), new double[17]);
    }

    [Fact]
    public void ComputeRejectsOverflowInRelativeTranslation()
    {
        var basisToWorld = Identity();
        basisToWorld[3] = -double.MaxValue;
        var nodeToWorld = Identity();
        nodeToWorld[3] = double.MaxValue;

        AssertFrameMismatch(basisToWorld, nodeToWorld);
    }

    private static double[] Identity() =>
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1
    ];

    private static void AssertFrameMismatch(double[] basisToWorld, double[] nodeToWorld)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            SwissRelativeFrame.Compute(basisToWorld, nodeToWorld));
        Assert.Equal("SWISS_FRAME_MISMATCH", error.Message);
    }
}
