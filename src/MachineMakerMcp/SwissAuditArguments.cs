using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace MachineMakerMcp;

// These are inputs to a later audit. They do not attest to the final assembly or its collision hulls.
internal sealed record SwissAuditArguments(string Path, string SourceSha256, string[] RequiredBodies,
    MachineImagePin[] ExpectedImages)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? SwissHeadAnglesDeg { get; private init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ExpectedAxes { get; private init; }

    internal static double[] HeadAngles(double initial) => initial is 0 or 90 ? [0, 90] : [0, initial, 90];

    internal SwissAuditArguments? ForHead(double initial, JsonElement? expectedAxes)
    {
        // A pinned image can be an empty axis. Only required bodies have surfaces.
        if (!RequiredBodies.Contains("AxisX1") || !RequiredBodies.Contains("AxisB")) return null;
        return this with
        {
            SwissHeadAnglesDeg = HeadAngles(initial),
            ExpectedAxes = expectedAxes
        };
    }

    internal static SwissAuditArguments? Create(string xmlPath, string xmlSha256, SwissChains chains,
        IEnumerable<(string ParentId, string Sha256, string Status)> images)
    {
        const string error = "SWISS_AXIS_READBACK_FAILED";
        var paths = new Dictionary<string, (string Guid, string[] Path)>(StringComparer.Ordinal);
        void AddBranch(SwissChainNode[] branch)
        {
            if (branch.Length == 0 || branch[0].Role != "Base") throw new McpException(error);
            string[] prefix = [];
            foreach (var node in branch)
            {
                // In Type A the images stop at the last joint, before any holder or spindle fixture.
                if (node.Role != "Base" && node.Axis == null) break;
                string parent = node.Role == "Base" ? "Schema" : "Axis" + node.Axis;
                prefix = [.. prefix, parent];
                if (paths.TryGetValue(parent, out var seen) &&
                    (seen.Guid != node.Guid || !seen.Path.SequenceEqual(prefix, StringComparer.Ordinal)))
                    throw new McpException(error);
                paths[parent] = (node.Guid, prefix);
            }
        }

        AddBranch(chains.Lathe7);
        AddBranch(chains.Axial11);
        AddBranch(chains.MainSpindle);
        AddBranch(chains.SubSpindle);
        if (chains.Y2 != null) AddBranch(chains.Y2);

        var pins = new List<MachineImagePin>();
        var required = new List<string>();
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (parent, sha256, status) in images)
        {
            if (!assigned.Add(parent)) throw new McpException(error);
            if (paths.TryGetValue(parent, out var entry))
                pins.Add(new(parent, sha256, entry.Path, 0));
            else if (parent == "AxisY2" && chains.Y2 == null)
                pins.Add(new(parent, sha256)); // Four-branch readback has no independent Y2 path.
            else throw new McpException(error);

            if (status == "ok") required.Add(parent);
            else if (status is not ("EMPTY_AXIS" or "METADATA_ONLY" or "NO_SURFACE"))
                throw new McpException("SWISS_ASSEMBLY_MISMATCH");
        }

        // audit_machine_files requires at least one body. Never turn an empty axis into one.
        return required.Count == 0 ? null : new(xmlPath, xmlSha256, required.ToArray(), pins.ToArray());
    }
}
