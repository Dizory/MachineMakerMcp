namespace MachineMakerMcp.Tests;

public sealed class RobotTcpTests
{
    [Fact]
    public void ValidatesNativeRotationArityAndQuaternionMagnitude()
    {
        var job = new RobotTcpWorker.Job("AIMRobotTemplate", [10, 20, 30], [0, 0, 1], 12, null);

        RobotTcpWorker.Validate(job, "deg");
        Assert.Throws<InvalidDataException>(() => RobotTcpWorker.Validate(job, "quaternion"));
        Assert.Throws<InvalidDataException>(() => RobotTcpWorker.Validate(job with { Rotation = [0, 0, 0, 0] }, "quaternion"));
        RobotTcpWorker.Validate(job with { Rotation = [0, 0, 0, 1] }, "quaternion");
    }
}
