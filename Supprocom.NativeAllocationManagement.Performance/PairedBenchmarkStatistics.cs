using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class PairedBenchmarkStatistics
{
    internal static double ConfidenceLower95(
        IReadOnlyCollection<double> samples)
    {
        // UGG override: UGG7001
        // Why: A spread needs at least two samples.
        if (samples.Count < 2)
        {
            return double.NaN;
        }

        double mean = samples.Average();
        double sumSquares = samples.Sum(value =>
            (value - mean) * (value - mean));
        double standardDeviation = Math.Sqrt(
            sumSquares / (samples.Count - 1));
        return mean - StudentT.Critical95(samples.Count - 1)
            * standardDeviation
            / Math.Sqrt(samples.Count);
    }

    internal static (double Lower, double Upper) RatioConfidence95(
        IReadOnlyCollection<double> ratios)
    {
        // UGG override: UGG7001
        // Why: A spread needs at least two samples.
        if (ratios.Count < 2
            || ratios.Any(static value =>
                value <= 0d || !double.IsFinite(value)))
        {
            return (double.NaN, double.NaN);
        }

        double[] logs = ratios
            .Select(static value => Math.Log(value))
            .ToArray();
        double mean = logs.Average();
        double sumSquares = logs.Sum(value =>
            (value - mean) * (value - mean));
        double standardDeviation = Math.Sqrt(
            sumSquares / (logs.Length - 1));
        double margin = StudentT.Critical95(logs.Length - 1)
            * standardDeviation
            / Math.Sqrt(logs.Length);
        return (Math.Exp(mean - margin), Math.Exp(mean + margin));
    }

    internal static double GeometricMean(
        IReadOnlyCollection<double> ratios) =>
        Math.Exp(ratios.Average(static value => Math.Log(value)));

    internal static double LogicalGigabytesPerSecond(
        long logicalBytes,
        double elapsedMilliseconds) =>
        logicalBytes
        / (1024d * 1024d * 1024d)
        / (elapsedMilliseconds / 1000d);

    internal static double Median(double[] sortedValues)
    {
        int middle = sortedValues.Length / 2;
        return (sortedValues.Length & 1) == 0
            ? (sortedValues[middle - 1]
                + sortedValues[middle]) / 2d
            : sortedValues[middle];
    }

    internal static double Milliseconds(long ticks) =>
        ticks * 1_000d / Stopwatch.Frequency;

    internal static ulong Checksum<T>(ReadOnlySpan<T> values)
        where T : unmanaged
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(values);
        ulong hash = 14_695_981_039_346_656_037UL;
        foreach (ref readonly byte value in bytes)
        {
            hash ^= value;
            hash *= 1_099_511_628_211UL;
        }

        return hash;
    }
}
