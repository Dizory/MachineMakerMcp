using System.Text.Json;
using System.Xml.Linq;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed partial class TemplateChanges
    {
        private const string FormulaPrefix = "MachineMakerMcp.ValueFormulas.v1:";
        private sealed record ValueBinding(string Path, JsonElement Formula, double Baseline, string Expected);
        private readonly Dictionary<string, ValueBinding> valueBindings = new(StringComparer.Ordinal);

        internal void RestoreValueBindings()
        {
            var comments = schema.Nodes().OfType<XComment>()
                .Where(e => e.Value.StartsWith(FormulaPrefix, StringComparison.Ordinal)).ToArray();
            if (comments.Length == 0) return;
            if (comments is not [var comment] || comment.Value.Length > MaxRecipeLength)
                throw Error("invalid value formula manifest");
            ValueBinding[] entries;
            try
            {
                entries = JsonSerializer.Deserialize<ValueBinding[]>(
                    Convert.FromBase64String(comment.Value[FormulaPrefix.Length..])) ?? throw Error("missing formulas");
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                throw Error("invalid value formula manifest");
            }

            foreach (var binding in entries)
                if (entries.Length > 512 || binding == null || string.IsNullOrWhiteSpace(binding.Path) ||
                    !double.IsFinite(binding.Baseline) || !valueBindings.TryAdd(binding.Path, binding))
                    throw Error("invalid or duplicate value formula");
            comment.Remove();
        }

        internal void VerifyEditorBindings(TemplateChanges edited)
        {
            foreach (var (path, binding) in valueBindings)
            {
                var source = FormulaField(path);
                var target = edited.FormulaField(path);
                if (Value(source) != binding.Expected || !SameLinkedEditorElement(source, target))
                    throw LinkedEditorError("BOUND_VALUE_CONFLICT", path);
                SetTemplateLiteral(target, binding.Expected);
            }
        }

        private void BindValue(string path, JsonElement formula)
        {
            var field = FormulaField(path);
            if (ReadFormulaNumber(field) is not { } baseline ||
                !valueBindings.TryAdd(path, new(path, formula, baseline, Value(field)!)))
                throw Error("expected an unbound numeric literal at " + path);
        }

        internal void UpdateValueBindings()
        {
            if (valueBindings.Count == 0) return;
            if (valueBindings.Count > 512) throw Error("too many bound formulas");
            var targets = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var formulas = new Dictionary<string, KinematicPropertyFormula>(StringComparer.Ordinal);
            foreach (var (path, binding) in valueBindings)
            {
                var field = FormulaField(path);
                if (TemplateScalarKind(field) is not ("number" or "integer") || Value(field) != binding.Expected)
                    throw Error("bound numeric field changed independently at " + path);
                targets.Add(path, field);
                formulas.Add(path, ParseTemplateFormula(path, TemplateScalarKind(field)!, binding.Formula));
            }

            var prepared = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (string path in KinematicPropertyDependencies.Order(formulas))
            {
                var binding = valueBindings[path];
                string value = formulas[path].Format((reference, updated) =>
                {
                    if (updated && prepared.TryGetValue(reference, out double result)) return result;
                    if (reference == path) return binding.Baseline;
                    return valueBindings.TryGetValue(reference, out var referencedBinding)
                        ? referencedBinding.Baseline : ReadFormulaNumber(FormulaField(reference));
                });
                prepared.Add(path, double.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                SetTemplateLiteral(targets[path], value);
                valueBindings[path] = binding with { Expected = value };
            }
            string data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(valueBindings.Values));
            if (data.Length + FormulaPrefix.Length > MaxRecipeLength) throw Error("value formula manifest too large");
            schema.Add(new XComment(FormulaPrefix + data));
        }

        private XElement FormulaField(string path)
        {
            XElement field = machine;
            foreach (string part in path.Split('/')) field = TemplateChild(field, part);
            if (field.AncestorsAndSelf().Any(node => node.Attributes().Any(attribute =>
                attribute.Name.LocalName is ("BtnPresenter" or "VisPresenter" or "EnumPresenter" or "CustomDialogID" or
                    "Filter" or "CollectionKeyField") ||
                attribute.Name.LocalName is ("ReadOnly" or "ViewOnly" or "Obsolete" or "IsStructural" or "AllowRedeclare" or "IsDynamic") &&
                    (!bool.TryParse(attribute.Value, out bool locked) || locked))))
                throw Error("formula field is protected at " + path);
            if (field.AncestorsAndSelf().Any(driveNodes.Contains))
                throw Error("set the drive geometry in edits.add.nodes");
            return field;
        }

        private static double? ReadFormulaNumber(XElement field) =>
            TemplateScalarKind(field) is ("number" or "integer") &&
            double.TryParse(Value(field), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double result) ? result : null;

        private static KinematicPropertyFormula ParseTemplateFormula(string path, string kind, JsonElement value) =>
            KinematicPropertyFormula.Parse(new(path, kind, null, null, null, null, false, null), value);
    }
}
