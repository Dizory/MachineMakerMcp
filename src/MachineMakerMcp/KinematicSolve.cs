using System.Text.Json;
using ModelContextProtocol;

namespace MachineMakerMcp;

internal static class KinematicSolve
{
    private static readonly int[] Translation = [3, 7, 11];

    private sealed record Evaluation(double[] Matrix, double[] Point, double[] Residual,
        double? PositionErrorMm, double? AngleErrorDeg, double Cost, Dictionary<string, double> AxisPositions,
        Dictionary<string, double> NodePositions);

    internal sealed record Result(string NodeId, string? ReferenceNodeId, string Status, string Reason,
        int Iterations, Dictionary<string, double> Positions, Dictionary<string, double> AxisPositions,
        Dictionary<string, double> NodePositions,
        double[] AchievedPointMm, double[] AchievedMatrix, double? PositionErrorMm, double? AngleErrorDeg,
        double PositionToleranceMm, double AngleToleranceDeg)
    {
        public string Schema => "mm.kinematic-solve/1";
    }

    internal static Result Run(KinematicTree tree, string nodeId, string[] axes, double[]? targetPoint,
        double[]? targetRotation, string? referenceNodeId, double[]? localPoint, JsonElement? positions,
        double positionToleranceMm, double angleToleranceDeg, int maxIterations, CancellationToken cancellationToken)
    {
        static bool Vector(double[]? v) => v == null || (v.Length == 3 && v.All(double.IsFinite));
        if ((targetPoint == null && targetRotation == null) ||
            !Vector(targetPoint) || !Vector(targetRotation) || !Vector(localPoint) ||
            !double.IsFinite(positionToleranceMm) || positionToleranceMm <= 0 ||
            !double.IsFinite(angleToleranceDeg) || angleToleranceDeg <= 0 || angleToleranceDeg > 180 ||
            maxIterations is < 1 or > 500 || axes == null || axes.Length > 32)
            throw new McpException("Invalid solve goal, tolerance, iteration budget, or axis list.");

        var node = Find(nodeId);
        if (referenceNodeId != null) Find(referenceNodeId);

        KinematicNode Find(string id) =>
            tree.Nodes.FirstOrDefault(n => n.Id == id && !tree.Equipment.IsInactive(id))
            ?? throw new McpException($"Unknown or inactive node '{id}'.");

        var independent = tree.Nodes.Where(n => n.Address != null && n.Drive == null)
            .ToDictionary(n => n.Address!, StringComparer.OrdinalIgnoreCase);
        var commands = independent.ToDictionary(a => a.Key, a => a.Value.Home, independent.Comparer);
        foreach (var (address, value) in KinematicPoses.ReadPositions(positions, independent))
            commands[address] = value;

        var seen = new HashSet<string>(independent.Comparer);
        var variables = new List<KinematicNode>();
        foreach (var address in axes)
        {
            if (address == null || !seen.Add(address) || !independent.TryGetValue(address, out var axis) ||
                tree.Equipment.IsInactive(axis.Id) || axis.Stations != null || axis.Control == "Indexed" ||
                axis.Min >= axis.Max)
                throw new McpException($"'{address}' must identify a distinct, active, continuous independent axis with travel.");
            variables.Add(axis);
        }

        double[] x = variables.Select(axis => commands[axis.Address!]).ToArray();
        var targetFrame = targetRotation == null ? null : KinematicPoses.Orientation(node with { Rotation = targetRotation });
        var current = Evaluate(x);
        double damping = 0.01;
        int iterations = 0;
        string reason = "iteration_limit";
        while (!Reached(current) && iterations < maxIterations)
        {
            if (x.Length == 0)
            {
                reason = "no_free_axes";
                break;
            }
            iterations++;
            // Finite differences use physical commands and switch sides at a travel limit.
            var columns = new double[x.Length][];
            for (int i = 0; i < x.Length; i++)
            {
                var axis = variables[i];
                double h = Math.Max(0.0001, Math.Abs(x[i]) * 1e-8);
                double lo = Math.Max(axis.Min, x[i] - h), hi = Math.Min(axis.Max, x[i] + h);
                var sample = (double[])x.Clone();
                sample[i] = lo;
                var left = lo == x[i] ? current : Evaluate(sample);
                sample[i] = hi;
                var right = hi == x[i] ? current : Evaluate(sample);
                // At the rotation-log cut, choose a one-sided derivative.
                if (targetFrame != null && Dot(left.Residual[^3..], right.Residual[^3..]) < 0 &&
                    current.AngleErrorDeg > 179)
                {
                    if (Dot(current.Residual[^3..], right.Residual[^3..]) < 0)
                    {
                        right = current;
                        hi = x[i];
                    }
                    else
                    {
                        left = current;
                        lo = x[i];
                    }
                }
                columns[i] = left.Residual.Zip(right.Residual, (a, b) => hi == lo ? 0 : (b - a) / (hi - lo)).ToArray();
            }

            var scales = columns.Select(column => Math.Max(Norm(column), 1e-12)).ToArray();
            for (int i = 0; i < x.Length; i++)
            {
                double gradient = Dot(columns[i], current.Residual);
                if ((x[i] == variables[i].Min && gradient > 0) || (x[i] == variables[i].Max && gradient < 0))
                    Array.Clear(columns[i]);
                for (int j = 0; j < columns[i].Length; j++)
                    columns[i][j] /= scales[i];
            }

            bool improved = false;
            for (int attempt = 0; attempt < 12; attempt++)
            {
                double[] step = DampedStep(columns, current.Residual, damping);
                var trial = x.Select((value, i) => Math.Clamp(value + step[i] / scales[i],
                    variables[i].Min, variables[i].Max)).ToArray();
                if (!trial.SequenceEqual(x))
                {
                    var next = Evaluate(trial);
                    if (Reached(next) || next.Cost < current.Cost)
                    {
                        x = trial;
                        current = next;
                        damping = Math.Max(1e-9, damping / 3);
                        improved = true;
                        break;
                    }
                }
                damping *= 10;
            }
            if (!improved)
            {
                reason = "no_improving_step";
                break;
            }
        }

        var verified = Evaluate(x);
        bool converged = Reached(verified);
        return new(nodeId, referenceNodeId, converged ? "converged" : "not_converged",
            converged ? "within_tolerances" : reason, iterations, commands, verified.AxisPositions, verified.NodePositions,
            verified.Point, verified.Matrix, verified.PositionErrorMm, verified.AngleErrorDeg,
            positionToleranceMm, angleToleranceDeg);

        bool Reached(Evaluation result) => (result.PositionErrorMm ?? 0) <= positionToleranceMm &&
            (result.AngleErrorDeg ?? 0) <= angleToleranceDeg;

        Evaluation Evaluate(double[] values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < values.Length; i++)
                commands[variables[i].Address!] = values[i];

            var poses = KinematicPoses.Solve(tree, JsonSerializer.SerializeToElement(commands))
                .ToDictionary(p => p.Node.Id, StringComparer.Ordinal);
            var matrix = poses[nodeId].World;
            if (referenceNodeId != null)
                matrix = Relative(poses[referenceNodeId].World, matrix);
            var point = Translation.Select((entry, row) => matrix[entry] + (localPoint == null ? 0 :
                matrix[4 * row] * localPoint[0] + matrix[4 * row + 1] * localPoint[1] +
                matrix[4 * row + 2] * localPoint[2])).ToArray();
            double[] linear = targetPoint == null ? [] : point.Zip(targetPoint, (a, b) => a - b).ToArray();
            double[] angular = targetFrame == null ? [] : RotationVector(Relative(targetFrame, matrix));
            // Scale each residual by its tolerance, with a common normalization to prevent overflow.
            double normal = Math.Min(positionToleranceMm, angleToleranceDeg);
            var residual = linear.Select(v => v * (normal / positionToleranceMm))
                .Concat(angular.Select(v => v * (normal / angleToleranceDeg))).ToArray();
            double cost = Norm(residual);
            double? positionError = targetPoint == null ? null : Norm(linear);
            double? angularError = targetFrame == null ? null : Norm(angular);
            if (!double.IsFinite(cost) || matrix.Any(v => !double.IsFinite(v)) || point.Any(v => !double.IsFinite(v))
                || positionError is double p && !double.IsFinite(p) || angularError is double a && !double.IsFinite(a))
                throw new McpException("Solve goal exceeds the numeric range.");
            var axisPositions = poses.Values.Where(p => (p.Node.Address ?? p.Node.Drive?.OutputAddress) != null)
                .ToDictionary(p => (p.Node.Address ?? p.Node.Drive!.OutputAddress)!, p => p.Position!.Value);
            var nodePositions = poses.Values.Where(p => p.Position.HasValue)
                .ToDictionary(p => p.Node.Id, p => p.Position!.Value, StringComparer.Ordinal);
            return new(matrix, point, residual, positionError, angularError, cost, axisPositions, nodePositions);
        }
    }

    private static double[] Relative(double[] reference, double[] target)
    {
        var result = new double[16];
        result[15] = 1;
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
                for (int k = 0; k < 3; k++)
                    result[4 * row + col] += reference[4 * k + row] * target[4 * k + col];
            for (int k = 0; k < 3; k++)
                result[4 * row + 3] += reference[4 * k + row] * (target[4 * k + 3] - reference[4 * k + 3]);
        }
        return result;
    }

    private static double[] RotationVector(double[] matrix)
    {
        double trace = matrix[0] + matrix[5] + matrix[10];
        double[] skew = [matrix[9] - matrix[6], matrix[2] - matrix[8], matrix[4] - matrix[1]];
        double sine = Norm(skew) / 2;
        double cosine = Math.Clamp((trace - 1) / 2, -1, 1);
        double degrees = Math.Atan2(sine, cosine) * (180 / Math.PI);
        if (cosine >= 0 || sine > 1e-5)
            return skew.Select(v => v * (sine == 0 ? 0 : degrees / (2 * sine))).ToArray();

        // Recover an axis from the symmetric part, which is well conditioned near 180°.
        int pivot = Enumerable.Range(0, 3).MaxBy(i => matrix[5 * i]);
        double component = Math.Sqrt((matrix[5 * pivot] - cosine) / (1 - cosine));
        double[] axis = Enumerable.Range(0, 3).Select(i => i == pivot ? component :
            (matrix[4 * i + pivot] + matrix[4 * pivot + i]) / (2 * (1 - cosine) * component)).ToArray();
        double sign = Dot(skew, axis) < 0 ? -1 : 1;
        return axis.Select(v => v * (sign * degrees)).ToArray();
    }

    private static double Dot(double[] a, double[] b) => a.Zip(b, (x, y) => x * y).Sum();
    private static double Norm(double[] vector) => vector.Aggregate(0.0, double.Hypot);

    private static double[] DampedStep(double[][] columns, double[] residual, double damping)
    {
        // Cholesky solve of the damped, column-scaled normal equations.
        int count = columns.Length;
        var lower = new double[count, count];
        var step = new double[count];
        for (int row = 0; row < count; row++)
        {
            for (int col = 0; col <= row; col++)
            {
                double value = Dot(columns[row], columns[col]);
                for (int k = 0; k < col; k++)
                    value -= lower[row, k] * lower[col, k];
                lower[row, col] = row == col ? Math.Sqrt(value + damping) : value / lower[col, col];
            }
            double rhs = -Dot(columns[row], residual);
            for (int k = 0; k < row; k++)
                rhs -= lower[row, k] * step[k];
            step[row] = rhs / lower[row, row];
        }
        for (int row = count - 1; row >= 0; row--)
        {
            for (int k = row + 1; k < count; k++)
                step[row] -= lower[k, row] * step[k];
            step[row] /= lower[row, row];
        }
        return step;
    }
}
