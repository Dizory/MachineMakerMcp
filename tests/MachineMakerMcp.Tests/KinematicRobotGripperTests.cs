using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp.Tests;

public sealed class KinematicRobotGripperTests
{
    [Fact]
    public async Task PublishesNativeSpotAxesWithSharedClampAndRetainsCalibratedTcp()
    {
        using var recipe = JsonDocument.Parse("""
            {"id":"Parallel","address":"GRIP","travel":10,"closedGap":8,"jawSize":[4,6,8],
             "clampId":3,"tcp":{"number":1,"origin":[0,0,20]}}
            """);
        var source = StepImageDirectory.CreateKinematicDraft();
        using var generated = JsonDocument.Parse(await OsdTools.GenerateParallelGripper(recipe.RootElement));
        string? patch = null;
        string? draft = null;
        try
        {
            byte[] xml = Encoding.UTF8.GetBytes("""
                <SCCollection ID="">
                  <SCType ID="Robot" Type="AbstractArticulatedRobot" Caption="Robot" Enabled="True">
                    <GUID DefaultValue="{A984B35C-6726-4340-AEC8-C43D51F142B7}"/><Name DefaultValue="Robot"/><Group DefaultValue="Robot"/>
                    <MachineStateParameters/>
                    <Schema>
                      <SCType ID="Flange" Type="TMachineNode">
                        <SCType ID="ToolBlockSelector" Type="TMachineNode">
                          <SCType ID="Connector" Type="TMachineNode" IsConnector="True">
                            <SCType ID="Effector" Type="GenericToolBlock" IsDynamicTools="False">
                              <SCType ID="Slots" Type="AxesWrapper"/>
                              <SCType ID="StaticTCP" Type="GenericToolWrapper">
                                <SCType ID="Holder" Type="TMillToolHolder"/>
                                <ToolData>
                                  <X DefaultValue="0"/><Y DefaultValue="0"/><Z DefaultValue="20"/>
                                  <R1 DefaultValue="0"/><R2 DefaultValue="0"/><R3 DefaultValue="0"/>
                                  <ToolID DefaultValue="Holder"/>
                                </ToolData>
                              </SCType>
                            </SCType>
                          </SCType>
                        </SCType>
                      </SCType>
                    </Schema>
                  </SCType>
                </SCCollection>
                """);
            string hash = OsdTools.Hash(xml);
            source.Write("robot.xml", xml, hash);
            using var response = JsonDocument.Parse(await OsdTools.AttachRobotParallelGripper(
                Path.Combine(source.Path, "robot.xml"), hash, "Effector", generated.RootElement,
                JsonSerializer.SerializeToElement(new { })));
            var definition = response.RootElement.GetProperty("draftArguments").GetProperty("definition");
            patch = Path.GetDirectoryName(definition.GetProperty("template").GetProperty("path").GetString());
            using var exported = JsonDocument.Parse(await OsdTools.CreateKinematicDraft(definition));
            draft = exported.RootElement.GetProperty("folder").GetString();
            var result = XDocument.Load(exported.RootElement.GetProperty("path").GetString()!);
            var nodes = result.Descendants("SCType").ToLookup(node => (string?)node.Attribute("ID"));
            var jaws = nodes["Slots"].Single().Elements("SCType").ToArray();
            Assert.Equal(2, jaws.Length);
            Assert.Equal("1", Value(jaws[0].Element("Direction")!.Element("X")!));
            Assert.Equal("-1", Value(jaws[1].Element("Direction")!.Element("X")!));
            string parameter = Value(jaws[0].Element("ParameterName")!)!;
            Assert.Equal(parameter, Value(jaws[1].Element("ParameterName")!));
            var group = nodes[parameter].Single().Element("Group")!;
            Assert.Equal("True", (string?)group.Attribute("IsClamp"));
            Assert.Equal("3", (string?)group.Attribute("DefaultClampID"));
            Assert.Equal("20", Value(nodes["StaticTCP"].Single().Element("ToolData")!.Element("Z")!));
            Assert.Equal("True", Value(nodes["Holder"].Single().Element("SupportedToolTypes")!.Element("Gripper")!));
            Assert.All(jaws, jaw => Assert.True(File.Exists(Path.Combine(draft!,
                Value(jaw.Element("ImageFile")!)!))));
        }
        finally
        {
            source.Cleanup();
            if (patch != null) Directory.Delete(patch, recursive: true);
            if (draft != null) Directory.Delete(draft, recursive: true);
            var jaw = generated.RootElement.GetProperty("definition").GetProperty("nodes")[2];
            string? generatedFolder = Path.GetDirectoryName(jaw.GetProperty("image").GetProperty("path").GetString());
            if (generatedFolder != null) Directory.Delete(generatedFolder, recursive: true);
        }

        static string? Value(XElement node) => (string?)node.Attribute("DefaultValue");
    }
}
