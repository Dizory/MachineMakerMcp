using ModelContextProtocol;

namespace MachineMakerMcp;

internal static partial class StepPart21
{
    private ref partial struct Reader
    {
        private bool FacetRecord(scoped ReadOnlySpan<byte> type, int id, StepFacets target)
        {
            if (type.SequenceEqual("FACETED_BREP"u8))
            {
                if (!FacetLabel() || !Reference(out int shell) || !Take(')')) return false;
                target.Solid(id, shell);
            }
            else if (type.SequenceEqual("CLOSED_SHELL"u8))
            {
                if (!FacetLabel() || !ReferenceList(out var faces) || !Take(')')) return false;
                target.Shell(id, faces);
            }
            else if (type.SequenceEqual("FACE_SURFACE"u8))
            {
                if (!FacetLabel() || !ReferenceList(out var bounds) || !Take(',') ||
                    !Reference(out int plane) || !Take(',')) return false;
                if (bounds.Length == 0 || !target.Polygons && bounds.Length != 1) throw new McpException("STEP_FACET_FORMAT");
                ReadSense(target, id);
                if (!Take(')')) return false;
                target.Face(id, bounds, plane);
            }
            else if (type.SequenceEqual("FACE_OUTER_BOUND"u8) || target.Polygons && type.SequenceEqual("FACE_BOUND"u8))
            {
                if (!FacetLabel() || !Reference(out int loop) || !Take(',')) return false;
                ReadSense(target, id);
                if (!Take(')')) return false;
                target.Bound(id, loop, type.SequenceEqual("FACE_OUTER_BOUND"u8));
            }
            else if (type.SequenceEqual("POLY_LOOP"u8))
            {
                if (!FacetLabel() || !ReferenceList(out var points) || !Take(')')) return false;
                target.Loop(id, points);
            }
            else if (type.SequenceEqual("PLANE"u8))
            {
                if (!FacetLabel() || !Reference(out int axis) || !Take(')')) return false;
                target.Plane(id, axis);
            }
            else return Arguments();
            return true;
        }

        private void ReadSense(StepFacets target, int id)
        {
            if (Match(".T."u8)) return;
            if (!target.Polygons || !Match(".F."u8)) throw new McpException("STEP_FACET_FORMAT");
            target.Reverse(id);
        }

        private bool FacetLabel() => Take('(') && TextField() && Take(',');
    }
}
