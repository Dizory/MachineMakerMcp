using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicPropertyDependencies
{
    internal static IEnumerable<string> Order(IReadOnlyDictionary<string, KinematicPropertyFormula> formulas)
    {
        var dependents = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        var ready = new Queue<string>();
        foreach (var (path, formula) in formulas)
        {
            int count = 0;
            foreach (string reference in formula.UpdatedReferences.Distinct(StringComparer.Ordinal))
            {
                // Literals are already prepared. Unedited references read their original values.
                if (!formulas.ContainsKey(reference)) continue;
                if (!dependents.TryGetValue(reference, out var consumers))
                {
                    consumers = [];
                    dependents.Add(reference, consumers);
                }
                consumers.Add(path);
                count++;
            }
            remaining.Add(path, count);
            if (count == 0) ready.Enqueue(path);
        }

        int ordered = 0;
        while (ready.TryDequeue(out var readyPath))
        {
            yield return readyPath;
            ordered++;
            if (dependents.TryGetValue(readyPath, out var consumers))
            {
                foreach (string consumer in consumers)
                    if (--remaining[consumer] == 0) ready.Enqueue(consumer);
            }
        }

        if (ordered != formulas.Count)
        {
            string blocked = remaining.First(entry => entry.Value != 0).Key;
            throw new McpException($"KINEMATIC_STANDARD_PROPERTIES: properties.{blocked}.value: blocked by cyclic updated references");
        }
    }
}
