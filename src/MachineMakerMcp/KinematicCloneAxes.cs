using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MachineMakerMcp;

internal static partial class KinematicClones
{
    private static bool IsMoving(XElement node) => KinematicTemplateEditor.Type(node) == "TMachineAxis" &&
        Field(node, "AxisType") is { } type && Value(type) is ("Linear" or "Rotary");

    private static Dictionary<string, XElement>[] ReadAxisCopies(XElement schema, XElement[] prototype,
        int copies, JsonElement supplied, XElement? state, IReadOnlySet<string> retired,
        IReadOnlySet<string>? retiredAddresses)
    {
        var result = Enumerable.Range(0, copies)
            .Select(_ => new Dictionary<string, XElement>(StringComparer.Ordinal)).ToArray();
        var moving = prototype.Where(IsMoving).ToArray();
        if (moving.Length == 0 && supplied.ValueKind == JsonValueKind.Undefined) return result;
        if (moving.Length == 0 || state == null || supplied.ValueKind != JsonValueKind.Array ||
            supplied.GetArrayLength() != copies)
            throw Error("axes must have one mapping object per copy of a moving branch");

        // Refuse expression-based offsets until their axis dependencies can be remapped.
        foreach (var node in prototype)
        {
            ReadFrame(node);
            if (node.Elements().Any(e => e.Attribute("DefaultValueExpression") != null))
                throw Error("cannot remap node expressions at " + Id(node));
        }

        var parameters = state.Elements().ToLookup(Id, StringComparer.OrdinalIgnoreCase);
        var usedParameters = parameters.Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedAddresses = state.Elements().SelectMany(node => node.Elements("Address"))
            .Select(Value).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (retiredAddresses != null) usedAddresses.UnionWith(retiredAddresses);

        var axisIds = moving.Select(Id).ToArray();
        var originals = moving.Select(node =>
        {
            if (Field(node, "ParameterName") is not { } link || Value(link) is not { Length: > 0 } parameter ||
                parameters[parameter].ToArray() is not [var axis] || Id(axis) != parameter ||
                KinematicTemplateEditor.Type(axis) != "TMachineStateParameter" ||
                axis.Descendants().Any(e => e.Attribute("DefaultValueExpression") != null ||
                    Value(e)?.Contains('[') == true) ||
                axis.Elements("Address").ToArray() is not [var address] || Value(address) is not { Length: > 0 } ||
                schema.Descendants("ParameterName").Count(field =>
                    string.Equals(Value(field), parameter, StringComparison.OrdinalIgnoreCase)) != 1)
                throw Error("expected an independent addressed parameter on " + Id(node));
            return axis;
        }).ToArray();

        for (int copy = 0; copy < copies; copy++)
        {
            var map = KinematicTree.Fields(supplied[copy], "edits.clone.axes", axisIds);
            for (int index = 0; index < axisIds.Length; index++)
            {
                string context = "edits.clone.axes." + axisIds[index];
                var values = KinematicTree.Fields(map[axisIds[index]], context, "parameter", "address");
                string parameter = KinematicTree.ReadText(values["parameter"], context + ".parameter");
                string address = KinematicTree.ReadText(values["address"], context + ".address");
                KinematicTree.CheckId(parameter, context + ".parameter");
                if (!Regex.IsMatch(address, @"\A[A-Za-z][A-Za-z0-9_]*\z"))
                    throw Error("invalid axis address " + address);
                if (retired.Contains(parameter) || !usedParameters.Add(parameter))
                    throw Error("duplicate or retired axis parameter " + parameter);
                if (!usedAddresses.Add(address))
                    throw Error("duplicate or retired axis address " + address);
                var axis = new XElement(originals[index]);
                SetId(axis, parameter);
                axis.SetAttributeValue("Caption", parameter);
                axis.Element("Address")!.SetAttributeValue("DefaultValue", address);
                result[copy].Add(Id(originals[index]), axis);
            }
        }

        return result;
    }
}
