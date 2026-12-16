using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class RobotConfigurationTextTemplateTests
{
    [Fact]
    public void TextRoundTripsFixedAndDelimitedFieldsAndRejectsAmbiguousEncodings()
    {
        using var branches = JsonDocument.Parse("""
            [
              {"flips":{"flipA1":true,"flipA3":false,"flipA5":false},
               "template":["BEGIN\r\nR=",{"$field":"turn","width":3},";NOTE=",{"$field":"note"},
                           ";ECHO=",{"$field":"turn"},"\r\nEND"]},
              {"flips":{"flipA1":false,"flipA3":false,"flipA5":false},
               "template":["BEGIN\r\nR=000;NOTE=",{"$field":"note"},";ECHO=000\r\nEND"]}
            ]
            """);
        using var flips = JsonDocument.Parse("""{"flipA1":true,"flipA3":false,"flipA5":false}""");
        using var fields = JsonDocument.Parse("""{"turn":"017","note":"rough;ECHO=not an echo"}""");
        const string expected = "BEGIN\r\nR=017;NOTE=rough;ECHO=not an echo;ECHO=017\r\nEND";
        using var encoded = JsonDocument.Parse(RobotConfigurationTemplates.MapRobotControllerConfigurationText(
            "Synthetic", branches.RootElement, flips: flips.RootElement, fields: fields.RootElement));
        Assert.Equal(expected, encoded.RootElement.GetProperty("configuration").GetString());
        using var decoded = JsonDocument.Parse(RobotConfigurationTemplates.MapRobotControllerConfigurationText(
            "Synthetic", branches.RootElement, configuration: expected));
        Assert.True(decoded.RootElement.GetProperty("flips").GetProperty("flipA1").GetBoolean());
        Assert.Equal("017", decoded.RootElement.GetProperty("fields").GetProperty("turn").GetString());
        Assert.Equal("rough;ECHO=not an echo", decoded.RootElement.GetProperty("fields").GetProperty("note").GetString());

        using var conflicting = JsonDocument.Parse("""{"turn":"000","note":"rough"}""");
        string conflict = "BEGIN\r\nR=000;NOTE=rough;ECHO=000\r\nEND";
        Assert.Contains("more than one branch", Assert.Throws<McpException>(() =>
            RobotConfigurationTemplates.MapRobotControllerConfigurationText("Synthetic", branches.RootElement,
                configuration: conflict)).Message);
        Assert.Contains("more than one branch", Assert.Throws<McpException>(() =>
            RobotConfigurationTemplates.MapRobotControllerConfigurationText("Synthetic", branches.RootElement,
                flips: flips.RootElement, fields: conflicting.RootElement)).Message);

        using var unbounded = JsonDocument.Parse("""
            [{"flips":{"flipA1":true,"flipA3":false,"flipA5":false},
              "template":[{"$field":"left"},"|",{"$field":"right"}]}]
            """);
        using var values = JsonDocument.Parse("""{"left":"a|b","right":"c"}""");
        Assert.Contains("more than one field decomposition", Assert.Throws<McpException>(() =>
            RobotConfigurationTemplates.MapRobotControllerConfigurationText("Synthetic", unbounded.RootElement,
                configuration: "a|b|c")).Message);
        Assert.Contains("more than one field decomposition", Assert.Throws<McpException>(() =>
            RobotConfigurationTemplates.MapRobotControllerConfigurationText("Synthetic", unbounded.RootElement,
                flips: flips.RootElement, fields: values.RootElement)).Message);
    }
}
