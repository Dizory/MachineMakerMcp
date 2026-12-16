using System.Globalization;
using ModelContextProtocol;

namespace MachineMakerMcp;

// All modes share one scanner. Source inspection retains no entity data.
// Never decode comments or quoted fields, or return partial results on failure.
internal static partial class StepPart21
{
    internal sealed record Summary(string Status, int DataSections, int EntityRecords, int ProductRecords,
        int AssemblyUsageRecords);

    internal static Summary Inspect(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reader = new Reader(bytes, token);
        return reader.Scan() ?? new Summary("unrecognized", 0, 0, 0, 0);
    }

    internal static StepStructure Parse(ReadOnlySpan<byte> bytes, CancellationToken token,
        StepPlacements? placements = null, StepFacets? facets = null)
    {
        token.ThrowIfCancellationRequested();
        var graph = new StepStructure(facets?.Polygons == true);
        var reader = new Reader(bytes, token, graph, placements, facets);
        if (reader.Scan() is null) throw new McpException("STEP_STRUCTURE_FORMAT");
        return graph;
    }

    internal static StepFacets.Result ReadFacets(ReadOnlySpan<byte> bytes, CancellationToken token, bool polygons = false)
    {
        var placements = new StepPlacements(polygons);
        var facets = new StepFacets(polygons);
        var occurrences = Parse(bytes, token, placements, facets).Expand(token);
        var resolved = placements.Resolve(occurrences, token);
        return new(resolved.SourceToMm, facets.Resolve(placements, occurrences[0].DefinitionId, resolved, token),
            occurrences);
    }

    private ref partial struct Reader(ReadOnlySpan<byte> bytes, CancellationToken token,
        StepStructure? graph = null, StepPlacements? placements = null, StepFacets? facets = null)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private readonly CancellationToken cancellation = token;
        private readonly StepFacets? geometry = facets;
        private int pos;
        private int nextCheck = 16384;
        private int entities, products, usages;
        private int listItems;

        internal Summary? Scan()
        {
            if (data.StartsWith("\uFEFF"u8)) pos = 3;
            if (!Statement("ISO-10303-21"u8) || !Statement("HEADER"u8) ||
                !Header("FILE_DESCRIPTION"u8) || !Header("FILE_NAME"u8) || !Header("FILE_SCHEMA"u8))
                return null;
            while (!Statement("ENDSEC"u8))
            {
                if (!Name(out _) || !Arguments() || !Take(';')) return null;
            }

            int sections = 0;
            while (Match("DATA"u8))
            {
                if (!Take(';') && !(Arguments() && Take(';'))) return null;
                sections++;
                while (Take('#'))
                    if (!Entity()) return null;
                if (!Statement("ENDSEC"u8)) return null;
            }
            if (sections == 0 || !Statement("END-ISO-10303-21"u8) || !Trivia() || pos != data.Length)
                return null;
            return new Summary("recognized", sections, entities, products, usages);
        }

        private bool Entity()
        {
            if (!Number(out int id) || !Take('=')) return false;
            if (Take('('))
            {
                graph?.Register(id, default);
                if (placements != null)
                {
                    if (!PlacementComplex(id, placements) || !Take(')')) return false;
                }
                else
                {
                    // A complex instance counts once, irrespective of its component count.
                    do
                    {
                        if (!Name(out var component) || (graph != null && AssemblyType(component)) || !Arguments())
                            return false;
                    } while (!Take(')'));
                }
            }
            else
            {
                if (!Name(out var type)) return false;
                graph?.Register(id, type);
                if (graph != null && AssemblyType(type))
                {
                    if (!AssemblyRecord(type, id, graph)) return false;
                }
                else if (placements != null)
                {
                    if (!PlacementRecord(type, id, placements)) return false;
                }
                else if (!Arguments()) return false;
                if (type.SequenceEqual("PRODUCT"u8)) products++;
                else if (type.SequenceEqual("NEXT_ASSEMBLY_USAGE_OCCURRENCE"u8)) usages++;
            }
            entities++;
            return Take(';');
        }

        private bool Number(out int id)
        {
            id = 0;
            int start = pos;
            while (pos < data.Length && char.IsAsciiDigit((char)data[pos])) Advance();
            return pos > start && (graph == null ||
                int.TryParse(data[start..pos], NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0);
        }

        private bool Reference(out int id)
        {
            id = 0;
            return Take('#') && Number(out id);
        }

        private bool TextField(bool optional = false) =>
            (optional && Take('$')) || (Take('\'') && Quoted((byte)'\''));

        // Other relationship encodings could hide children. Reject them rather than
        // reporting their parent as a leaf. PRODUCT_DEFINITION_SHAPE is unrelated.
        private static bool AssemblyType(scoped ReadOnlySpan<byte> name) =>
            name.SequenceEqual("PRODUCT_DEFINITION"u8) || name.EndsWith("ASSEMBLY_USAGE_OCCURRENCE"u8) ||
            name.SequenceEqual("ASSEMBLY_COMPONENT_USAGE"u8) || name.SequenceEqual("PRODUCT_DEFINITION_USAGE"u8) ||
            name.SequenceEqual("PRODUCT_DEFINITION_RELATIONSHIP"u8) || name.SequenceEqual("QUANTIFIED_ASSEMBLY_COMPONENT_USAGE"u8) ||
            name.SequenceEqual("SPECIFIED_HIGHER_USAGE_OCCURRENCE"u8) || name.SequenceEqual("PROMISSORY_USAGE_OCCURRENCE"u8);

        private bool AssemblyRecord(scoped ReadOnlySpan<byte> type, int id, StepStructure target)
        {
            if (!Take('(') || !TextField() || !Take(',')) return false;
            if (type.SequenceEqual("PRODUCT_DEFINITION"u8))
            {
                if (!TextField(optional: true) || !Take(',') || !Reference(out int formation) ||
                    !Take(',') || !Reference(out int context) || !Take(')')) return false;
                target.AddDefinition(id, formation, context);
                return true;
            }
            if (!type.SequenceEqual("NEXT_ASSEMBLY_USAGE_OCCURRENCE"u8) || !Take('\'')) return false;
            int start = pos;
            if (!Quoted((byte)'\'')) return false;
            var raw = data[start..(pos-1)];
            string? name = raw.Length is > 0 and <= 256 && !raw.ContainsAnyExceptInRange((byte)32, (byte)126)
                ? System.Text.Encoding.ASCII.GetString(raw).Replace("''", "'") : null;
            if (!Take(',') || !TextField(optional: true) || !Take(',') ||
                !Reference(out int parent) || !Take(',') || !Reference(out int child) ||
                !Take(',') || !TextField(optional: true) || !Take(')')) return false;
            target.AddUsage(id, parent, child, name);
            return true;
        }

        private bool Header(scoped ReadOnlySpan<byte> name) => Match(name) && Arguments() && Take(';');

        private bool Statement(scoped ReadOnlySpan<byte> keyword) => Match(keyword) && Take(';');

        private bool Match(scoped ReadOnlySpan<byte> keyword)
        {
            if (!Trivia() || !data[pos..].StartsWith(keyword)) return false;
            pos += keyword.Length;
            return true;
        }

        private bool Take(char expected)
        {
            if (!Trivia() || pos == data.Length || data[pos] != expected) return false;
            Advance();
            return true;
        }

        private bool Name(out ReadOnlySpan<byte> name)
        {
            name = default;
            if (!Trivia() || pos == data.Length || !char.IsAsciiLetterUpper((char)data[pos])) return false;
            int start = pos;
            while (pos < data.Length && (char.IsAsciiLetterUpper((char)data[pos]) ||
                   char.IsAsciiDigit((char)data[pos]) || data[pos] == '_')) Advance();
            name = data[start..pos];
            return true;
        }

        // Iterative scanning keeps stack use independent of nesting depth.
        private bool Arguments()
        {
            if (!Take('(')) return false;
            int depth = 1;
            while (Trivia() && pos < data.Length)
            {
                byte c = data[pos];
                Advance();
                switch (c)
                {
                    case (byte)'(':
                        depth++;
                        break;
                    case (byte)')':
                        if (--depth == 0) return true;
                        break;
                    case (byte)'\'':
                    case (byte)'"':
                        if (!Quoted(c)) return false;
                        break;
                    case (byte)';' or (byte)'/' or < 32 or > 126:
                        return false;
                }
            }
            return false;
        }

        private bool Quoted(byte delimiter)
        {
            while (pos < data.Length)
            {
                byte c = data[pos];
                Advance();
                if (c == 0) return false;
                if (c != delimiter) continue;
                if (delimiter != '\'' || pos == data.Length || data[pos] != '\'') return true;
                Advance(); // Two apostrophes inside a string stand for one literal apostrophe.
            }
            return false;
        }

        private bool Trivia()
        {
            while (pos < data.Length)
            {
                if (data[pos] is 9 or 10 or 13 or 32)
                {
                    Advance();
                    continue;
                }
                if (!data[pos..].StartsWith("/*"u8)) break;
                pos += 2;
                while (pos < data.Length && !data[pos..].StartsWith("*/"u8)) Advance();
                if (pos == data.Length) return false;
                pos += 2;
            }
            return true;
        }

        private void Advance()
        {
            if (++pos < nextCheck) return;
            cancellation.ThrowIfCancellationRequested();
            nextCheck = pos + 16384;
        }
    }
}
