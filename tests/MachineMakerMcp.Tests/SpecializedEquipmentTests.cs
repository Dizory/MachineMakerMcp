using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp.Tests;

public sealed class SpecializedEquipmentTests
{
    [Theory]
    [InlineData("FixedObject")]
    [InlineData("FixedTable")]
    public async Task PublishesAndReopensStaticEquipment(string mechanism)
    {
        var definition = Data("""{"name":"Synthetic","nodes":[{"id":"Base","kind":"base"}]}""");
        JsonElement setup = mechanism == "FixedTable"
            ? Data("""{"id":"Accessory","parent":"Base","mechanism":"FixedTable","surface":{"origin":[0,0,20]},"holder":{"id":"Fixture","number":1}}""")
            : Data("""{"id":"Accessory","parent":"Base","mechanism":"FixedObject","origin":[10,0,0]}""");
        var generated = Data(OsdTools.GenerateStaticEquipment(definition, setup));
        var output = generated.GetProperty("definition");
        KinematicTree.ForPreview(output, out var xml);
        var body = xml.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "Accessory");
        Assert.Equal("TMachineNode", (string?)body.Attribute("Type"));
        Assert.Equal(mechanism, (string?)body.Elements("SCType").Single(e =>
            (string?)e.Attribute("ID") == "MechanismType").Attribute("DefaultValue"));
        if (mechanism == "FixedTable")
            Assert.Contains(body.Elements("SCType"), e => (string?)e.Attribute("ID") == "ConnectorBlockFixture");

        var draft = Data(await OsdTools.CreateKinematicDraft(output, editorReady: true));
        string path = draft.GetProperty("path").GetString()!;
        try
        {
            var reopened = Data(await OsdTools.ReopenKinematicDraft(path, draft.GetProperty("sourceSha256").GetString()!));
            Assert.Equal("mm.reopen/1", reopened.GetProperty("schema").GetString());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void ChecksClockedPatternsAndRatingOnExchangeBranches()
    {
        var modules = Data("""
            [{"namespace":"Host","definition":{"name":"Host","nodes":[{"id":"Base","kind":"base"}]},
              "addresses":{},"connectors":[{"id":"Seat","node":"Base","role":"out","kind":"fixture","activeModule":null}]},
             {"namespace":"Module","definition":{"name":"Module","nodes":[{"id":"Base","kind":"base"}]},
              "addresses":{},"connectors":[{"id":"Foot","node":"Base","role":"in","kind":"fixture"}],
              "connection":{"host":"Host:Seat","mount":"Foot"},"rotation":[0,0,90]}]
            """);
        const string constraint = """
            [{"host":"Host:Seat","module":"Module","hostHoles":[[0,10],[-5,0]],"moduleHoles":[[10,0],[0,5]],
              "fitToleranceMm":0.001,"seatToleranceMm":0.001,"angleToleranceDeg":0.01,
              "payloadKg":12,"maxPayloadKg":15}]
            """;
        var result = Data(OsdTools.AssembleCheckedEquipmentCell("Synthetic", "Milling", modules, Data(constraint)));
        Assert.Single(result.GetProperty("mountingChecks").EnumerateArray());
        var wrongFit = Assert.Throws<McpException>(() => OsdTools.AssembleCheckedEquipmentCell("Synthetic", "Milling",
            modules, Data(constraint.Replace("[-5,0]", "[-4,0]"))));
        Assert.Contains("no unique counterpart", wrongFit.Message);
        var overweight = Assert.Throws<McpException>(() => OsdTools.AssembleCheckedEquipmentCell("Synthetic", "Milling",
            modules, Data(constraint.Replace("maxPayloadKg\":15", "maxPayloadKg\":11"))));
        Assert.Contains("rated payload exceeded", overweight.Message);
    }

    [Fact]
    public void RigidEffectorRetainsCalibratedTcpInNativeSelector()
    {
        var document = System.Xml.Linq.XDocument.Parse("""
            <SCCollection><SCType Type="AbstractArticulatedRobot"><Schema>
              <SCType ID="ToolBlockSelector" Type="TMachineNode">
                <SCType ID="Connector" Type="TMachineNode" IsConnector="True">
                  <SCType ID="Tool" Type="GenericToolBlock">
                    <SCType ID="Wrapper" Type="GenericToolWrapper">
                      <SCType ID="Holder" Type="TMillToolHolder"/>
                      <ToolData><ToolID DefaultValue="Holder"/><X DefaultValue="1"/><Y DefaultValue="2"/>
                        <Z DefaultValue="20"/><R1 DefaultValue="0"/><R2 DefaultValue="1"/><R3 DefaultValue="0"/>
                      </ToolData>
                    </SCType>
                  </SCType>
                </SCType>
              </SCType>
            </Schema></SCType></SCCollection>
            """);
        var tcp = document.Descendants("ToolData").Single().ToString();
        var body = Data("""{"path":"synthetic.osd","sha256":"synthetic"}""");
        var bindings = KinematicRobotEffector.AttachRigid(document, "Tool", body, Data("{}"));
        Assert.NotNull(bindings["Tool"]);
        Assert.Equal(tcp, document.Descendants("ToolData").Single().ToString());
        var type = document.Descendants("SCType").Single(e => (string?)e.Attribute("ID") == "MechanismType");
        Assert.Equal("EndEffector", (string?)type.Attribute("DefaultValue"));
    }

    private static JsonElement Data(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
