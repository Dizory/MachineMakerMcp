using System.Globalization;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class StepPart21
{
    private ref partial struct Reader
    {
        // Every stored field is numeric. Labels and other strings use the same
        // quote-aware scanner as source inspection and never leave the input span.
        private bool PlacementRecord(scoped ReadOnlySpan<byte> type, int id, StepPlacements target)
        {
            if (type.SequenceEqual("PRODUCT_DEFINITION_SHAPE"u8))
            {
                if (!Labels() || !Reference(out int owner) || !Take(')')) return false;
                target.Shape(id, owner);
            }
            else if (type.SequenceEqual("SHAPE_DEFINITION_REPRESENTATION"u8))
            {
                if (!Take('(') || !ReferencePair(out int shape, out int rep) || !Take(')')) return false;
                target.ShapeDefinition(shape, rep);
            }
            else if (type.SequenceEqual("CONTEXT_DEPENDENT_SHAPE_REPRESENTATION"u8))
            {
                if (!Take('(') || !ReferencePair(out int relation, out int shape) || !Take(')')) return false;
                target.Dependent(relation, shape);
            }
            else if (type.SequenceEqual("SHAPE_REPRESENTATION"u8) ||
                     type.SequenceEqual("FACETED_BREP_SHAPE_REPRESENTATION"u8))
            {
                if (!Take('(') || !TextField() || !Take(',') || !ReferenceList(out var items) ||
                    !Take(',') || !Reference(out int context) || !Take(')')) return false;
                target.Representation(id, items, context, type.SequenceEqual("FACETED_BREP_SHAPE_REPRESENTATION"u8));
            }
            else if (type.SequenceEqual("ITEM_DEFINED_TRANSFORMATION"u8))
            {
                if (!Labels() || !ReferencePair(out int from, out int to) || !Take(')')) return false;
                target.Transform(id, from, to);
            }
            else if (type.SequenceEqual("AXIS2_PLACEMENT_3D"u8))
            {
                if (!Take('(') || !TextField() || !Take(',') || !Reference(out int origin) || !Take(',') ||
                    !ReferencePair(out int z, out int x) || !Take(')')) return false;
                target.Axis(id, origin, z, x);
            }
            else if (type.SequenceEqual("CARTESIAN_POINT"u8) || type.SequenceEqual("DIRECTION"u8))
            {
                if (!Take('(') || !TextField() || !Take(',') || !Take('(') || !Real(out double x) ||
                    !Take(',') || !Real(out double y) || !Take(',') || !Real(out double z) ||
                    !Take(')') || !Take(')')) return false;
                target.Vector(id, type.SequenceEqual("CARTESIAN_POINT"u8), [x, y, z]);
            }
            else return geometry == null ? Arguments() : FacetRecord(type, id, geometry);
            return true;
        }

        private bool Labels() => Take('(') && TextField() && Take(',') && TextField(optional: true) && Take(',');

        private bool ReferencePair(out int first, out int second)
        {
            second = 0;
            return Reference(out first) && Take(',') && Reference(out second);
        }

        private bool ReferenceList(out int[] ids)
        {
            ids = [];
            if (!Take('(')) return false;
            var items = new List<int>();
            do
            {
                if (!Reference(out int id)) return false;
                if (++listItems > 500_000) throw new McpException("STEP_PLACEMENT_LIMIT");
                items.Add(id);
            } while (Take(','));
            if (!Take(')')) return false;
            ids = items.ToArray();
            return true;
        }

        private bool Real(out double value)
        {
            value = 0;
            if (!Trivia()) return false;
            int start = pos;
            while (pos < data.Length && data[pos] is >= (byte)'0' and <= (byte)'9' or
                   (byte)'+' or (byte)'-' or (byte)'.' or (byte)'E' or (byte)'e')
            {
                if (pos - start >= 64) return false;
                Advance();
            }
            var number = data[start..pos];
            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                return false;
            int exponent = number.IndexOfAny((byte)'E', (byte)'e');
            var mantissa = exponent < 0 ? number : number[..exponent];
            if (!double.IsFinite(value) || (value == 0 && mantissa.ContainsAnyInRange((byte)'1', (byte)'9')))
                throw new McpException("STEP_PLACEMENT_AXIS");
            return true;
        }

        // The placement subset accepts the explicit complex encodings used by
        // the controls. Unknown component combinations cannot silently supply
        // a different context, transformation, unit or relationship.
        private bool PlacementComplex(int id, StepPlacements target)
        {
            if (Match("REPRESENTATION_RELATIONSHIP"u8))
            {
                if (!Labels() || !ReferencePair(out int child, out int parent) || !Take(')') ||
                    !Match("REPRESENTATION_RELATIONSHIP_WITH_TRANSFORMATION"u8) ||
                    !Take('(') || !Reference(out int transform) || !Take(')') ||
                    !Match("SHAPE_REPRESENTATION_RELATIONSHIP"u8) || !Empty()) return false;
                target.Relation(id, child, parent, transform);
                return true;
            }
            if (Match("GEOMETRIC_REPRESENTATION_CONTEXT"u8))
            {
                if (!Take('(') || !Take('3') || !Take(')')) throw new McpException("STEP_PLACEMENT_UNITS");
                if (Match("GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT"u8) && !Arguments()) return false;
                if (!Match("GLOBAL_UNIT_ASSIGNED_CONTEXT"u8) || !Take('(') ||
                    !ReferenceList(out var units) || !Take(')') || !Match("REPRESENTATION_CONTEXT"u8) ||
                    !Take('(') || !TextField() || !Take(',') || !TextField() || !Take(')'))
                    throw new McpException("STEP_PLACEMENT_UNITS");
                target.Context(id, units);
                return true;
            }
            if (Match("LENGTH_UNIT"u8))
            {
                if (!Empty() || !NamedUnit() || !Match("SI_UNIT"u8) || !Take('('))
                    throw new McpException("STEP_PLACEMENT_UNITS");
                int scale = Match(".MILLI."u8) ? 1 : Match(".CENTI."u8) ? 10 : Take('$') ? 1000 : 0;
                if (scale == 0 || !Take(',') || !Match(".METRE."u8) || !Take(')'))
                    throw new McpException("STEP_PLACEMENT_UNITS");
                target.Unit(id, scale);
                return true;
            }
            if (!NamedUnit()) return false;
            bool plane = Match("PLANE_ANGLE_UNIT"u8);
            if ((plane && !Empty()) || !Match("SI_UNIT"u8) || !Take('(') || !Take('$') || !Take(',') ||
                !(plane ? Match(".RADIAN."u8) : Match(".STERADIAN."u8)) || !Take(')') ||
                (!plane && !(Match("SOLID_ANGLE_UNIT"u8) && Empty())))
                throw new McpException("STEP_PLACEMENT_UNITS");
            target.Unit(id, plane ? -1 : -2);
            return true;
        }

        private bool NamedUnit() => Match("NAMED_UNIT"u8) && Take('(') && Take('*') && Take(')');
        private bool Empty() => Take('(') && Take(')');
    }
}
