using System.Globalization;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    internal sealed record XmlAxisParameter(string Axis, string Status, double? Min = null, double? Max = null,
        double? InitialValue = null)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ReversedLimits => Status == "ok" && Min > Max;
    }

    // Direct declarations in the saved Type A XML, independent of ImageFile and inherited joint settings.
    private static XmlAxisParameter[] ReadSwissAxisParameters(XElement machine)
    {
        string[] axes = ["X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B"];
        var state = Direct(machine, "MachineStateParameters", out var conflict);
        if (conflict || state is null)
            return axes.Select(axis => new XmlAxisParameter(axis, conflict ? "ambiguous" : "missing")).ToArray();
        return axes.Select(axis => Read(state, axis)).ToArray();

        static XmlAxisParameter Read(XElement state, string axis)
        {
            var block = Direct(state, $"Axis{axis}Pos", out var ambiguous);
            if (ambiguous) return new(axis, "ambiguous");
            if (block is null) return new(axis, "missing");
            var min = Direct(block, "Min", out var minConflict);
            var max = Direct(block, "Max", out var maxConflict);
            var initial = Direct(block, "InitialValue", out var initialConflict);
            if (minConflict || maxConflict || initialConflict) return new(axis, "ambiguous");
            if (min is null || max is null || initial is null) return new(axis, "incomplete");
            if (!Number(min, out var low) || !Number(max, out var high) || !Number(initial, out var home))
                return new(axis, "invalid");
            return new(axis, "ok", low, high, home);
        }

        static bool Number(XElement node, out double value) =>
            double.TryParse((string?)node.Attribute("DefaultValue"), NumberStyles.Float, CultureInfo.InvariantCulture,
                out value) && double.IsFinite(value);

        static XElement? Direct(XElement parent, string name, out bool conflict)
        {
            conflict = false;
            XElement? match = null;
            foreach (var child in parent.Elements())
            {
                var id = (string?)child.Attribute("ID");
                if (child.Name.LocalName != name && id != name) continue;
                if (match != null || child.Name != name || id != null && id != name)
                {
                    conflict = true;
                    return null;
                }
                match = child;
            }
            return match;
        }
    }
}
