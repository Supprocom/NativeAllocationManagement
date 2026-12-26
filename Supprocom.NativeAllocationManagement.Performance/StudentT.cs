namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Two-sided 95 percent critical values of Student's t distribution. Harness compiles this file too.</summary>
internal static class StudentT
{
    // The index is the number of degrees of freedom. Without one there is no bound.
    private static readonly double[] Exact =
    [
        double.PositiveInfinity,
        12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228,
        2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110, 2.101, 2.093, 2.086,
        2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042,
    ];

    // Sparser rows of the table past the last exact one, the largest first.
    private static readonly (int DegreesOfFreedom, double Value)[] Rows =
    [
        (120, 1.980),
        (60, 2.000),
        (40, 2.021),
    ];

    /// <summary>
    /// The critical value for the degrees of freedom. Between two rows of the table and above its last one, the row
    /// below decides, so an interval is never too narrow.
    /// </summary>
    internal static double Critical95(int degreesOfFreedom)
    {
        if (degreesOfFreedom < Exact.Length)
        {
            // UGG override: UGG1001
            // Why: Direct tests pass negative degrees of freedom and expect positive infinity instead of an out-of-range index.
            return Exact[Math.Max(degreesOfFreedom, 0)];
        }

        foreach ((int rowDegrees, double value) in Rows)
        {
            if (degreesOfFreedom >= rowDegrees)
            {
                return value;
            }
        }

        return Exact[^1];
    }
}
