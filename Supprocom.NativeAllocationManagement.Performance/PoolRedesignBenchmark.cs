#pragma warning disable CA1303, HLQ013 // Measurement tool: literals and plain loops.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
        bool gateMatrix = false;
        int? filterThreads = null;
        int? filterLen = null;
        string? filterMode = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--gate-matrix", StringComparison.Ordinal))
            {
                gateMatrix = true;
            }
            else if (string.Equals(args[i], "--iterations", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                iterations = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--samples", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                samples = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--threads", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                filterThreads = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--length", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                filterLen = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--mode", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                filterMode = args[++i];
            }
        }

        if (gateMatrix)
        {
            return RunGateMatrix(samples, filterThreads, filterLen, filterMode);
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# Pool Redesign 8-Layout Rotated A/B Gate (elements={ElementLength} ints, iterations={iterations}, samples={samples}, detailedCounters={NativeMemoryDiagnostics.DetailedCountersEnabled})"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# UTC Start: {DateTimeOffset.UtcNow:O} load=\"{ReadLoadAvg()}\""));

        NativePool<int> held = NativePool<int>.Shared;

        // CoreCLR 3-tier Dynamic-PGO warmup across all 6 rows x 8 layouts:
        // Window 1: Tier-0 -> CallCountingDelayMs (150 ms) -> 35 calls -> Instrumented Tier-1 (250 ms);
        // Window 2: Instrumented Tier-1 -> CallCountingDelayMs (150 ms) -> 40 PGO calls -> Final Tier-1 (350 ms).
        WarmAllRows(held, Math.Min(iterations, 128), passes: 1);
        Thread.Sleep(150);
        WarmAllRows(held, Math.Min(iterations, 128), passes: 35);
        Thread.Sleep(250);
        WarmAllRows(held, Math.Min(iterations, 256), passes: 1);
        Thread.Sleep(150);
        WarmAllRows(held, Math.Min(iterations, 512), passes: 40);
        Thread.Sleep(350);
        WarmAllRows(held, Math.Min(iterations, 20_000), passes: 1);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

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
            double marginIqr = Iqr(margins);
            double fullRange = rowMeans.Max() - rowMeans.Min();
            double medMargin = Median(margins);
            double minMargin = margins.Min();
            double medianRatio = Median(ratios);
            bool fasterEverySample = minMargin > 0;
            bool beatsTwiceIqr = medMargin > 2.0 * Math.Max(iqrSpread, marginIqr);
            bool minBeatsTwiceRange = minMargin > 2.0 * fullRange;
            if ((row == 0 || row == 1 || row == 2) && (!fasterEverySample || !beatsTwiceIqr))
            {
                allPassed = false;
            }

            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{tag} row={RowNames[row],-18} vs={RowNames[baseRow],-16} median_ns={Median(rowMeans):F3} min_ns={rowMeans.Min():F3} "
                + $"ap_median_ns={Median(apMeans):F3} median_ratio={medianRatio:F4} med_margin_ns={medMargin:F3} min_margin_ns={minMargin:F3} "
                + $"sample_iqr={iqrSpread:F3} margin_iqr={marginIqr:F3} sample_range={fullRange:F3} faster_every_sample={fasterEverySample} "
                + $"margin_gt_2x_iqr={beatsTwiceIqr} min_gt_2x_range={minBeatsTwiceRange}"));
        }

        return allPassed;
    }

    private static void WarmAllRows(NativePool<int> held, int iterations, int passes)
    {
        for (int pass = 0; pass < passes; pass++)
        {
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                for (int row = 0; row < RowNames.Length; row++)
                {
                    _ = MeasureRowLayout(row, layout, iterations, held);
                }
            }
        }
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureRowLayout(int row, int layout, int iterations, NativePool<int> held)
    {
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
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
        long alloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        double cpuMs = (Environment.CpuUsage.TotalTime - cpuBefore).TotalMilliseconds;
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

    private static long s_gateSink;

    private static readonly string[] GateArms =
    [
        "RentShared",
        "Shared.Rent",
        "HeldPool",
        "ArrayPool"
    ];

    private sealed class GateWorkerPool<TElement> : IDisposable
        where TElement : unmanaged
    {
        private readonly Thread[] _threads;
        private readonly Barrier _start;
        private readonly Barrier _end;
        private int _arm;
        private int _layout;
        private int _len;
        private bool _filled;
        private int _ops;
        private volatile bool _stop;

        internal GateWorkerPool(int count)
        {
            int helpers = count - 1;
            _start = new Barrier(count);
            _end = new Barrier(count);
            _threads = new Thread[helpers];
            for (int i = 0; i < helpers; i++)
            {
                Thread t = new(Loop) { IsBackground = true, Name = $"PoolGate-{count}-{i}" };
                _threads[i] = t;
                t.Start();
            }
        }

        private void Loop()
        {
            using NativePool<TElement> held = new();
            while (true)
            {
                _start.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                long s = DispatchGateWorker(_arm, _layout, _len, _filled, _ops, held);
                Interlocked.Add(ref s_gateSink, s);
                _end.SignalAndWait();
            }
        }

        public void Run(int arm, int layout, int len, bool filled, int ops, NativePool<TElement> callerHeld)
        {
            _arm = arm;
            _layout = layout;
            _len = len;
            _filled = filled;
            _ops = ops;
            _start.SignalAndWait();
            long s = DispatchGateWorker(arm, layout, len, filled, ops, callerHeld);
            Interlocked.Add(ref s_gateSink, s);
            _end.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _start.SignalAndWait();
            foreach (Thread t in _threads)
            {
                t.Join();
            }

            _start.Dispose();
            _end.Dispose();
        }
    }

    private static int OpsForGateCell(int length, bool filled) =>
        !filled
            ? (length <= 1024 ? 1_000_000 : 400_000)
            : length switch
            {
                <= 64 => 400_000,
                <= 1024 => 150_000,
                _ => 32_000
            };

    private static int RunGateMatrix(int samples, int? filterThreads, int? filterLen, string? filterMode)
    {
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# Shared-Pool & Held-Pool 8-Layout Rotated Gate Matrix UTC={DateTimeOffset.UtcNow:O} Samples={samples} Layouts={LayoutCount} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        (int Total, int Shared, int Held) ofInt = RunGateElement<int>("int", samples, filterThreads, filterLen, filterMode);
        (int Total, int Shared, int Held) ofQuad = RunGateElement<GateQuad>(nameof(GateQuad), samples, filterThreads, filterLen, filterMode);
        int totalCells = ofInt.Total + ofQuad.Total;
        int passedSharedCells = ofInt.Shared + ofQuad.Shared;
        int passedHeldCells = ofInt.Held + ofQuad.Held;

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"GATE_SUMMARY|SharedPassed={passedSharedCells}/{totalCells}|HeldPassed={passedHeldCells}/{totalCells}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_gateSink}"));
        return passedSharedCells == totalCells && passedHeldCells == totalCells ? 0 : 2;
    }

    private static (int Total, int Shared, int Held) RunGateElement<TElement>(
        string element,
        int samples,
        int? filterThreads,
        int? filterLen,
        string? filterMode)
        where TElement : unmanaged
    {
        int[] sizes = [16, 64, 1024, 16384];
        int[] threadCounts = [1, 2, 4];
        bool[] modes = [false, true];

        using NativePool<TElement> singleHeld = new();

        // CoreCLR 3-tier Dynamic-PGO warmup across all arms x 8 layouts (both chunk and standalone) before Cell 1:
        WarmAllGateLayouts(singleHeld, ops64: 128, passes: 1);
        Thread.Sleep(150);
        WarmAllGateLayouts(singleHeld, ops64: 128, passes: 14);
        Thread.Sleep(250);
        WarmAllGateLayouts(singleHeld, ops64: 256, passes: 1);
        Thread.Sleep(150);
        WarmAllGateLayouts(singleHeld, ops64: 512, passes: 16);
        Thread.Sleep(350);
        WarmAllGateLayouts(singleHeld, ops64: 4_000, passes: 1);

        int totalCells = 0;
        int passedSharedCells = 0;
        int passedHeldCells = 0;

        foreach (bool filled in modes)
        {
            string modeName = filled ? "filled" : "uninit";
            if (filterMode is not null && !string.Equals(filterMode, modeName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (int threads in threadCounts)
            {
                if (filterThreads is not null && filterThreads.Value != threads)
                {
                    continue;
                }

                using GateWorkerPool<TElement>? workerPool = threads > 1 ? new GateWorkerPool<TElement>(threads) : null;
                foreach (int len in sizes)
                {
                    if (filterLen is not null && filterLen.Value != len)
                    {
                        continue;
                    }

                    totalCells++;
                    (bool sharedOk, bool heldOk) = RunGateCell(element, len, filled, threads, samples, singleHeld, workerPool);
                    if (sharedOk)
                    {
                        passedSharedCells++;
                    }

                    if (heldOk)
                    {
                        passedHeldCells++;
                    }
                }
            }
        }

        return (totalCells, passedSharedCells, passedHeldCells);
    }

    private static void WarmAllGateLayouts<TElement>(
        NativePool<TElement> singleHeld,
        int ops64,
        int passes)
        where TElement : unmanaged
    {
        for (int pass = 0; pass < passes; pass++)
        {
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                for (int arm = 0; arm < GateArms.Length; arm++)
                {
                    _ = DispatchGate(arm, layout, 64, filled: false, opsPerThread: ops64, threads: 1, singleHeld, workerPool: null);
                    _ = DispatchGate(arm, layout, 64, filled: true, opsPerThread: ops64, threads: 1, singleHeld, workerPool: null);
                    _ = DispatchGate(arm, layout, 16384, filled: false, opsPerThread: 32, threads: 1, singleHeld, workerPool: null);
                }
            }
        }
    }

    private static (bool SharedOk, bool HeldOk) RunGateCell<TElement>(
        string element,
        int len,
        bool filled,
        int threads,
        int samples,
        NativePool<TElement> singleHeld,
        GateWorkerPool<TElement>? workerPool)
        where TElement : unmanaged
    {
        int opsPerLayout = Math.Max(2_000, OpsForGateCell(len, filled) / LayoutCount);
        int warmOps = Math.Max(512, opsPerLayout / 4);

        // Warm every worker thread's TLS pool + ArrayPool TLS bucket + Dynamic-PGO back-edges across all 8 layouts.
        double warmPrev = 0;
        double warmLast = 0;
        int warmPasses = Math.Max(8, (350_000 / (warmOps * LayoutCount)) + 4);
        for (int w = 0; w < warmPasses; w++)
        {
            double namSum = 0;
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                for (int arm = 0; arm < GateArms.Length; arm++)
                {
                    (double wNs, _, _) = MeasureGateOnce(arm, layout, len, filled, warmOps, threads, singleHeld, workerPool);
                    if (arm == 0)
                    {
                        namSum += wNs;
                    }
                }
            }

            warmPrev = warmLast;
            warmLast = namSum / LayoutCount;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        string loadStart = ReadLoadAvg();
        double[] wallMeans = new double[GateArms.Length * samples];
        double[] cpuMeans = new double[GateArms.Length * samples];
        long namManagedBytes = 0;

        for (int s = 0; s < samples; s++)
        {
            double[] armWallSum = new double[GateArms.Length];
            double[] armCpuSum = new double[GateArms.Length];
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                int rot = (s + layout) % GateArms.Length;
                for (int step = 0; step < GateArms.Length; step++)
                {
                    int arm = (rot + step) % GateArms.Length;
                    (double wNs, double cNs, long allocB) = MeasureGateOnce(arm, layout, len, filled, opsPerLayout, threads, singleHeld, workerPool);
                    armWallSum[arm] += wNs;
                    armCpuSum[arm] += cNs;
                    if (arm != 3)
                    {
                        namManagedBytes += Math.Max(0, allocB);
                    }
                }
            }

            for (int arm = 0; arm < GateArms.Length; arm++)
            {
                wallMeans[(arm * samples) + s] = armWallSum[arm] / LayoutCount;
                cpuMeans[(arm * samples) + s] = armCpuSum[arm] / LayoutCount;
            }
        }

        string loadEnd = ReadLoadAvg();
        string mode = filled ? "filled" : "uninit";

        bool rsOk = EvaluateAndPrintArm(mode, element, Unsafe.SizeOf<TElement>(), threads, len, "RentShared", 0, wallMeans, cpuMeans, samples, warmPrev, warmLast, namManagedBytes, loadStart, loadEnd);
        bool srOk = EvaluateAndPrintArm(mode, element, Unsafe.SizeOf<TElement>(), threads, len, "Shared.Rent", 1, wallMeans, cpuMeans, samples, warmPrev, warmLast, namManagedBytes, loadStart, loadEnd);
        bool hpOk = EvaluateAndPrintArm(mode, element, Unsafe.SizeOf<TElement>(), threads, len, "HeldPool", 2, wallMeans, cpuMeans, samples, warmPrev, warmLast, namManagedBytes, loadStart, loadEnd);
        return (rsOk && srOk, hpOk);
    }

    private static bool EvaluateAndPrintArm(
        string mode,
        string element,
        int elementBytes,
        int threads,
        int len,
        string armName,
        int armIdx,
        double[] wallMeans,
        double[] cpuMeans,
        int samples,
        double warmPrev,
        double warmLast,
        long namManagedBytes,
        string loadStart,
        string loadEnd)
    {
        double[] namWall = new double[samples];
        double[] apWall = new double[samples];
        double[] wallMargin = new double[samples];
        double[] wallRatio = new double[samples];
        double[] namCpu = new double[samples];
        double[] apCpu = new double[samples];
        double[] cpuMargin = new double[samples];
        double[] cpuRatio = new double[samples];

        for (int s = 0; s < samples; s++)
        {
            namWall[s] = wallMeans[(armIdx * samples) + s];
            apWall[s] = wallMeans[(3 * samples) + s];
            wallMargin[s] = apWall[s] - namWall[s];
            wallRatio[s] = namWall[s] / apWall[s];

            namCpu[s] = cpuMeans[(armIdx * samples) + s];
            apCpu[s] = cpuMeans[(3 * samples) + s];
            cpuMargin[s] = apCpu[s] - namCpu[s];
            cpuRatio[s] = namCpu[s] / apCpu[s];
        }

        double wallMedMargin = Median(wallMargin);
        double wallMinMargin = wallMargin.Min();
        double wallNamIqr = Iqr(namWall);
        double wallMarIqr = Iqr(wallMargin);
        bool wallPass = wallMinMargin > 0 && wallMedMargin > 2.0 * Math.Max(wallNamIqr, wallMarIqr);

        double cpuMedMargin = Median(cpuMargin);
        double cpuMinMargin = cpuMargin.Min();
        double cpuNamIqr = Iqr(namCpu);
        double cpuMarIqr = Iqr(cpuMargin);
        bool cpuPass = cpuMinMargin > 0 && cpuMedMargin > 2.0 * Math.Max(cpuNamIqr, cpuMarIqr);

        bool pass = wallPass && cpuPass;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"POOL_GATE|Mode={mode}|Element={element}|T={threads}|Len={len}|Bytes={len * elementBytes}|Arm={armName}|Pass={pass}(W={wallPass},C={cpuPass})"
            + $"|WallRatio={Median(wallRatio):F4}|NamWall={Median(namWall):F3}(min={namWall.Min():F3},iqr={wallNamIqr:F3})|ApWall={Median(apWall):F3}(min={apWall.Min():F3})"
            + $"|WallMedMar={wallMedMargin:F3}(min={wallMinMargin:F3},marIqr={wallMarIqr:F3})"
            + $"|CpuRatio={Median(cpuRatio):F4}|NamCpu={Median(namCpu):F3}(min={namCpu.Min():F3},iqr={cpuNamIqr:F3})|ApCpu={Median(apCpu):F3}(min={apCpu.Min():F3})"
            + $"|CpuMedMar={cpuMedMargin:F3}(min={cpuMinMargin:F3},marIqr={cpuMarIqr:F3})"
            + $"|Warm={warmPrev:F3}->{warmLast:F3}|ManagedB={namManagedBytes}|Load=\"{loadStart}->{loadEnd}\""));
        return pass;
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureGateOnce<TElement>(
        int arm,
        int layout,
        int len,
        bool filled,
        int opsPerThread,
        int threads,
        NativePool<TElement> singleHeld,
        GateWorkerPool<TElement>? workerPool)
        where TElement : unmanaged
    {
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long totalOps = DispatchGate(arm, layout, len, filled, opsPerThread, threads, singleHeld, workerPool);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        return (wallNs, cpuNs, allocB);
    }

    private static long DispatchGate<TElement>(
        int arm,
        int layout,
        int len,
        bool filled,
        int opsPerThread,
        int threads,
        NativePool<TElement> singleHeld,
        GateWorkerPool<TElement>? workerPool)
        where TElement : unmanaged
    {
        if (workerPool is null)
        {
            long s = DispatchGateWorker(arm, layout, len, filled, opsPerThread, singleHeld);
            Interlocked.Add(ref s_gateSink, s);
            return opsPerThread;
        }

        workerPool.Run(arm, layout, len, filled, opsPerThread, singleHeld);
        return (long)opsPerThread * threads;
    }

    private static long DispatchGateWorker<TElement>(int arm, int layout, int len, bool filled, int ops, NativePool<TElement> held)
        where TElement : unmanaged =>
        layout switch
        {
            0 => RunGateBody<L0, TElement>(arm, len, filled, ops, held),
            1 => RunGateBody<L1, TElement>(arm, len, filled, ops, held),
            2 => RunGateBody<L2, TElement>(arm, len, filled, ops, held),
            3 => RunGateBody<L3, TElement>(arm, len, filled, ops, held),
            4 => RunGateBody<L4, TElement>(arm, len, filled, ops, held),
            5 => RunGateBody<L5, TElement>(arm, len, filled, ops, held),
            6 => RunGateBody<L6, TElement>(arm, len, filled, ops, held),
            _ => RunGateBody<L7, TElement>(arm, len, filled, ops, held),
        };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunGateBody<TPad, TElement>(int arm, int len, bool filled, int ops, NativePool<TElement> held)
        where TPad : struct, ILayoutPad
        where TElement : unmanaged
    {
        long sum = TPad.Pad(s_padSeed);
        if (!filled)
        {
            switch (arm)
            {
                case 0:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = NativePool<TElement>.RentSharedUninitialized(len);
                        sum += lease.Length;
                        lease.Dispose();
                    }

                    break;
                case 1:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = NativePool<TElement>.Shared.RentUninitialized(len);
                        sum += lease.Length;
                        lease.Dispose();
                    }

                    break;
                case 2:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = held.RentUninitialized(len);
                        sum += lease.Length;
                        lease.Dispose();
                    }

                    break;
                default:
                    for (int i = 0; i < ops; i++)
                    {
                        TElement[] arr = ArrayPool<TElement>.Shared.Rent(len);
                        sum += arr.Length;
                        ArrayPool<TElement>.Shared.Return(arr);
                    }

                    break;
            }
        }
        else
        {
            switch (arm)
            {
                case 0:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = NativePool<TElement>.RentShared(len, GateValue<TElement>());
                        sum += FirstInt(ref lease.AsSpan()[0]);
                        lease.Dispose();
                    }

                    break;
                case 1:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = NativePool<TElement>.Shared.Rent(len, GateValue<TElement>());
                        sum += FirstInt(ref lease.AsSpan()[0]);
                        lease.Dispose();
                    }

                    break;
                case 2:
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<TElement> lease = held.Rent(len, GateValue<TElement>());
                        sum += FirstInt(ref lease.AsSpan()[0]);
                        lease.Dispose();
                    }

                    break;
                default:
                    for (int i = 0; i < ops; i++)
                    {
                        TElement[] arr = ArrayPool<TElement>.Shared.Rent(len);
                        Span<TElement> s = arr.AsSpan(0, len);
                        s.Fill(GateValue<TElement>());
                        sum += FirstInt(ref s[0]);
                        ArrayPool<TElement>.Shared.Return(arr);
                    }

                    break;
            }
        }

        return sum;
    }

    // The value a filled cell writes: ones, in an element of either type.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TElement GateValue<TElement>()
        where TElement : unmanaged =>
        typeof(TElement) == typeof(int)
            ? Unsafe.BitCast<int, TElement>(1)
            : Unsafe.BitCast<GateQuad, TElement>(new GateQuad(1, 1, 1, 1));

    // An element's first int, which each filled operation reads back.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FirstInt<TElement>(ref TElement element)
        where TElement : unmanaged =>
        Unsafe.As<TElement, int>(ref element);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GateQuad(int A, int B, int C, int D);
}
