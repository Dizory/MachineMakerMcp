using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class KinematicLawTests
{
    [Fact]
    public void EvaluatesLawsAndBoundsMotionWithinTheSourceInterval()
    {
        static KinematicLaw Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            return KinematicLaw.Parse(document.RootElement, "drive.law");
        }

        var table = Parse("""{"type":"table","points":[[-2,1],[0,5],[2,3]]}""");
        Assert.Equal("table", table.Definition.GetProperty("type").GetString());
        Assert.Equal(3d, table.Evaluate(-1));
        Assert.Equal((3d, 5d), table.Range(-1, 1));
        Assert.Equal(2d, table.MaxSlope(-1, 1));
        Assert.Throws<McpException>(() => table.Evaluate(3));

        var sine = Parse("""{"type":"sine","amplitude":2,"frequency":-2,"phaseDeg":30,"offset":1}""");
        Assert.True(sine.IsSine);
        Assert.Equal(-2d, sine.Frequency);
        Assert.Equal(2d, sine.Amplitude);
        Assert.Equal(90d, sine.AngleAt(-30));
        Assert.Equal(3d, sine.Evaluate(-30), 12);
        var sineRange = sine.Range(-60, 0);
        Assert.Equal(2d, sineRange.Min, 12);
        Assert.Equal(3d, sineRange.Max, 12);
        Assert.Equal(2 * 2 * Math.PI / 180, sine.MaxSlope(-60, 0), 12);

        var polynomial = Parse("""{"type":"polynomial","coefficients":[1,0,-1,0.25]}""");
        Assert.Equal(0.25, polynomial.Evaluate(1), 12);
        var range = polynomial.Range(-1, 1);
        Assert.True(range.Min <= -0.25 && range.Max >= 1);
        Assert.True(polynomial.MaxSlope(-1, 1) >= 2.75);
        var quadratic = Parse("""{"type":"polynomial","coefficients":[0.91,0.6,-1]}""");
        Assert.Equal(1d, quadratic.Range(0, 1).Max, 14);
        var cubic = Parse("""{"type":"polynomial","coefficients":[0,0.36,0.6,-1]}""");
        Assert.Equal(0.216, cubic.Range(0, 1).Max, 14);
        Assert.Throws<McpException>(() => Parse("""{"type":"polynomial","coefficients":[1e999]}"""));
    }
}
