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
        public bool ReversedLimits => Min > Max;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ExplicitlyDisabled { get; init; }
    }

    // Direct declarations in the saved Type A XML, independent of ImageFile and inherited joint settings.
    internal static XmlAxisParameter[] ReadSwissAxisParameters(XElement machine, bool requireLinearSettings = false,
        bool standalone = false)
    {
        string[] axes = ["X1", "Y1", "Z1", "C1", "X2", "Y2", "Z2", "C2", "B"];
        var state = Direct(machine, "MachineStateParameters", out var conflict);
        if (conflict || state is null)
            return axes.Select(axis => new XmlAxisParameter(axis, conflict ? "ambiguous" : "missing")).ToArray();
        var dimensions = Direct(machine, "MachineDimensions", out _);
        return axes.Select(axis => Read(state, dimensions, axis)).ToArray();

        XmlAxisParameter Read(XElement state, XElement? dimensions, string axis)
        {
            var block = Direct(state, $"Axis{axis}Pos", out var ambiguous);
            if (ambiguous) return new(axis, "ambiguous");
            // Swiss Type A stores the Y2 switch outside the numeric parameters.
            // These declarations say nothing about enforcement of travel limits.
            var flag = axis switch
            {
                "B" when standalone && dimensions != null && Direct(dimensions, "BAxis", out _) is { } b =>
                    Direct(b, "Enabled", out _),
                "Y2" when dimensions != null => Direct(dimensions, "Y2Axis", out _),
                "X1" or "Y1" or "X2" or "Z1" or "Z2" when block != null => Direct(block, "Enabled", out _),
                _ => null
            };
            var values = ReadNumbers(block, axis);
            // A requested write needs affirmative evidence. The ordinary audit remains descriptive.
            if (requireLinearSettings && axis is not ("B" or "C1" or "C2") && block != null)
            {
                if ((string?)flag?.Attribute("DefaultValue") != "True" ||
                    !OptionalNumberMatches(block, "DesignTimeValue", 0) ||
                    axis == "Z2" && (dimensions == null || !OptionalNumberMatches(dimensions, "MaxZ", values.Max)))
                    return new(axis, "invalid");
            }
            return (string?)flag?.Attribute("DefaultValue") == "False"
                ? values with { ExplicitlyDisabled = true } : values;
        }

        XmlAxisParameter ReadNumbers(XElement? block, string axis)
        {
            if (block is null) return new(axis, "missing");
            var min = Direct(block, "Min", out var minConflict);
            var max = Direct(block, "Max", out var maxConflict);
            var initial = Direct(block, "InitialValue", out var initialConflict);
            if (minConflict || maxConflict || initialConflict) return new(axis, "ambiguous");
            // Stock schemas may inherit the initial position. Do not invent a zero Home.
            if (standalone && initial is null && min != null && max != null)
                return Number(min, out var from) && Number(max, out var to)
                    ? new(axis, "limits_only", from, to) : new(axis, "invalid");
            if (min is null || max is null || initial is null) return new(axis, "incomplete");
            if (!Number(min, out var low) || !Number(max, out var high) || !Number(initial, out var home))
                return new(axis, "invalid");
            return new(axis, "ok", low, high, home);
        }

        static bool OptionalNumberMatches(XElement parent, string name, double? expected)
        {
            var field = Direct(parent, name, out var ambiguous);
            return !ambiguous && (field == null || Number(field, out double value) && value == expected);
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
