#pragma warning disable CA1303, HLQ013 // Measurement tool: literals and plain loops.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class PoolRedesignBenchmark
{
    private const int ElementLength = 64;
    private const int DefaultIterations = 2_000_000;
    private const int DefaultSamples = 9;
    private const int LayoutCount = 8;
    private static volatile int s_padSeed = 17;

    private interface ILayoutPad
    {
        static abstract int Pad(int x);
    }

    private readonly struct L0 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x; }
    private readonly struct L1 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x ^ 0x5A; }
    private readonly struct L2 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => BitOperations.RotateLeft((uint)x, 3) is var r ? (int)r ^ 3 : 0; }
    private readonly struct L3 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 3) ^ (x >> 2)) + 7; }
    private readonly struct L4 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 5 + 11) ^ (x >> 3)) + (x & 15); }
    private readonly struct L5 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 7 + 13) ^ (x >> 4)) + ((x << 1) & 31) ^ 0x33; }
    private readonly struct L6 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 9 + 17) ^ (x >> 5)) + ((x << 2) & 63) ^ (x * 11); }
    private readonly struct L7 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 13 + 23) ^ (x >> 6)) + ((x << 3) & 127) ^ (x * 15 + 5); }

    private static readonly string[] RowNames =
    [
        "RentShared",
        "Shared.Rent",
        "HeldInstance",
        "ArrayPool.Shared",
        "RentShared(using)",
        "ArrayPool(try)"
    ];

    internal static int Run(string[] args)
    {
        int iterations = DefaultIterations;
        int samples = DefaultSamples;
        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--iterations", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                iterations = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--samples", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                samples = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# Pool Redesign 8-Layout Rotated A/B Gate (elements={ElementLength} ints, iterations={iterations}, samples={samples}, detailedCounters={NativeMemoryDiagnostics.DetailedCountersEnabled})"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# UTC Start: {DateTimeOffset.UtcNow:O} load=\"{ReadLoadAvg()}\""));

        NativePool<int> held = NativePool<int>.Shared;

        // Cross both CoreCLR's Tier-0 -> Tier-1-Instrumented (~30 calls) and Dynamic-PGO back-edge
        // (~300K back-edges) -> Final-Tier-1 thresholds across all rows x 8 layouts before sampling.
        int warmIters = Math.Min(iterations, 10_000);
        for (int pass = 0; pass < 70; pass++)
        {
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                for (int row = 0; row < RowNames.Length; row++)
                {
                    _ = MeasureRowLayout(row, layout, warmIters, held);
                }
            }
        }

        Thread.Sleep(500);
        int settleIters = Math.Min(iterations, 50_000);
        for (int layout = 0; layout < LayoutCount; layout++)
        {
            for (int row = 0; row < RowNames.Length; row++)
            {
                _ = MeasureRowLayout(row, layout, settleIters, held);
            }
        }

        // Flat 1D tables indexed by ((row * samples + sample) * LayoutCount + layout).
        double[] cpuNs = new double[RowNames.Length * samples * LayoutCount];
        double[] wallNs = new double[RowNames.Length * samples * LayoutCount];
        long totalAllocDelta = 0;

        for (int s = 0; s < samples; s++)
        {
            string loadBefore = ReadLoadAvg();
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                int rotation = (s + layout) % RowNames.Length;
                for (int r = 0; r < RowNames.Length; r++)
                {
                    int row = (rotation + r) % RowNames.Length;
                    (double wNs, double cNs, long alloc) = MeasureRowLayout(row, layout, iterations, held);
                    int idx = ((row * samples + s) * LayoutCount) + layout;
                    wallNs[idx] = wNs;
                    cpuNs[idx] = cNs;
                    if (row != 3 && row != 5)
                    {
                        totalAllocDelta += alloc;
                    }
                }
            }

            string loadAfter = ReadLoadAvg();
            double rsCpu = MeanAcrossLayouts(cpuNs, samples, 0, s);
            double srCpu = MeanAcrossLayouts(cpuNs, samples, 1, s);
            double hiCpu = MeanAcrossLayouts(cpuNs, samples, 2, s);
            double apCpu = MeanAcrossLayouts(cpuNs, samples, 3, s);
            double rsuCpu = MeanAcrossLayouts(cpuNs, samples, 4, s);
            double aptCpu = MeanAcrossLayouts(cpuNs, samples, 5, s);
            double rsWall = MeanAcrossLayouts(wallNs, samples, 0, s);
            double srWall = MeanAcrossLayouts(wallNs, samples, 1, s);
            double hiWall = MeanAcrossLayouts(wallNs, samples, 2, s);
            double apWall = MeanAcrossLayouts(wallNs, samples, 3, s);
            double rsuWall = MeanAcrossLayouts(wallNs, samples, 4, s);
            double aptWall = MeanAcrossLayouts(wallNs, samples, 5, s);

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"sample={s + 1} cpu_ns[RentShared={rsCpu:F3} Shared.Rent={srCpu:F3} Held={hiCpu:F3} ArrayPool={apCpu:F3} RS_using={rsuCpu:F3} AP_try={aptCpu:F3}] "
                + $"cpu_ratio[RS/AP={rsCpu / apCpu:F4} SR/AP={srCpu / apCpu:F4} Held/AP={hiCpu / apCpu:F4} RS_using/AP_try={rsuCpu / aptCpu:F4}] "
                + $"wall_ns[RentShared={rsWall:F3} Shared.Rent={srWall:F3} Held={hiWall:F3} ArrayPool={apWall:F3} RS_using={rsuWall:F3} AP_try={aptWall:F3}] "
                + $"load=\"{loadBefore} -> {loadAfter}\""));
        }

        Console.WriteLine();
        Console.WriteLine("# Per-Layout Medians Across Samples (CPU ns/op)");
        for (int row = 0; row < RowNames.Length; row++)
        {
            double[] layoutMedians = new double[LayoutCount];
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                double[] vals = new double[samples];
                for (int s = 0; s < samples; s++)
                {
                    vals[s] = cpuNs[((row * samples + s) * LayoutCount) + layout];
                }

                layoutMedians[layout] = Median(vals);
            }

            double meanOfMedians = layoutMedians.Average();
            double minL = layoutMedians.Min();
            double maxL = layoutMedians.Max();
            string perLayout = string.Join(", ", layoutMedians.Select(static v => v.ToString("F3", CultureInfo.InvariantCulture)));
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"row={RowNames[row],-16} mean_of_8_layout_medians={meanOfMedians:F3} ns/op layout_range=[{minL:F3}..{maxL:F3}] layout_spread={maxL - minL:F3} layouts=[{perLayout}]"));
        }

        Console.WriteLine();
        Console.WriteLine("# Gate Verification Across Samples (8-layout mean Process CPU ns/op per sample vs matched ArrayPool.Shared baseline)");
        bool cpuAllPassed = PrintGateTable(cpuNs, samples, "gate_cpu");
        Console.WriteLine();
        Console.WriteLine("# Gate Verification Across Samples (8-layout mean Wall ns/op per sample vs matched ArrayPool.Shared baseline)");
        bool wallAllPassed = PrintGateTable(wallNs, samples, "gate_wall");

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"nam_managed_alloc_bytes={totalAllocDelta}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"# UTC End: {DateTimeOffset.UtcNow:O} cpu_gate_pass={cpuAllPassed} wall_gate_pass={wallAllPassed}"));
        return 0;
    }

    private static bool PrintGateTable(double[] table, int samples, string tag)
    {
        bool allPassed = true;
        ReadOnlySpan<(int Row, int BaselineRow)> comparisons =
        [
            (0, 3),
            (1, 3),
            (2, 3),
            (4, 5)
        ];
        foreach ((int row, int baseRow) in comparisons)
        {
            double[] rowMeans = new double[samples];
            double[] apMeans = new double[samples];
            double[] margins = new double[samples];
            double[] ratios = new double[samples];
            for (int s = 0; s < samples; s++)
            {
                rowMeans[s] = MeanAcrossLayouts(table, samples, row, s);
                apMeans[s] = MeanAcrossLayouts(table, samples, baseRow, s);
                margins[s] = apMeans[s] - rowMeans[s];
                ratios[s] = rowMeans[s] / apMeans[s];
            }

            double iqrSpread = Iqr(rowMeans);
            double fullRange = rowMeans.Max() - rowMeans.Min();
            double minMargin = margins.Min();
            double medianRatio = Median(ratios);
            bool fasterEverySample = minMargin > 0;
            bool beatsTwiceIqr = minMargin > 2.0 * iqrSpread;
            bool beatsTwiceRange = minMargin > 2.0 * fullRange;
            if (row == 0 && (!fasterEverySample || !beatsTwiceIqr))
            {
                allPassed = false;
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{tag} row={RowNames[row],-18} vs={RowNames[baseRow],-16} median_ns={Median(rowMeans):F3} min_ns={rowMeans.Min():F3} "
                + $"ap_median_ns={Median(apMeans):F3} median_ratio={medianRatio:F4} min_margin_ns={minMargin:F3} "
                + $"sample_iqr={iqrSpread:F3} sample_range={fullRange:F3} faster_every_sample={fasterEverySample} "
                + $"margin_gt_2x_iqr={beatsTwiceIqr} margin_gt_2x_range={beatsTwiceRange}"));
        }

        return allPassed;
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureRowLayout(int row, int layout, int iterations, NativePool<int> held)
    {
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long wallBefore = Stopwatch.GetTimestamp();

        long sink = row switch
        {
            0 => DispatchRentShared(layout, iterations),
            1 => DispatchSharedRent(layout, iterations),
            2 => DispatchHeldInstance(layout, iterations, held),
            3 => DispatchArrayPool(layout, iterations),
            4 => DispatchRentSharedUsing(layout, iterations),
            _ => DispatchArrayPoolTry(layout, iterations)
        };

        double wallMs = Stopwatch.GetElapsedTime(wallBefore).TotalMilliseconds;
        double cpuMs = (Environment.CpuUsage.TotalTime - cpuBefore).TotalMilliseconds;
        long alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        GC.KeepAlive(sink);
        return (wallMs * 1_000_000.0 / iterations, cpuMs * 1_000_000.0 / iterations, alloc);
    }

    private static long DispatchRentShared(int layout, int iterations) => layout switch
    {
        0 => RunRentShared<L0>(iterations),
        1 => RunRentShared<L1>(iterations),
        2 => RunRentShared<L2>(iterations),
        3 => RunRentShared<L3>(iterations),
        4 => RunRentShared<L4>(iterations),
        5 => RunRentShared<L5>(iterations),
        6 => RunRentShared<L6>(iterations),
        _ => RunRentShared<L7>(iterations)
    };

    private static long DispatchSharedRent(int layout, int iterations) => layout switch
    {
        0 => RunSharedRent<L0>(iterations),
        1 => RunSharedRent<L1>(iterations),
        2 => RunSharedRent<L2>(iterations),
        3 => RunSharedRent<L3>(iterations),
        4 => RunSharedRent<L4>(iterations),
        5 => RunSharedRent<L5>(iterations),
        6 => RunSharedRent<L6>(iterations),
        _ => RunSharedRent<L7>(iterations)
    };

    private static long DispatchHeldInstance(int layout, int iterations, NativePool<int> pool) => layout switch
    {
        0 => RunHeldInstance<L0>(iterations, pool),
        1 => RunHeldInstance<L1>(iterations, pool),
        2 => RunHeldInstance<L2>(iterations, pool),
        3 => RunHeldInstance<L3>(iterations, pool),
        4 => RunHeldInstance<L4>(iterations, pool),
        5 => RunHeldInstance<L5>(iterations, pool),
        6 => RunHeldInstance<L6>(iterations, pool),
        _ => RunHeldInstance<L7>(iterations, pool)
    };

    private static long DispatchArrayPool(int layout, int iterations) => layout switch
    {
        0 => RunArrayPool<L0>(iterations),
        1 => RunArrayPool<L1>(iterations),
        2 => RunArrayPool<L2>(iterations),
        3 => RunArrayPool<L3>(iterations),
        4 => RunArrayPool<L4>(iterations),
        5 => RunArrayPool<L5>(iterations),
        6 => RunArrayPool<L6>(iterations),
        _ => RunArrayPool<L7>(iterations)
    };

    private static long DispatchRentSharedUsing(int layout, int iterations) => layout switch
    {
        0 => RunRentSharedUsing<L0>(iterations),
        1 => RunRentSharedUsing<L1>(iterations),
        2 => RunRentSharedUsing<L2>(iterations),
        3 => RunRentSharedUsing<L3>(iterations),
        4 => RunRentSharedUsing<L4>(iterations),
        5 => RunRentSharedUsing<L5>(iterations),
        6 => RunRentSharedUsing<L6>(iterations),
        _ => RunRentSharedUsing<L7>(iterations)
    };

    private static long DispatchArrayPoolTry(int layout, int iterations) => layout switch
    {
        0 => RunArrayPoolTry<L0>(iterations),
        1 => RunArrayPoolTry<L1>(iterations),
        2 => RunArrayPoolTry<L2>(iterations),
        3 => RunArrayPoolTry<L3>(iterations),
        4 => RunArrayPoolTry<L4>(iterations),
        5 => RunArrayPoolTry<L5>(iterations),
        6 => RunArrayPoolTry<L6>(iterations),
        _ => RunArrayPoolTry<L7>(iterations)
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunRentShared<TPad>(int iterations)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            Pooled<int> lease = NativePool<int>.RentShared(ElementLength, 1);
            sum += lease.AsSpan()[0];
            lease.Dispose();
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunSharedRent<TPad>(int iterations)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            Pooled<int> lease = NativePool<int>.Shared.Rent(ElementLength, 1);
            sum += lease.AsSpan()[0];
            lease.Dispose();
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunHeldInstance<TPad>(int iterations, NativePool<int> pool)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            Pooled<int> lease = pool.Rent(ElementLength, 1);
            sum += lease.AsSpan()[0];
            lease.Dispose();
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunArrayPool<TPad>(int iterations)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            int[] array = ArrayPool<int>.Shared.Rent(ElementLength);
            Span<int> span = array.AsSpan(0, ElementLength);
            span.Fill(1);
            sum += span[0];
            ArrayPool<int>.Shared.Return(array);
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunRentSharedUsing<TPad>(int iterations)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            using Pooled<int> lease = NativePool<int>.RentShared(ElementLength, 1);
            sum += lease.AsSpan()[0];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunArrayPoolTry<TPad>(int iterations)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_padSeed);
        for (int i = 0; i < iterations; i++)
        {
            int[] array = ArrayPool<int>.Shared.Rent(ElementLength);
            try
            {
                Span<int> span = array.AsSpan(0, ElementLength);
                span.Fill(1);
                sum += span[0];
            }
            finally
            {
                ArrayPool<int>.Shared.Return(array);
            }
        }

        return sum;
    }

    private static double MeanAcrossLayouts(double[] table, int samples, int row, int sample)
    {
        double sum = 0;
        int baseIdx = (row * samples + sample) * LayoutCount;
        for (int l = 0; l < LayoutCount; l++)
        {
            sum += table[baseIdx + l];
        }

        return sum / LayoutCount;
    }

    private static double Median(ReadOnlySpan<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static double Iqr(ReadOnlySpan<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        int q1 = sorted.Length / 4;
        int q3 = (3 * sorted.Length) / 4;
        return sorted[q3] - sorted[q1];
    }

    private static string ReadLoadAvg() =>
        File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "n/a";
}
