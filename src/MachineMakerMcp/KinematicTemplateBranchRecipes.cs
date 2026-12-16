using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ModelContextProtocol;

namespace MachineMakerMcp;

public static partial class OsdTools
{
    private sealed partial class TemplateChanges
    {
        private const string RecipePrefix = "MachineMakerMcp.LinkedBranches.v1:";
        private const int MaxRecipeLength = 1_000_000;
        private sealed record BranchSnapshot(string Id, string Hash);
        private sealed record BranchRecipe(string Donor, JsonElement Edit, BranchSnapshot[] Nodes,
            BranchSnapshot[] Parameters, int FingerprintVersion = 0);
        private readonly List<(XElement Donor, JsonElement Edit, XElement[] Nodes, XElement[] Parameters)> exportedBranches = [];
        internal Dictionary<string, string?> RestoredBranchImages { get; } = new(StringComparer.Ordinal);

        internal XComment? RestoreBranchRecipes(TemplateChanges? edited = null)
        {
            var comments = schema.Nodes().OfType<XComment>()
                .Where(e => e.Value.StartsWith(RecipePrefix, StringComparison.Ordinal)).ToArray();
            if (comments.Length == 0) return null;
            if (comments is not [var comment] || comment.Value.Length > MaxRecipeLength)
                throw Error("invalid linked branch manifest");
            BranchRecipe[] recipes;
            try
            {
                recipes = JsonSerializer.Deserialize<BranchRecipe[]>(
                    Convert.FromBase64String(comment.Value[RecipePrefix.Length..])) ?? throw Error("missing recipes");
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                throw Error("invalid linked branch manifest");
            }

            var generated = new HashSet<XElement>();
            if (recipes.Length is < 1 or > 512) throw Error("invalid linked branch manifest size");
            for (int i = 0; i < recipes.Length; i++)
            {
                var recipe = recipes[i];
                if (recipe == null || string.IsNullOrWhiteSpace(recipe.Donor) ||
                    recipe.Nodes == null || recipe.Parameters == null || recipe.FingerprintVersion is not (0 or 2) ||
                    recipe.Nodes.Any(e => e == null) || recipe.Parameters.Any(e => e == null))
                    throw Error("incomplete linked branch manifest");
                var source = Node(recipe.Donor);
                if (source.Parent == null || recipe.Edit.ValueKind != JsonValueKind.Object)
                    throw Error("missing linked branch donor " + recipe.Donor);
                var fields = KinematicTree.Fields(recipe.Edit, "linkedBranchCopies", "op", "id", "count", "center", "axes");
                if (KinematicTree.ReadText(fields["op"], "linkedBranchCopies.op") != "linkedBranchCopies" ||
                    KinematicTree.ReadText(fields["id"], "linkedBranchCopies.id") != recipe.Donor ||
                    !linkedBranches.TryAdd(source, fields))
                    throw Error("duplicate or invalid linked branch donor " + recipe.Donor);
                if (fields["count"].ValueKind != JsonValueKind.Number ||
                    !fields["count"].TryGetInt32(out int count) || count is < 1 or > 512 || recipe.Nodes.Length != count)
                    throw Error("invalid linked branch count");
                var expectedIds = Enumerable.Range(1, count).Select(i => KinematicClones.CloneId(source,
                    "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                if (!recipe.Nodes.Select(entry => entry.Id).SequenceEqual(expectedIds))
                    throw Error("unexpected generated branch IDs");
                var axes = fields["axes"];
                if (axes.ValueKind == JsonValueKind.Array && axes.EnumerateArray().Any(mapping =>
                    mapping.ValueKind != JsonValueKind.Object || mapping.EnumerateObject().Any(entry =>
                        entry.Value.ValueKind == JsonValueKind.Object && !entry.Value.TryGetProperty("parameter", out _))))
                    throw Error("invalid linked axis mapping");
                var expectedParameters = axes.ValueKind == JsonValueKind.Array
                    ? axes.EnumerateArray().SelectMany(mapping => mapping.EnumerateObject())
                        .Where(entry => entry.Value.ValueKind == JsonValueKind.Object)
                        .Select(entry => KinematicTree.ReadText(entry.Value.GetProperty("parameter"), "linkedBranchCopies.parameter"))
                        .ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                if (expectedParameters.Count != recipe.Parameters.Length || !expectedParameters.SetEquals(recipe.Parameters.Select(e => e.Id)))
                    throw Error("unexpected independent parameters in linked branch manifest");
                var nodes = recipe.Nodes.Select(entry => Verify(source.Parent.Elements()
                    .Where(e => IsBranchElement(e) && Id(e) == entry.Id), entry, edited?.Node(recipe.Donor).Parent,
                    recipe.FingerprintVersion)).ToArray();
                var parameters = recipe.Parameters.Select(entry => Verify(state.Elements().Where(e => Id(e) == entry.Id),
                    entry, edited?.ParameterState, recipe.FingerprintVersion)).ToArray();
                recipes[i] = recipe with { Nodes = nodes, Parameters = parameters, FingerprintVersion = 2 };
            }
            if (linkedBranches.Keys.Any(e => e.AncestorsAndSelf().Any(generated.Contains)))
                throw Error("linked donor overlaps a generated branch");
            foreach (var image in generated.SelectMany(e => e.Descendants("ImageFile"))
                .Where(e => !string.IsNullOrEmpty(Value(e))))
                if (!RestoredBranchImages.TryAdd(Id(image.Parent!), (string?)image.Attribute("CHFileName")))
                    throw Error("duplicate linked copy image");
            generated.Remove();
            comment.Remove();
            return edited == null ? null : new XComment(RecipePrefix +
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(recipes)));

            BranchSnapshot Verify(IEnumerable<XElement> candidates, BranchSnapshot expected, XElement? editorParent,
                int fingerprintVersion)
            {
                if (candidates.ToArray() is not [var actual] || !generated.Add(actual) ||
                    Fingerprint(actual) != expected.Hash &&
                    (fingerprintVersion == 2 || edited == null && LegacyFingerprint(actual) != expected.Hash))
                    throw Error("linked copy changed since export " + expected.Id);
                if (edited == null) return expected;
                if (editorParent?.Elements().Where(e => Id(e) == expected.Id).Take(2).ToArray() is not [var candidate] ||
                    !SameLinkedEditorElement(actual, candidate))
                    throw LinkedEditorError("COPY_CONFLICT", expected.Id);
                candidate.ReplaceWith(new XElement(actual));
                return Snapshot(actual);
            }
        }

        private XElement ParameterState => state;

        internal void StoreBranchRecipes()
        {
            if (exportedBranches.Count == 0) return;
            var recipes = exportedBranches.Select(entry => new BranchRecipe(Id(entry.Donor), entry.Edit,
                entry.Nodes.Select(Snapshot).ToArray(), entry.Parameters.Select(Snapshot).ToArray(), FingerprintVersion: 2));
            string data = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(recipes));
            if (data.Length + RecipePrefix.Length > MaxRecipeLength) throw Error("linked branch manifest too large");
            schema.Add(new XComment(RecipePrefix + data));
        }

        private static BranchSnapshot Snapshot(XElement node) => new(Id(node), Fingerprint(node));

        private static string Fingerprint(XElement node)
        {
            var copy = new XElement(node);
            foreach (var element in copy.DescendantsAndSelf().Where(e => e.HasElements))
                element.Nodes().OfType<XText>().Where(t => t is not XCData && string.IsNullOrWhiteSpace(t.Value)).Remove();
            return LegacyFingerprint(copy);
        }

        private static string LegacyFingerprint(XElement node)
        {
            var copy = new XElement(node);
            // CH references are added by the packaging stage after the definition has been prepared.
            copy.Descendants("ImageFile").Attributes("CHFileName").Remove();
            return Hash(Encoding.UTF8.GetBytes(copy.ToString(SaveOptions.DisableFormatting)));
        }
    }
}
