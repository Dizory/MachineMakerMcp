namespace MachineMakerMcp;

// One snapshot per node of the restored mechanism, shared by the frame and joint checks.
internal sealed class SwissRelativeFrame(Func<object, object> readWorld)
{
    private readonly Dictionary<object, double[]> matrices = new(ReferenceEqualityComparer.Instance);

    internal double[] World(object node)
    {
        if (matrices.TryGetValue(node, out var cached)) return cached;
        dynamic matrix = readWorld(node);
        var values = new double[16];
        for (int r = 0; r < 4; r++)
        for (int c = 0; c < 4; c++)
            values[4 * r + c] = (double)matrix[r, c];
        matrices.Add(node, values);
        return values;
    }

    internal double[] RelativeTo(object basis, object node) => Compute(World(basis), World(node));

    internal static double[] Compute(double[] basisToWorld, double[] nodeToWorld)
    {
        const string error = "SWISS_FRAME_MISMATCH";
        if (!AssemblyTools.IsRigid(basisToWorld) || !AssemblyTools.IsRigid(nodeToWorld))
            throw new InvalidDataException(error);
        // R = R_basis^T R_node, t = R_basis^T (t_node - t_basis).
        var relative = new double[16];
        for (int r = 0; r < 3; r++)
        for (int c = 0; c < 4; c++)
        for (int k = 0; k < 3; k++)
            relative[4 * r + c] += basisToWorld[4 * k + r] *
                (nodeToWorld[4 * k + c] - (c == 3 ? basisToWorld[4 * k + 3] : 0));
        relative[15] = 1;
        if (!AssemblyTools.IsRigid(relative)) throw new InvalidDataException(error);
        return relative;
    }
}
