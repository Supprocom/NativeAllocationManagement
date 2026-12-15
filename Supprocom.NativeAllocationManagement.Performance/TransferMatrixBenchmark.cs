using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class TransferMatrixBenchmark
{
    private static long s_sink;
    private static volatile int s_padSeed = 23;

    private interface ILayoutPad
    {
        static abstract int Pad(int x);
    }

    private readonly struct L0 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x; }
    private readonly struct L1 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => (x ^ 0x5A) + 3; }
    private readonly struct L2 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => (int)BitOperations.RotateLeft((uint)x, 5) ^ 11; }
    private readonly struct L3 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 7 + 13) ^ (x >> 3)) + (x & 31); }

    private enum Impl
    {
        Nam = 0,
        ArrayPool = 1,
        NewArray = 2,
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SampleMetric(
        double WallNs,
        double CpuNs,
        double UserNs,
        double SysNs,
        double ManagedBytes,
        double NativeAllocs,
        long SteadyNativeBytes,
        long MaxRssKiB);

    internal static Task<int> RunCommandAsync(string[] args)
    {
        args = args[1..];
        if (args.Length > 0 && args[0] is "--profile")
        {
            string pat = args[1];
            Impl impl = Enum.Parse<Impl>(args[2], ignoreCase: true);
            int size = int.Parse(args[3], CultureInfo.InvariantCulture);
            bool touched = args[4] is "1";
            int ops = int.Parse(args[5], CultureInfo.InvariantCulture);
            int threads = args.Length > 6 ? int.Parse(args[6], CultureInfo.InvariantCulture) : 2;
            for (int w = 0; w < 36; w++)
            {
                _ = Dispatch(pat, impl, 0, size, touched, 16, threads);
            }
            _ = Dispatch(pat, impl, 0, size, touched, Math.Max(64, ops / 8), threads);
            _ = Dispatch(pat, impl, 0, size, touched, ops, threads);
            return Task.FromResult(s_sink == long.MinValue ? 1 : 0);
        }

        string? filterPattern = ReadOpt(args, "--pattern");
        int? filterThreads = ReadOpt(args, "--threads") is string th ? int.Parse(th, CultureInfo.InvariantCulture) : null;
        int? filterSize = ReadOpt(args, "--size") is string sz ? int.Parse(sz, CultureInfo.InvariantCulture) : null;
        int? filterTouch = ReadOpt(args, "--touch") is string tc ? int.Parse(tc, CultureInfo.InvariantCulture) : null;
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 7;

        PreJit(filterPattern);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# Multithreading Matrix Gate UTC={DateTimeOffset.UtcNow:O} Samples={samples} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        int[] sizes = [64, 4096, 65536, 131072, 1048576, 2097152];
        int totalCells = 0;
        int passedCells = 0;

        if (filterPattern is null || string.Equals(filterPattern, "P6", StringComparison.OrdinalIgnoreCase))
        {
            foreach (int threads in new[] { 1, 2, 4 })
            {
                if (filterThreads is not null && filterThreads.Value != threads)
                {
                    continue;
                }

                foreach (bool touched in new[] { false, true })
                {
                    if (filterTouch is not null && (filterTouch.Value != 0) != touched)
                    {
                        continue;
                    }

                    foreach (int size in sizes)
                    {
                        if (filterSize is not null && filterSize.Value != size)
                        {
                            continue;
                        }

                        totalCells++;
                        if (RunCell("P6", threads, size, touched, samples))
                        {
                            passedCells++;
                        }
                    }
                }
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY|Passed={passedCells}/{totalCells}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_sink}"));
        return Task.FromResult(passedCells == totalCells ? 0 : 2);
    }

    private static void PreJit(string? filterPattern)
    {
        if (filterPattern is not null && !string.Equals(filterPattern, "P6", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        for (int layout = 0; layout < 4; layout++)
        {
            for (int i = 0; i < 36; i++)
            {
                bool touched = (i & 1) != 0;
                _ = Dispatch("P6", Impl.Nam, layout, 64, touched, 16, 2);
                _ = Dispatch("P6", Impl.ArrayPool, layout, 64, touched, 16, 2);
                _ = Dispatch("P6", Impl.NewArray, layout, 64, touched, 16, 2);
            }
        }
    }

    private static int OpsForCell(int size, bool touched)
    {
        if (!touched)
        {
            return size switch
            {
                <= 4096 => 200_000,
                <= 131072 => 40_000,
                <= 1048576 => 6_000,
                _ => 3_000,
            };
        }

        return size switch
        {
            <= 64 => 200_000,
            <= 4096 => 40_000,
            <= 131072 => 4_000,
            _ => 256,
        };
    }

    private static bool RunCell(string pattern, int threads, int size, bool touched, int samples)
    {
        int ops = OpsForCell(size, touched);
        int warmOps = Math.Max(64, ops / 4);

        double warmPrev = 0;
        double warmLast = 0;
        for (int w = 0; w < 8; w++)
        {
            int layout = w & 3;
            SampleMetric mNam = MeasureOnce(pattern, Impl.Nam, layout, size, touched, warmOps, threads);
            _ = MeasureOnce(pattern, Impl.ArrayPool, layout, size, touched, warmOps, threads);
            int naWarm = size >= 65536 ? Math.Min(warmOps, 64) : warmOps;
            _ = MeasureOnce(pattern, Impl.NewArray, layout, size, touched, naWarm, threads);
            warmPrev = warmLast;
            warmLast = mNam.WallNs;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        string loadStart = ReadLoadAvg();
        SampleMetric[] namSamples = new SampleMetric[samples];
        SampleMetric[] apSamples = new SampleMetric[samples];
        SampleMetric[] naSamples = new SampleMetric[samples];

        for (int s = 0; s < samples; s++)
        {
            int layout = s & 3;
            for (int step = 0; step < 3; step++)
            {
                Impl impl = (Impl)((s + step) % 3);
                int implOps = impl == Impl.NewArray && size >= 65536 ? Math.Max(64, ops / 16) : ops;
                SampleMetric m = MeasureOnce(pattern, impl, layout, size, touched, implOps, threads);
                switch (impl)
                {
                    case Impl.Nam: namSamples[s] = m; break;
                    case Impl.ArrayPool: apSamples[s] = m; break;
                    case Impl.NewArray: naSamples[s] = m; break;
                }

                if (impl == Impl.NewArray && size >= 65536)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
            }
        }

        string loadEnd = ReadLoadAvg();

        double[] namWalls = [.. namSamples.Select(static x => x.WallNs)];
        double[] apWalls = [.. apSamples.Select(static x => x.WallNs)];
        double[] naWalls = [.. naSamples.Select(static x => x.WallNs)];
        double[] namCpus = [.. namSamples.Select(static x => x.CpuNs)];
        double[] apCpus = [.. apSamples.Select(static x => x.CpuNs)];
        double[] naCpus = [.. naSamples.Select(static x => x.CpuNs)];

        bool apBeatsNaWall = Median(apWalls) <= Median(naWalls);
        bool apBeatsNaCpu = Median(apCpus) <= Median(naCpus);
        string bestWallBaseName = apBeatsNaWall ? "ArrayPool" : "NewArray";
        string bestCpuBaseName = apBeatsNaCpu ? "ArrayPool" : "NewArray";

        double[] wallPairRatios = new double[samples];
        double[] cpuPairRatios = new double[samples];
        for (int s = 0; s < samples; s++)
        {
            double bestWall = Math.Min(apSamples[s].WallNs, naSamples[s].WallNs);
            double bestCpu = Math.Min(apSamples[s].CpuNs, naSamples[s].CpuNs);
            wallPairRatios[s] = namSamples[s].WallNs / Math.Max(1.0, bestWall);
            cpuPairRatios[s] = namSamples[s].CpuNs / Math.Max(1.0, bestCpu);
        }

        double medWallRatio = Median(wallPairRatios);
        double medCpuRatio = Median(cpuPairRatios);
        bool pass = medWallRatio <= 1.000 && medCpuRatio <= 1.000;

        double namMedWall = Median(namWalls);
        double namMinWall = namWalls.Min();
        double namWallIqr = Iqr(namWalls);
        double apMedWall = Median(apWalls);
        double naMedWall = Median(naWalls);

        double namMedCpu = Median(namCpus);
        double namMinCpu = namCpus.Min();
        double namCpuIqr = Iqr(namCpus);
        double apMedCpu = Median(apCpus);
        double naMedCpu = Median(naCpus);

        double medManagedB = Median([.. namSamples.Select(static x => x.ManagedBytes)]);
        double medNatAlloc = Median([.. namSamples.Select(static x => x.NativeAllocs)]);
        long steadyNatB = namSamples[^1].SteadyNativeBytes;
        long maxRssKiB = namSamples.Max(static x => x.MaxRssKiB);
        // Managed heap after a full collection: ArrayPool's kept arrays (all cells so far) sit here, as
        // NAM's kept blocks sit in SteadyNatB; both are process totals, read at the same point.
        long heapB = GC.GetTotalMemory(forceFullCollection: true);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CELL|Pat={pattern}|T={threads}|Size={size}|Touch={(touched ? 1 : 0)}|Pass={pass}"
            + $"|WallRatio={medWallRatio:F4}|CpuRatio={medCpuRatio:F4}"
            + $"|NamWall={namMedWall:F1}(min={namMinWall:F1},iqr={namWallIqr:F1})|ApWall={apMedWall:F1}|NaWall={naMedWall:F1}(best={bestWallBaseName})"
            + $"|NamCpu={namMedCpu:F1}(min={namMinCpu:F1},iqr={namCpuIqr:F1})|ApCpu={apMedCpu:F1}|NaCpu={naMedCpu:F1}(best={bestCpuBaseName})"
            + $"|Warm={warmPrev:F1}->{warmLast:F1}|ManagedB={medManagedB:F2}|NatAlloc={medNatAlloc:F4}|SteadyNatB={steadyNatB}|HeapB={heapB}|PeakRssKiB={maxRssKiB}|Load=\"{loadStart}->{loadEnd}\""));

        return pass;
    }

    private static SampleMetric MeasureOnce(
        string pattern,
        Impl impl,
        int layout,
        int size,
        bool touched,
        int ops,
        int threads)
    {
        NativeMemoryStatistics snap0 = NativeMemoryDiagnostics.Snapshot();
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        Environment.ProcessCpuUsage cpu0 = Environment.CpuUsage;
        long t0 = Stopwatch.GetTimestamp();

        long totalOps = Dispatch(pattern, impl, layout, size, touched, ops, threads);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        Environment.ProcessCpuUsage cpu1 = Environment.CpuUsage;
        long gc1 = GC.GetTotalAllocatedBytes(precise: true);
        NativeMemoryStatistics snap1 = NativeMemoryDiagnostics.Snapshot();

        double userNs = (cpu1.UserTime - cpu0.UserTime).TotalNanoseconds / totalOps;
        double sysNs = (cpu1.PrivilegedTime - cpu0.PrivilegedTime).TotalNanoseconds / totalOps;
        double managedB = Math.Max(0, gc1 - gc0) / (double)totalOps;
        double natAllocs = (snap1.AllocationCount - snap0.AllocationCount) / (double)totalOps;

        return new SampleMetric(
            WallNs: wallNs,
            CpuNs: userNs + sysNs,
            UserNs: userNs,
            SysNs: sysNs,
            ManagedBytes: managedB,
            NativeAllocs: natAllocs,
            SteadyNativeBytes: snap1.OutstandingNativeBytes,
            MaxRssKiB: PeakWorkingSetKiB());
    }

    private static long Dispatch(string pattern, Impl impl, int layout, int size, bool touched, int ops, int threads) =>
        layout switch
        {
            0 => ExecutePattern<L0>(pattern, impl, size, touched, ops, threads),
            1 => ExecutePattern<L1>(pattern, impl, size, touched, ops, threads),
            2 => ExecutePattern<L2>(pattern, impl, size, touched, ops, threads),
            _ => ExecutePattern<L3>(pattern, impl, size, touched, ops, threads),
        };

    private static long ExecutePattern<TPad>(
        string pattern,
        Impl impl,
        int size,
        bool touched,
        int ops,
        int threads)
        where TPad : struct, ILayoutPad
    {
        int pad = TPad.Pad(s_padSeed);
        Interlocked.Add(ref s_sink, pad);

        if (!string.Equals(pattern, "P6", StringComparison.Ordinal))
        {
            throw new ArgumentException(pattern, nameof(pattern));
        }

        RunConcurrentIndependent<TPad>(impl, size, touched, ops, threads);
        return (long)ops * threads;
    }

    private sealed class P6WorkerPool : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly Barrier _startBarrier;
        private readonly Barrier _endBarrier;
        private Action? _work;
        private volatile bool _stop;

        internal P6WorkerPool(int count)
        {
            _startBarrier = new Barrier(count + 1);
            _endBarrier = new Barrier(count + 1);
            _threads = new Thread[count];
            for (int i = 0; i < count; i++)
            {
                Thread t = new(WorkerLoop) { IsBackground = true, Name = $"P6Worker-{count}-{i}" };
                _threads[i] = t;
                t.Start();
            }
        }

        private void WorkerLoop()
        {
            while (true)
            {
                _startBarrier.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                _work!();
                _endBarrier.SignalAndWait();
            }
        }

        public void Run(Action work)
        {
            _work = work;
            _startBarrier.SignalAndWait();
            _endBarrier.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _startBarrier.SignalAndWait();
            foreach (Thread t in _threads)
            {
                t.Join();
            }
            _startBarrier.Dispose();
            _endBarrier.Dispose();
        }
    }

    private static P6WorkerPool? s_p6Pool2;
    private static P6WorkerPool? s_p6Pool4;

    private static P6WorkerPool GetP6Pool(int threads) =>
        threads == 2
            ? (s_p6Pool2 ??= new P6WorkerPool(2))
            : (s_p6Pool4 ??= new P6WorkerPool(threads));

    private static void RunConcurrentIndependent<TPad>(Impl impl, int size, bool touched, int opsPerThread, int threads)
        where TPad : struct, ILayoutPad
    {
        if (threads == 1)
        {
            RunP6Worker<TPad>(impl, size, touched, opsPerThread);
            return;
        }

        GetP6Pool(threads).Run(() => RunP6Worker<TPad>(impl, size, touched, opsPerThread));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP6Worker<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        long sum = 0;
        if (impl == Impl.Nam)
        {
            for (int i = 0; i < ops; i++)
            {
                Pooled<byte> lease = NativePool<byte>.RentSharedUninitialized(size);
                if (touched)
                {
                    Span<byte> s = lease.AsSpan();
                    s.Fill((byte)((i + p) & 0x7F));
                    sum += ChecksumAllBytes(s);
                }
                else
                {
                    sum += lease.Length;
                }
                lease.Dispose();
            }
        }
        else if (impl == Impl.ArrayPool)
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                if (touched)
                {
                    Span<byte> s = buf.AsSpan(0, size);
                    s.Fill((byte)((i + p) & 0x7F));
                    sum += ChecksumAllBytes(s);
                }
                else
                {
                    sum += buf.Length;
                }
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        else
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = new byte[size];
                if (touched)
                {
                    buf.AsSpan().Fill((byte)((i + p) & 0x7F));
                    sum += ChecksumAllBytes(buf);
                }
                else
                {
                    sum += buf.Length;
                }
            }
        }
        Interlocked.Add(ref s_sink, sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChecksumAllBytes(ReadOnlySpan<byte> span)
    {
        ref byte r0 = ref MemoryMarshal.GetReference(span);
        nint len = span.Length;
        nint i = 0;
        long acc = 0;
        if (Vector.IsHardwareAccelerated && len >= Vector<byte>.Count)
        {
            Vector<ulong> vsum = Vector<ulong>.Zero;
            int step = Vector<byte>.Count;
            for (; i <= len - step; i += step)
            {
                Vector<ulong> v = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, i));
                vsum += v;
            }
            for (int lane = 0; lane < Vector<ulong>.Count; lane++)
            {
                acc += (long)vsum[lane];
            }
        }
        for (; i < len; i++)
        {
            acc += Unsafe.Add(ref r0, i);
        }
        return acc;
    }

    private static string? ReadOpt(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }
        return null;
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
        return sorted[(3 * sorted.Length) / 4] - sorted[sorted.Length / 4];
    }

    private static string ReadLoadAvg() =>
        OperatingSystem.IsLinux() && File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "n/a";

    private static long PeakWorkingSetKiB()
    {
        using Process process = Process.GetCurrentProcess();
        return process.PeakWorkingSet64 / 1024;
    }
}
