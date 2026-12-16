using System.Text.Json;

namespace MachineMakerMcp.Tests;

public sealed class ConveyorTests
{
    [Fact]
    public void WorkerInputPreservesSectionGeometryAndRejectsUnsupportedVersions()
    {
        using var input = typeof(ConveyorTests).Assembly.GetManifestResourceStream("kinematics.conveyor.json")!;
        using var document = JsonDocument.Parse(input);
        var job = new ConveyorWorker.Job("Sectional conveyor", document.RootElement);
        ConveyorWorker.Validate(job);
        var transported = JsonSerializer.Deserialize<ConveyorWorker.Job>(JsonSerializer.Serialize(job))!;
        Assert.True(JsonElement.DeepEquals(job.Definition, transported.Definition));
        Assert.Equal(75, transported.Definition.GetProperty("sections")[1].GetProperty("rollerPitch").GetInt32());

        using var unsupported = JsonDocument.Parse("""{"version":2,"sections":[{}]}""");
        Assert.Equal(ConveyorWorker.InputError, Assert.Throws<InvalidDataException>(() =>
            ConveyorWorker.Validate(job with { Definition = unsupported.RootElement })).Message);
    }
}
