using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal sealed partial class AssemblyArchive
{
    // Use the scheme writer's validated state, command text and rule identities.
    private static string[] ApplyArchiveMotion(XElement root, XElement scheme, JsonElement definition, string[] schemeOnly)
    {
        var remaining = schemeOnly.Where(s => s is not ("leads" or "toolChange")).ToList();
        if (definition.TryGetProperty("toolChange", out var change))
        {
            var settings = root.Element(AssemblyNs + "AssemblySettings")!;
            string state = (string?)scheme.Element("ToolChangeMachineState")?.Attribute("DefaultValue")
                ?? throw Error("TOOL_CHANGE_STATE");
            settings.SetElementValue(SettingsNs + "ToolChangeMachineState", state);
            if (change.TryGetProperty("outputMode", out var output))
                settings.SetElementValue(SettingsNs + "ToolChangeOutputMode", output.GetString());
            if (change.TryGetProperty("mode", out _)) remaining.Add("toolChange.mode");
            SortArchiveSettings(settings);
        }
        if (definition.TryGetProperty("leads", out var rules))
        {
            var leads = scheme.Element("Leads");
            SetList("Approach", "ApproachCommands");
            SetList("Return", "ReturnCommands");
            root.Element(AssemblyNs + "HeavyAxes")!.Value =
                (string?)leads?.Element("MotionPlannerOptions")?.Element("HeavyAxes")?.Attribute("DefaultValue") ?? "";
            root.Element(AssemblyNs + "LeadsEditedManually")!.SetValue(
                rules.TryGetProperty("approach", out _) || rules.TryGetProperty("retract", out _));

            void SetList(string kind, string group)
            {
                var target = root.Element(AssemblyNs + (kind + "LeadList"))!;
                int serial = 0;
                foreach (var rule in leads?.Element(group)?.Element("SCArray")?.Elements("Rule") ?? [])
                {
                    target.Add(new XElement(SettingsNs + (kind + "Lead"),
                        new XAttribute(References + "Id", kind + "Lead" + ++serial),
                        new XElement(SettingsNs + "Command", rule.Element("Command")!.Value),
                        new XElement(SettingsNs + "Name", rule.Element("Name")!.Value),
                        new XElement(SettingsNs + "RuleID", rule.Element("RuleID")!.Value)));
                }
            }
        }
        return remaining.ToArray();
    }

    private static object DescribeArchiveMotion(XElement root)
    {
        var settings = Child(root, "AssemblySettings");
        object[] Commands(string name) => Child(root, name)?.Elements().Select(entry => (object)new
        {
            id = Child(entry, "RuleID")?.Value, name = Child(entry, "Name")?.Value, command = Child(entry, "Command")?.Value
        }).ToArray() ?? [];
        return new
        {
            toolChangeState = Child(settings, "ToolChangeMachineState")?.Value,
            toolChangeOutputMode = Child(settings, "ToolChangeOutputMode")?.Value,
            approach = Commands("ApproachLeadList"), retract = Commands("ReturnLeadList"),
            heavyAxes = Child(root, "HeavyAxes")?.Value,
            editedManually = bool.TryParse(Child(root, "LeadsEditedManually")?.Value, out var manual) && manual
        };
    }
}
