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
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 12;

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

    private static void BlockingFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
    }

    private static void PreJit(string? filterPattern)
    {
        if (filterPattern is not null && !string.Equals(filterPattern, "P6", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        for (int pass = 0; pass < 2; pass++)
        {
            for (int layout = 0; layout < 4; layout++)
            {
                for (int i = 0; i < 64; i++)
                {
                    bool touched = (i & 1) != 0;
                    _ = Dispatch("P6", Impl.Nam, layout, 64, touched, 256, 1);
                    _ = Dispatch("P6", Impl.ArrayPool, layout, 64, touched, 256, 1);
                    _ = Dispatch("P6", Impl.NewArray, layout, 64, touched, 256, 1);
                    _ = Dispatch("P6", Impl.Nam, layout, 65536, touched, 16, 1);
                    _ = Dispatch("P6", Impl.ArrayPool, layout, 65536, touched, 16, 1);
                    _ = Dispatch("P6", Impl.Nam, layout, 64, touched, 256, 2);
                    _ = Dispatch("P6", Impl.ArrayPool, layout, 64, touched, 256, 2);
                    _ = Dispatch("P6", Impl.NewArray, layout, 64, touched, 256, 2);
                }
            }

            Thread.Sleep(50);
        }

        BlockingFullGc();
    }

    private static readonly Impl[][] Permutations =
    [
        [Impl.Nam, Impl.ArrayPool, Impl.NewArray],
        [Impl.ArrayPool, Impl.Nam, Impl.NewArray],
        [Impl.Nam, Impl.NewArray, Impl.ArrayPool],
        [Impl.ArrayPool, Impl.NewArray, Impl.Nam],
        [Impl.NewArray, Impl.Nam, Impl.ArrayPool],
        [Impl.NewArray, Impl.ArrayPool, Impl.Nam],
    ];

    private static int OpsForCell(int size, bool touched)
    {
        if (!touched)
        {
            return size <= 4096 ? 200_000 : 100_000;
        }

        return size switch
        {
            <= 64 => 500_000,
            <= 4096 => 40_000,
            <= 131072 => 4_000,
            _ => 256,
        };
    }

    private static int NewArrayOpsForCell(int size, int ops) =>
        Math.Min(
            ops,
            size switch
            {
                < 65536 => ops,
                <= 131072 => 512,
                _ => 64,
            });

    private static bool RunCell(string pattern, int threads, int size, bool touched, int samples)
    {
        int ops = OpsForCell(size, touched);
        int warmOps = Math.Max(64, ops / 4);

        double warmPrev = 0;
        double warmLast = 0;
        for (int w = 0; w < 8; w++)
        {
            int layout = w & 3;
            int naWarm = size >= 65536 ? Math.Min(warmOps, 64) : warmOps;
            _ = MeasureOnce(pattern, Impl.NewArray, layout, size, touched, naWarm, threads);
            if (size >= 65536)
            {
                BlockingFullGc();
            }

            SampleMetric mNam = MeasureOnce(pattern, Impl.Nam, layout, size, touched, warmOps, threads);
            _ = MeasureOnce(pattern, Impl.ArrayPool, layout, size, touched, warmOps, threads);
            warmPrev = warmLast;
            warmLast = mNam.WallNs;
        }

        BlockingFullGc();

        string loadStart = ReadLoadAvg();
        SampleMetric[] namSamples = new SampleMetric[samples];
        SampleMetric[] apSamples = new SampleMetric[samples];
        SampleMetric[] naSamples = new SampleMetric[samples];

        for (int s = 0; s < samples; s++)
        {
            int layout = s & 3;
            Impl[] perm = Permutations[s % Permutations.Length];
            foreach (Impl impl in perm)
            {
                if (size >= 65536 && impl != Impl.NewArray)
                {
                    _ = Dispatch(pattern, impl, layout, size, touched, Math.Min(ops, 8), threads);
                }

                int implOps = impl == Impl.NewArray ? NewArrayOpsForCell(size, ops) : ops;
                SampleMetric m = MeasureOnce(pattern, impl, layout, size, touched, implOps, threads);
                switch (impl)
                {
                    case Impl.Nam: namSamples[s] = m; break;
                    case Impl.ArrayPool: apSamples[s] = m; break;
                    case Impl.NewArray: naSamples[s] = m; break;
                }

                if (impl == Impl.NewArray && size >= 65536)
                {
                    BlockingFullGc();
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
        long heapB = GC.GetTotalMemory(forceFullCollection: false);
        BlockingFullGc();
        heapB = GC.GetTotalMemory(forceFullCollection: false);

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
        Environment.ProcessCpuUsage cpu0 = Environment.CpuUsage;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long totalOps = Dispatch(pattern, impl, layout, size, touched, ops, threads);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long gc1 = GC.GetTotalAllocatedBytes(precise: true);
        Environment.ProcessCpuUsage cpu1 = Environment.CpuUsage;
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

    private static long Dispatch(string pattern, Impl impl, int layout, int size, bool touched, int ops, int threads)
    {
        if (!string.Equals(pattern, "P6", StringComparison.Ordinal))
        {
            throw new ArgumentException(pattern, nameof(pattern));
        }

        int pad = layout switch
        {
            0 => L0.Pad(s_padSeed),
            1 => L1.Pad(s_padSeed),
            2 => L2.Pad(s_padSeed),
            _ => L3.Pad(s_padSeed),
        };
        Interlocked.Add(ref s_sink, pad);

        if (threads == 1)
        {
            DispatchWorker(impl, layout, size, touched, ops);
        }
        else
        {
            GetP6Pool(threads).Run(impl, layout, size, touched, ops);
        }

        return (long)ops * threads;
    }

    private static void DispatchWorker(Impl impl, int layout, int size, bool touched, int ops)
    {
        if (touched)
        {
            switch (layout)
            {
                case 0: RunP6WorkerTouched<L0>(impl, size, ops); break;
                case 1: RunP6WorkerTouched<L1>(impl, size, ops); break;
                case 2: RunP6WorkerTouched<L2>(impl, size, ops); break;
                default: RunP6WorkerTouched<L3>(impl, size, ops); break;
            }
        }
        else
        {
            switch (layout)
            {
                case 0: RunP6WorkerUntouched<L0>(impl, size, ops); break;
                case 1: RunP6WorkerUntouched<L1>(impl, size, ops); break;
                case 2: RunP6WorkerUntouched<L2>(impl, size, ops); break;
                default: RunP6WorkerUntouched<L3>(impl, size, ops); break;
            }
        }
    }

    private sealed class P6WorkerPool : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly Barrier _startBarrier;
        private readonly Barrier _endBarrier;
        private Impl _impl;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P6WorkerPool(int count)
        {
            int helpers = count - 1;
            _startBarrier = new Barrier(count);
            _endBarrier = new Barrier(count);
            _threads = new Thread[helpers];
            for (int i = 0; i < helpers; i++)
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

                DispatchWorker(_impl, _layout, _size, _touched, _ops);
                _endBarrier.SignalAndWait();
            }
        }

        public void Run(Impl impl, int layout, int size, bool touched, int ops)
        {
            _impl = impl;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _startBarrier.SignalAndWait();
            DispatchWorker(impl, layout, size, touched, ops);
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP6WorkerUntouched<TPad>(Impl impl, int size, int ops)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(size);
        if (impl == Impl.Nam)
        {
            for (int i = 0; i < ops; i++)
            {
                Pooled<byte> lease = NativePool<byte>.RentSharedUninitialized(size);
                sum += lease.Length;
                lease.Dispose();
            }
        }
        else if (impl == Impl.ArrayPool)
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                sum += buf.Length;
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        else
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = new byte[size];
                sum += buf.Length;
            }
        }

        Interlocked.Add(ref s_sink, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP6WorkerTouched<TPad>(Impl impl, int size, int ops)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        long sum = 0;
        if (impl == Impl.Nam)
        {
            for (int i = 0; i < ops; i++)
            {
                Pooled<byte> lease = NativePool<byte>.RentShared(size, (byte)((i + p) & 0x7F));
                sum += ChecksumAllBytes(lease.AsSpan());
                lease.Dispose();
            }
        }
        else if (impl == Impl.ArrayPool)
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                Span<byte> s = buf.AsSpan(0, size);
                s.Fill((byte)((i + p) & 0x7F));
                sum += ChecksumAllBytes(s);
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        else
        {
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = new byte[size];
                buf.AsSpan().Fill((byte)((i + p) & 0x7F));
                sum += ChecksumAllBytes(buf);
            }
        }

        Interlocked.Add(ref s_sink, sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChecksumAllBytes(ReadOnlySpan<byte> span)
    {
        ref byte r0 = ref MemoryMarshal.GetReference(span);
        nint len = span.Length;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<byte>.Count;
            if (len == step * 2)
            {
                Vector<ulong> v = Unsafe.ReadUnaligned<Vector<ulong>>(ref r0)
                    + Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, step));
                return (long)Vector.Sum(v);
            }

            if (len >= step)
            {
                nint idx = 0;
                Vector<ulong> vsum0 = Vector<ulong>.Zero;
                Vector<ulong> vsum1 = Vector<ulong>.Zero;
                int step4 = step * 4;
                for (; idx <= len - step4; idx += step4)
                {
                    Vector<ulong> a = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx));
                    Vector<ulong> b = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + step));
                    Vector<ulong> c = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + (step * 2)));
                    Vector<ulong> d = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + (step * 3)));
                    vsum0 += a + c;
                    vsum1 += b + d;
                }

                Vector<ulong> vsum = vsum0 + vsum1;
                for (; idx <= len - step; idx += step)
                {
                    vsum += Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx));
                }

                long vecAcc = (long)Vector.Sum(vsum);
                for (; idx < len; idx++)
                {
                    vecAcc += Unsafe.Add(ref r0, idx);
                }

                return vecAcc;
            }
        }

        long acc = 0;
        for (nint i = 0; i < len; i++)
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
