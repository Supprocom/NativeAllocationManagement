using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class StepAFloorFixedBenchmark
{
    private static long s_sink;
    private static volatile int s_padSeed = 23;
    private static long s_producerWaits;
    private static long s_consumerWaits;
    private static bool s_noopMode;
    private const int LinuxMadvHugePage = 14;
    private const int NoopRingCount = 128;
    private const int NoopRingMask = NoopRingCount - 1;
    private static nint[]? s_noopPtrRing;
    private static int s_noopPtrRingSize;
    private static SpinLock s_noopLifoLock = new(enableThreadOwnerTracking: false);
    private static int s_noopLifoCount;

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "madvise", ExactSpelling = true)]
    private static extern unsafe int UnixMadvise(void* addr, nuint length, int advice);

    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct NoopHandoff16
    {
        private readonly nint _pointer;
        private readonly int _length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NoopHandoff16(nint pointer, int length)
        {
            _pointer = pointer;
            _length = length;
        }

        internal int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Span<byte> AsSpan() => new((void*)_pointer, _length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Release()
        {
            if (_pointer != 0 && _length >= 512 * 1024)
            {
                ReturnNoopLarge(_pointer);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ReleaseAlwaysLifo()
        {
            if (_pointer != 0)
            {
                ReturnNoopLarge(_pointer);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint TakeNoopLarge()
    {
        bool taken = false;
        try
        {
            s_noopLifoLock.Enter(ref taken);
            int idx = --s_noopLifoCount;
            return s_noopPtrRing![idx];
        }
        finally
        {
            if (taken)
            {
                s_noopLifoLock.Exit(useMemoryBarrier: false);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReturnNoopLarge(nint ptr)
    {
        bool taken = false;
        try
        {
            s_noopLifoLock.Enter(ref taken);
            s_noopPtrRing![s_noopLifoCount++] = ptr;
        }
        finally
        {
            if (taken)
            {
                s_noopLifoLock.Exit(useMemoryBarrier: false);
            }
        }
    }

    private static unsafe void EnsureNoopRing(int size)
    {
        if (s_noopPtrRing is not null && s_noopPtrRingSize == size)
        {
            return;
        }

        FreeNoopRing();
        int slotCount = size >= 512 * 1024 ? 72 : NoopRingCount;
        nint[] ring = new nint[slotCount];
        nuint bytes = (nuint)Math.Max(64, size);
        nuint align = bytes >= 2 * 1024 * 1024 ? 2u * 1024 * 1024 : (bytes >= 4096 ? 4096u : 64u);
        foreach (ref nint slot in ring.AsSpan())
        {
            void* mem = NativeMemory.AlignedAlloc(bytes, align);
            if (OperatingSystem.IsLinux() && bytes >= 2 * 1024 * 1024)
            {
                _ = UnixMadvise(mem, bytes, LinuxMadvHugePage);
            }
            NativeMemory.Clear(mem, bytes);
            slot = (nint)mem;
        }

        s_noopPtrRing = ring;
        s_noopPtrRingSize = size;
        s_noopLifoCount = slotCount;
    }

    private static unsafe void FreeNoopRing()
    {
        if (s_noopPtrRing is null)
        {
            return;
        }

        foreach (nint ptr in s_noopPtrRing)
        {
            if (ptr != 0)
            {
                NativeMemory.AlignedFree((void*)ptr);
            }
        }

        s_noopPtrRing = null;
        s_noopPtrRingSize = 0;
    }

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

    private static readonly Impl[][] Permutations =
    [
        [Impl.Nam, Impl.ArrayPool, Impl.NewArray],
        [Impl.ArrayPool, Impl.Nam, Impl.NewArray],
        [Impl.Nam, Impl.NewArray, Impl.ArrayPool],
        [Impl.ArrayPool, Impl.NewArray, Impl.Nam],
        [Impl.NewArray, Impl.Nam, Impl.ArrayPool],
        [Impl.NewArray, Impl.ArrayPool, Impl.Nam],
    ];

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SampleMetric(
        double WallNs,
        double CpuNs,
        double ManagedBytes,
        double NativeAllocs,
        long SteadyNativeBytes,
        long MaxRssKiB,
        double ProdWaitsPerOp,
        double ConsWaitsPerOp);

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        args = args[1..];
        int round = ReadOpt(args, "--round") is string r ? int.Parse(r, CultureInfo.InvariantCulture) : 1;
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 8;
        string mode = ReadOpt(args, "--mode") ?? "floor";
        bool blowupOnly = string.Equals(mode, "blowup", StringComparison.OrdinalIgnoreCase);
        s_noopMode = string.Equals(mode, "noop-sanity", StringComparison.OrdinalIgnoreCase);

        if (blowupOnly)
        {
            await RunHoardBlowupCheckAsync().ConfigureAwait(false);
            return 0;
        }

        if (string.Equals(mode, "design-ab", StringComparison.OrdinalIgnoreCase))
        {
            await RunDesignNoteDecompositionAsync(samples).ConfigureAwait(false);
            return 0;
        }

        if (s_noopMode)
        {
            EnsureNoopRing(4096);
        }

        await PreJitFixedPgoAsync().ConfigureAwait(false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# Step A Fixed-Harness P1 {(s_noopMode ? "NoopSanity" : "Floor")} UTC={DateTimeOffset.UtcNow:O} Round={round} Mode={mode} Samples={samples} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        int[] forwardSizes = [64, 4096, 65536, 131072, 1048576, 2097152];
        int[] reverseSizes = [2097152, 1048576, 131072, 65536, 4096, 64];
        bool[] forwardTouches = [false, true];
        bool[] reverseTouches = [true, false];

        int[] sizes = round == 1 ? forwardSizes : reverseSizes;
        bool[] touches = round == 1 ? forwardTouches : reverseTouches;

        int totalCells = 0;
        int passedCells = 0;
        foreach (bool touched in touches)
        {
            foreach (int size in sizes)
            {
                totalCells++;
                if (await RunCellAsync(round, size, touched, samples).ConfigureAwait(false))
                {
                    passedCells++;
                }
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY|Mode={mode}|Round={round}|Passed={passedCells}/{totalCells}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_sink}"));
        FreeNoopRing();
        return passedCells == totalCells ? 0 : 2;
    }

    // Complete 4-epoch Dynamic-PGO warmup across all 4 layouts and all 3 symmetric arms using ops=256
    // (> 64 channel capacity) separated by 130ms delays so Tier-0 -> Tier-0 Instrumented -> Tier-1 PGO
    // background compilations finish for all 3 arms before Cell #1 begins.
    private static async Task PreJitFixedPgoAsync()
    {
        for (int epoch = 0; epoch < 4; epoch++)
        {
            int calls = epoch == 0 ? 8 : 40;
            for (int layout = 0; layout < 4; layout++)
            {
                for (int i = 0; i < calls; i++)
                {
                    bool touched = (i & 1) != 0;
                    int size = (i & 2) == 0 ? 64 : 4096;
                    await DispatchAsync(Impl.Nam, layout, size, touched, 256).ConfigureAwait(false);
                    await DispatchAsync(Impl.ArrayPool, layout, size, touched, 256).ConfigureAwait(false);
                    await DispatchAsync(Impl.NewArray, layout, size, touched, 256).ConfigureAwait(false);
                }
            }

            await Task.Delay(130).ConfigureAwait(false);
        }

        // Prime Gen0 ephemeral segment size, ThreadPool worker count, and initial 64B magazines
        // so Cell #1 starts in the exact same steady state as Cells #2..#12.
        for (int layout = 0; layout < 4; layout++)
        {
            await DispatchAsync(Impl.NewArray, layout, 64, false, 80_000).ConfigureAwait(false);
            await DispatchAsync(Impl.Nam, layout, 64, false, 80_000).ConfigureAwait(false);
            await DispatchAsync(Impl.ArrayPool, layout, 64, false, 80_000).ConfigureAwait(false);
        }

        BlockingFullGc();
    }

    private static void BlockingFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
    }

    private static int OpsForCell(int size, bool touched)
    {
        if (!touched)
        {
            return size switch
            {
                <= 4096 => 160_000,
                <= 131072 => 80_000,
                _ => 20_000,
            };
        }

        return size switch
        {
            <= 64 => 160_000,
            <= 4096 => 120_000,
            <= 65536 => 30_000,
            <= 131072 => 15_000,
            <= 1048576 => 2_560,
            _ => 1_280,
        };
    }

    private static async Task<bool> RunCellAsync(int round, int size, bool touched, int samples)
    {
        if (s_noopMode)
        {
            EnsureNoopRing(size);
        }

        int ops = OpsForCell(size, touched);
        int warmOps = Math.Max(128, ops / 4);

        double warmPrev = 0;
        double warmLast = 0;
        for (int w = 0; w < 8; w++)
        {
            int layout = w & 3;
            int naWarm = size >= 65536 ? Math.Min(warmOps, 128) : warmOps;
            _ = await MeasureOnceAsync(Impl.NewArray, layout, size, touched, naWarm).ConfigureAwait(false);
            if (size >= 65536)
            {
                BlockingFullGc();
            }

            SampleMetric mNam = await MeasureOnceAsync(Impl.Nam, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasureOnceAsync(Impl.ArrayPool, layout, size, touched, warmOps).ConfigureAwait(false);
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
                int implOps = impl == Impl.NewArray && size >= 65536 ? Math.Max(128, ops / 16) : ops;
                SampleMetric m = await MeasureOnceAsync(impl, layout, size, touched, implOps).ConfigureAwait(false);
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

        string bestWallBaseName = Median(apWalls) <= Median(naWalls) ? "ArrayPool" : "NewArray";
        string bestCpuBaseName = Median(apCpus) <= Median(naCpus) ? "ArrayPool" : "NewArray";

        double[] wallPairRatios = new double[samples];
        double[] cpuPairRatios = new double[samples];
        double[] naWallRatios = new double[samples];
        double[] naCpuRatios = new double[samples];
        for (int s = 0; s < samples; s++)
        {
            double bestWall = Math.Min(apSamples[s].WallNs, naSamples[s].WallNs);
            double bestCpu = Math.Min(apSamples[s].CpuNs, naSamples[s].CpuNs);
            wallPairRatios[s] = namSamples[s].WallNs / Math.Max(1.0, bestWall);
            cpuPairRatios[s] = namSamples[s].CpuNs / Math.Max(1.0, bestCpu);
            naWallRatios[s] = namSamples[s].WallNs / Math.Max(1.0, naSamples[s].WallNs);
            naCpuRatios[s] = namSamples[s].CpuNs / Math.Max(1.0, naSamples[s].CpuNs);
        }

        double medWallRatio = Median(wallPairRatios);
        double medCpuRatio = Median(cpuPairRatios);
        double medNaWallRatio = Median(naWallRatios);
        double medNaCpuRatio = Median(naCpuRatios);
        bool pass = s_noopMode
            ? (medNaWallRatio <= 1.000 && medNaCpuRatio <= 1.000)
            : (medWallRatio <= 1.000 && medCpuRatio <= 1.000);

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
        double medProdWaits = Median([.. namSamples.Select(static x => x.ProdWaitsPerOp)]);
        double medConsWaits = Median([.. namSamples.Select(static x => x.ConsWaitsPerOp)]);
        long steadyNatB = namSamples[^1].SteadyNativeBytes;
        long maxRssKiB = namSamples.Max(static x => x.MaxRssKiB);
        BlockingFullGc();
        long heapB = GC.GetTotalMemory(forceFullCollection: false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CELL|Mode={(s_noopMode ? "NoopSanity" : "Floor")}|Round={round}|Pat=P1|T=2|Size={size}|Touch={(touched ? 1 : 0)}|Pass={pass}"
            + $"|WallRatio={medWallRatio:F4}|CpuRatio={medCpuRatio:F4}|VsNaWallRatio={medNaWallRatio:F4}|VsNaCpuRatio={medNaCpuRatio:F4}"
            + $"|NamWall={namMedWall:F1}(min={namMinWall:F1},iqr={namWallIqr:F1})|ApWall={apMedWall:F1}|NaWall={naMedWall:F1}(best={bestWallBaseName})"
            + $"|NamCpu={namMedCpu:F1}(min={namMinCpu:F1},iqr={namCpuIqr:F1})|ApCpu={apMedCpu:F1}|NaCpu={naMedCpu:F1}(best={bestCpuBaseName})"
            + $"|ProdWaits={medProdWaits:F4}|ConsWaits={medConsWaits:F4}|Warm={warmPrev:F1}->{warmLast:F1}|ManagedB={medManagedB:F2}|NatAlloc={medNatAlloc:F4}|SteadyNatB={steadyNatB}|HeapB={heapB}|PeakRssKiB={maxRssKiB}|Load=\"{loadStart}->{loadEnd}\""));

        return pass;
    }

    private static async Task<SampleMetric> MeasureOnceAsync(Impl impl, int layout, int size, bool touched, int ops)
    {
        s_producerWaits = 0;
        s_consumerWaits = 0;
        NativeMemoryStatistics snap0 = NativeMemoryDiagnostics.Snapshot();
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        Environment.ProcessCpuUsage cpu0 = Environment.CpuUsage;
        long t0 = Stopwatch.GetTimestamp();

        await DispatchAsync(impl, layout, size, touched, ops).ConfigureAwait(false);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / ops;
        Environment.ProcessCpuUsage cpu1 = Environment.CpuUsage;
        long gc1 = GC.GetTotalAllocatedBytes(precise: true);
        NativeMemoryStatistics snap1 = NativeMemoryDiagnostics.Snapshot();

        double cpuNs = ((cpu1.UserTime - cpu0.UserTime) + (cpu1.PrivilegedTime - cpu0.PrivilegedTime)).TotalNanoseconds / ops;
        double managedB = Math.Max(0, gc1 - gc0) / (double)ops;
        double natAllocs = (snap1.AllocationCount - snap0.AllocationCount) / (double)ops;

        return new SampleMetric(
            WallNs: wallNs,
            CpuNs: cpuNs,
            ManagedBytes: managedB,
            NativeAllocs: natAllocs,
            SteadyNativeBytes: snap1.OutstandingNativeBytes,
            MaxRssKiB: PeakWorkingSetKiB(),
            ProdWaitsPerOp: (double)s_producerWaits / ops,
            ConsWaitsPerOp: (double)s_consumerWaits / ops);
    }

    private static Task DispatchAsync(Impl impl, int layout, int size, bool touched, int ops) =>
        layout switch
        {
            0 => RunOnePipelineAsync<L0>(impl, size, touched, ops),
            1 => RunOnePipelineAsync<L1>(impl, size, touched, ops),
            2 => RunOnePipelineAsync<L2>(impl, size, touched, ops),
            _ => RunOnePipelineAsync<L3>(impl, size, touched, ops),
        };

    private static ValueTask CountedWriteAsync<TItem>(ChannelWriter<TItem> writer, TItem item)
    {
        ValueTask write = writer.WriteAsync(item);
        if (!write.IsCompleted)
        {
            s_producerWaits++;
        }

        return write;
    }

    private static ValueTask<bool> CountedWaitAsync<TItem>(ChannelReader<TItem> reader)
    {
        ValueTask<bool> wait = reader.WaitToReadAsync();
        if (!wait.IsCompleted)
        {
            s_consumerWaits++;
        }

        return wait;
    }

    private static BoundedChannelOptions ChannelOpts() => new(64)
    {
        SingleWriter = true,
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    };

    // Three symmetric pipelines (each arm has its own producer/consumer state machines and zero dynamic arm branches).
    private static async Task RunOnePipelineAsync<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int pad = TPad.Pad(s_padSeed);
        Interlocked.Add(ref s_sink, pad);

        switch (impl)
        {
            case Impl.Nam when s_noopMode:
                {
                    Channel<NoopHandoff16> ch = Channel.CreateBounded<NoopHandoff16>(ChannelOpts());
                    ChannelWriter<NoopHandoff16> w = ch.Writer;
                    ChannelReader<NoopHandoff16> r = ch.Reader;
                    nint[] ring = s_noopPtrRing!;
                    bool largeLifo = size >= 512 * 1024;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            nint ptr = largeLifo ? TakeNoopLarge() : ring[i & NoopRingMask];
                            NoopHandoff16 item = new(ptr, size);
                            if (touched)
                            {
                                item.AsSpan().Fill((byte)((i + p) & 0x7F));
                            }
                            await CountedWriteAsync(w, item).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out NoopHandoff16 item))
                            {
                                sum += touched ? ChecksumAllBytes(item.AsSpan()) : item.Length;
                                item.Release();
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }

            case Impl.Nam:
                {
                    Channel<NativeHandoffFloor<byte>> ch = Channel.CreateBounded<NativeHandoffFloor<byte>>(ChannelOpts());
                    ChannelWriter<NativeHandoffFloor<byte>> w = ch.Writer;
                    ChannelReader<NativeHandoffFloor<byte>> r = ch.Reader;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            NativeHandoffFloor<byte> item = touched
                                ? NativeHandoffFloor<byte>.Create(size, (byte)((i + p) & 0x7F))
                                : NativeHandoffFloor<byte>.CreateUninitialized(size);
                            await CountedWriteAsync(w, item).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out NativeHandoffFloor<byte> item))
                            {
                                sum += touched ? ChecksumAllBytes(item.AsSpan()) : item.Length;
                                item.Release();
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }

            case Impl.ArrayPool:
                {
                    Channel<byte[]> ch = Channel.CreateBounded<byte[]>(ChannelOpts());
                    ChannelWriter<byte[]> w = ch.Writer;
                    ChannelReader<byte[]> r = ch.Reader;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }
                            await CountedWriteAsync(w, buf).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out byte[]? buf))
                            {
                                sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                                ArrayPool<byte>.Shared.Return(buf);
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }

            default:
                {
                    Channel<byte[]> ch = Channel.CreateBounded<byte[]>(ChannelOpts());
                    ChannelWriter<byte[]> w = ch.Writer;
                    ChannelReader<byte[]> r = ch.Reader;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }
                            await CountedWriteAsync(w, buf).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out byte[]? buf))
                            {
                                sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }
        }
    }

    private static unsafe void EnsureNoopThpSuperSlab(int size, out nint slabToFree)
    {
        FreeNoopRing();
        int slotCount = NoopRingCount;
        nuint stride = (nuint)Math.Max(64, size);
        nuint totalBytes = stride * (nuint)slotCount;
        nuint allocBytes = totalBytes < 2u * 1024 * 1024 ? 2u * 1024 * 1024 : totalBytes;
        void* mem = NativeMemory.AlignedAlloc(allocBytes, 2u * 1024 * 1024);
        if (OperatingSystem.IsLinux())
        {
            _ = UnixMadvise(mem, allocBytes, LinuxMadvHugePage);
        }

        NativeMemory.Clear(mem, allocBytes);
        slabToFree = (nint)mem;
        nint[] ring = new nint[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            ring[i] = (nint)((byte*)mem + ((nuint)i * stride));
        }

        s_noopPtrRing = ring;
        s_noopPtrRingSize = -size;
        s_noopLifoCount = slotCount;
    }

    private sealed unsafe class UnmanagedSpscRing64 : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Entry
        {
            public nint Pointer;
            public int Length;
            public int Pad;
        }

        [StructLayout(LayoutKind.Explicit, Size = 384)]
        private struct Cursors
        {
            [FieldOffset(0)] public long Head;
            [FieldOffset(8)] public long CachedTail;
            [FieldOffset(16)] public int WriterWaiting;
            [FieldOffset(128)] public long Tail;
            [FieldOffset(136)] public long CachedHead;
            [FieldOffset(144)] public int ReaderWaiting;
            [FieldOffset(256)] public int Completed;
        }

        private readonly Cursors* _c;
        private readonly Entry* _entries;
        private readonly ManualResetEventSlim _canRead = new(initialState: false, spinCount: 0);
        private readonly ManualResetEventSlim _canWrite = new(initialState: false, spinCount: 0);

        internal UnmanagedSpscRing64()
        {
            nuint bytes = (nuint)(sizeof(Cursors) + (64 * sizeof(Entry)));
            byte* mem = (byte*)NativeMemory.AlignedAlloc(bytes, 128);
            NativeMemory.Clear(mem, bytes);
            _c = (Cursors*)mem;
            _entries = (Entry*)(mem + sizeof(Cursors));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Write(NoopHandoff16 item, ref long waits)
        {
            Cursors* c = _c;
            long h = c->Head;
            if (h - c->CachedTail >= 64)
            {
                c->CachedTail = Volatile.Read(ref c->Tail);
                if (h - c->CachedTail >= 64)
                {
                    WriteSlow(h, ref waits);
                }
            }

            Entry* slot = _entries + ((int)h & 63);
            slot->Pointer = item.Length == 0 ? 0 : (nint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(item.AsSpan()));
            slot->Length = item.Length;
            Volatile.Write(ref c->Head, h + 1);
            if (Volatile.Read(ref c->ReaderWaiting) != 0)
            {
                WakeReader();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteSlow(long h, ref long waits)
        {
            Cursors* c = _c;
            SpinWait sw = default;
            while (h - (c->CachedTail = Volatile.Read(ref c->Tail)) >= 64)
            {
                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                waits++;
                _canWrite.Reset();
                Volatile.Write(ref c->WriterWaiting, 1);
                Thread.MemoryBarrier();
                if (h - (c->CachedTail = Volatile.Read(ref c->Tail)) < 64)
                {
                    Volatile.Write(ref c->WriterWaiting, 0);
                    break;
                }

                _canWrite.Wait();
                Volatile.Write(ref c->WriterWaiting, 0);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WakeReader()
        {
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _c->ReaderWaiting) != 0)
            {
                _canRead.Set();
            }
        }

        internal void Complete()
        {
            Volatile.Write(ref _c->Completed, 1);
            Thread.MemoryBarrier();
            _canRead.Set();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryRead(out NoopHandoff16 item)
        {
            Cursors* c = _c;
            long t = c->Tail;
            if (t == c->CachedHead)
            {
                c->CachedHead = Volatile.Read(ref c->Head);
                if (t == c->CachedHead)
                {
                    item = default;
                    return false;
                }
            }

            Entry* slot = _entries + ((int)t & 63);
            item = new NoopHandoff16(slot->Pointer, slot->Length);
            Volatile.Write(ref c->Tail, t + 1);
            if (Volatile.Read(ref c->WriterWaiting) != 0)
            {
                Thread.MemoryBarrier();
                if (Volatile.Read(ref c->WriterWaiting) != 0)
                {
                    _canWrite.Set();
                }
            }

            return true;
        }

        internal bool WaitToRead(ref long waits)
        {
            Cursors* c = _c;
            long t = c->Tail;
            if (t != (c->CachedHead = Volatile.Read(ref c->Head)))
            {
                return true;
            }

            SpinWait sw = default;
            while (true)
            {
                if (t != (c->CachedHead = Volatile.Read(ref c->Head)))
                {
                    return true;
                }

                if (Volatile.Read(ref c->Completed) != 0)
                {
                    return t != (c->CachedHead = Volatile.Read(ref c->Head));
                }

                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                waits++;
                _canRead.Reset();
                Volatile.Write(ref c->ReaderWaiting, 1);
                Thread.MemoryBarrier();
                if (t != (c->CachedHead = Volatile.Read(ref c->Head)))
                {
                    Volatile.Write(ref c->ReaderWaiting, 0);
                    return true;
                }

                if (Volatile.Read(ref c->Completed) != 0)
                {
                    Volatile.Write(ref c->ReaderWaiting, 0);
                    return t != (c->CachedHead = Volatile.Read(ref c->Head));
                }

                _canRead.Wait();
                Volatile.Write(ref c->ReaderWaiting, 0);
            }
        }

        public void Dispose()
        {
            NativeMemory.AlignedFree(_c);
            _canRead.Dispose();
            _canWrite.Dispose();
        }
    }

    private sealed class BoundedConcQueue64 : IDisposable
    {
        private readonly ConcurrentQueue<byte[]> _queue = new();
        private readonly ManualResetEventSlim _canRead = new(initialState: false, spinCount: 0);
        private readonly ManualResetEventSlim _canWrite = new(initialState: false, spinCount: 0);
        private int _count;
        private int _writerWaiting;
        private int _readerWaiting;
        private int _completed;

        internal void Write(byte[] item, ref long waits)
        {
            SpinWait sw = default;
            while (Volatile.Read(ref _count) >= 64)
            {
                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                waits++;
                _canWrite.Reset();
                Volatile.Write(ref _writerWaiting, 1);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _count) < 64)
                {
                    Volatile.Write(ref _writerWaiting, 0);
                    break;
                }

                _canWrite.Wait();
                Volatile.Write(ref _writerWaiting, 0);
            }

            _queue.Enqueue(item);
            Interlocked.Increment(ref _count);
            if (Volatile.Read(ref _readerWaiting) != 0)
            {
                _canRead.Set();
            }
        }

        internal void Complete()
        {
            Volatile.Write(ref _completed, 1);
            Thread.MemoryBarrier();
            _canRead.Set();
        }

        internal bool TryRead(out byte[]? item)
        {
            if (_queue.TryDequeue(out item))
            {
                Interlocked.Decrement(ref _count);
                if (Volatile.Read(ref _writerWaiting) != 0)
                {
                    _canWrite.Set();
                }

                return true;
            }

            return false;
        }

        internal bool WaitToRead(ref long waits)
        {
            if (!_queue.IsEmpty)
            {
                return true;
            }

            SpinWait sw = default;
            while (true)
            {
                if (!_queue.IsEmpty)
                {
                    return true;
                }

                if (Volatile.Read(ref _completed) != 0)
                {
                    return !_queue.IsEmpty;
                }

                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                waits++;
                _canRead.Reset();
                Volatile.Write(ref _readerWaiting, 1);
                Thread.MemoryBarrier();
                if (!_queue.IsEmpty || Volatile.Read(ref _completed) != 0)
                {
                    Volatile.Write(ref _readerWaiting, 0);
                    return !_queue.IsEmpty;
                }

                _canRead.Wait();
                Volatile.Write(ref _readerWaiting, 0);
            }
        }

        public void Dispose()
        {
            _canRead.Dispose();
            _canWrite.Dispose();
        }
    }

    private static async Task<(double WallNs, double CpuNs, double ProdWaits, double ConsWaits)> MeasureDesignVariantAsync(
        int kind,
        int size,
        bool touched,
        int ops)
    {
        s_producerWaits = 0;
        s_consumerWaits = 0;
        Environment.ProcessCpuUsage cpu0 = Environment.CpuUsage;
        long t0 = Stopwatch.GetTimestamp();

        switch (kind)
        {
            case 0: // Noop_FIFO128 over BoundedChannel(64)
            case 1: // Noop_LIFO_4K over BoundedChannel(64)
            case 2: // Noop_LIFO_THP over BoundedChannel(64)
                {
                    bool useLifo = kind != 0;
                    Channel<NoopHandoff16> ch = Channel.CreateBounded<NoopHandoff16>(ChannelOpts());
                    ChannelWriter<NoopHandoff16> w = ch.Writer;
                    ChannelReader<NoopHandoff16> r = ch.Reader;
                    nint[] ring = s_noopPtrRing!;
                    Task prod = Task.Run(async () =>
                    {
                        int p = L1.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            nint ptr = useLifo ? TakeNoopLarge() : ring[i & NoopRingMask];
                            NoopHandoff16 item = new(ptr, size);
                            if (touched)
                            {
                                item.AsSpan().Fill((byte)((i + p) & 0x7F));
                            }

                            await CountedWriteAsync(w, item).ConfigureAwait(false);
                        }

                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out NoopHandoff16 item))
                            {
                                sum += touched ? ChecksumAllBytes(item.AsSpan()) : item.Length;
                                if (useLifo)
                                {
                                    item.ReleaseAlwaysLifo();
                                }
                            }
                        }

                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    break;
                }

            case 3: // ArrayPool over BoundedChannel(64)
                {
                    await RunOnePipelineAsync<L1>(Impl.ArrayPool, size, touched, ops).ConfigureAwait(false);
                    break;
                }

            case 4: // NewArray over BoundedChannel(64)
                {
                    await RunOnePipelineAsync<L1>(Impl.NewArray, size, touched, ops).ConfigureAwait(false);
                    break;
                }

            case 5: // NewArray over BoundedConcQueue64 + Spin/Event
                {
                    using BoundedConcQueue64 q = new();
                    long pw = 0;
                    long cw = 0;
                    Task prod = Task.Run(() =>
                    {
                        int p = L1.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }

                            q.Write(buf, ref pw);
                        }

                        q.Complete();
                    });
                    Task cons = Task.Run(() =>
                    {
                        long sum = 0;
                        while (q.WaitToRead(ref cw))
                        {
                            while (q.TryRead(out byte[]? buf) && buf is not null)
                            {
                                sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                            }
                        }

                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    s_producerWaits = pw;
                    s_consumerWaits = cw;
                    break;
                }

            default: // kind == 6: Noop over UnmanagedSpscRing64 + Spin/Event
                {
                    using UnmanagedSpscRing64 q = new();
                    nint[] ring = s_noopPtrRing!;
                    long pw = 0;
                    long cw = 0;
                    Task prod = Task.Run(() =>
                    {
                        int p = L1.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            NoopHandoff16 item = new(ring[i & NoopRingMask], size);
                            if (touched)
                            {
                                item.AsSpan().Fill((byte)((i + p) & 0x7F));
                            }

                            q.Write(item, ref pw);
                        }

                        q.Complete();
                    });
                    Task cons = Task.Run(() =>
                    {
                        long sum = 0;
                        while (q.WaitToRead(ref cw))
                        {
                            while (q.TryRead(out NoopHandoff16 item))
                            {
                                sum += touched ? ChecksumAllBytes(item.AsSpan()) : item.Length;
                            }
                        }

                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    s_producerWaits = pw;
                    s_consumerWaits = cw;
                    break;
                }
        }

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / ops;
        Environment.ProcessCpuUsage cpu1 = Environment.CpuUsage;
        double cpuNs = ((cpu1.UserTime - cpu0.UserTime) + (cpu1.PrivilegedTime - cpu0.PrivilegedTime)).TotalNanoseconds / ops;
        return (wallNs, cpuNs, (double)s_producerWaits / ops, (double)s_consumerWaits / ops);
    }

    private static unsafe void FreeThpSlab(nint slab)
    {
        if (slab != 0)
        {
            NativeMemory.AlignedFree((void*)slab);
        }
    }

    private static async Task RunDesignNoteDecompositionAsync(int samples)
    {
        s_noopMode = true;
        EnsureNoopRing(4096);
        await PreJitFixedPgoAsync().ConfigureAwait(false);

        // Warm new design-ab paths across >100ms PGO window
        for (int e = 0; e < 3; e++)
        {
            for (int k = 0; k < 12; k++)
            {
                EnsureNoopRing(4096);
                _ = await MeasureDesignVariantAsync(0, 4096, true, 256).ConfigureAwait(false);
                EnsureNoopRing(4096);
                _ = await MeasureDesignVariantAsync(1, 4096, true, 256).ConfigureAwait(false);
                _ = await MeasureDesignVariantAsync(3, 4096, true, 256).ConfigureAwait(false);
                EnsureNoopRing(64);
                _ = await MeasureDesignVariantAsync(4, 64, true, 512).ConfigureAwait(false);
                _ = await MeasureDesignVariantAsync(5, 64, true, 512).ConfigureAwait(false);
                _ = await MeasureDesignVariantAsync(6, 64, true, 512).ConfigureAwait(false);
            }

            await Task.Delay(130).ConfigureAwait(false);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# DesignNote P1 Decomposition UTC={DateTimeOffset.UtcNow:O} Samples={samples} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        // Part A: 64 KiB and 128 KiB touch=1 (Noop_FIFO128 vs Noop_LIFO_4K vs Noop_LIFO_THP vs ArrayPool)
        string[] namesLarge = ["Noop_FIFO128", "Noop_LIFO_4K", "Noop_LIFO_THP", "ArrayPool"];
        int[] kindsLarge = [0, 1, 2, 3];
        for (int round = 1; round <= 2; round++)
        {
            int[] sizes = round == 1 ? [65536, 131072] : [131072, 65536];
            foreach (int size in sizes)
            {
                int ops = OpsForCell(size, touched: true);
                double[][] walls = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] cpus = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] pwaits = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] cwaits = [new double[samples], new double[samples], new double[samples], new double[samples]];

                // Pre-warm ArrayPool for this size
                _ = await MeasureDesignVariantAsync(3, size, true, Math.Max(256, ops / 4)).ConfigureAwait(false);
                BlockingFullGc();

                string load0 = ReadLoadAvg();
                for (int s = 0; s < samples; s++)
                {
                    for (int step = 0; step < 4; step++)
                    {
                        int idx = (s + step) & 3;
                        int kind = kindsLarge[idx];
                        nint thpSlab = 0;
                        if (kind is 0 or 1)
                        {
                            s_noopPtrRingSize = 0;
                            EnsureNoopRing(size);
                        }
                        else if (kind == 2)
                        {
                            EnsureNoopThpSuperSlab(size, out thpSlab);
                        }

                        try
                        {
                            (double w, double c, double pw, double cw) = await MeasureDesignVariantAsync(kind, size, true, ops).ConfigureAwait(false);
                            walls[idx][s] = w;
                            cpus[idx][s] = c;
                            pwaits[idx][s] = pw;
                            cwaits[idx][s] = cw;
                        }
                        finally
                        {
                            if (thpSlab != 0)
                            {
                                s_noopPtrRing = null;
                                s_noopPtrRingSize = 0;
                                FreeThpSlab(thpSlab);
                            }
                        }
                    }
                }

                string load1 = ReadLoadAvg();
                for (int idx = 0; idx < 4; idx++)
                {
                    double[] wRat = new double[samples];
                    double[] cRat = new double[samples];
                    for (int s = 0; s < samples; s++)
                    {
                        wRat[s] = walls[idx][s] / Math.Max(1.0, walls[3][s]);
                        cRat[s] = cpus[idx][s] / Math.Max(1.0, cpus[3][s]);
                    }

                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"NOOP_LARGE_AB|Round={round}|Size={size}|Touch=1|Arm={namesLarge[idx]}|WallMed={Median(walls[idx]):F1}(min={walls[idx].Min():F1},iqr={Iqr(walls[idx]):F1})|CpuMed={Median(cpus[idx]):F1}(min={cpus[idx].Min():F1},iqr={Iqr(cpus[idx]):F1})|VsApWallRatio={Median(wRat):F4}|VsApCpuRatio={Median(cRat):F4}|ProdWaits={Median(pwaits[idx]):F4}|ConsWaits={Median(cwaits[idx]):F4}|Load=\"{load0}->{load1}\""));
                }
            }
        }

        // Part B: 64 B touch=0 and touch=1 queue/waiting isolation
        string[] namesQueue = ["Noop_BoundedChannel", "NewArray_BoundedChannel", "NewArray_ConcQueueSpin", "Noop_UnmanagedRingSpin"];
        int[] kindsQueue = [0, 4, 5, 6];
        EnsureNoopRing(64);
        for (int round = 1; round <= 2; round++)
        {
            bool[] touches = round == 1 ? [false, true] : [true, false];
            foreach (bool touched in touches)
            {
                int ops = 160_000;
                double[][] walls = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] cpus = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] pwaits = [new double[samples], new double[samples], new double[samples], new double[samples]];
                double[][] cwaits = [new double[samples], new double[samples], new double[samples], new double[samples]];

                BlockingFullGc();
                string load0 = ReadLoadAvg();
                for (int s = 0; s < samples; s++)
                {
                    for (int step = 0; step < 4; step++)
                    {
                        int idx = (s + step) & 3;
                        (double w, double c, double pw, double cw) = await MeasureDesignVariantAsync(kindsQueue[idx], 64, touched, ops).ConfigureAwait(false);
                        walls[idx][s] = w;
                        cpus[idx][s] = c;
                        pwaits[idx][s] = pw;
                        cwaits[idx][s] = cw;
                    }
                }

                string load1 = ReadLoadAvg();
                for (int idx = 0; idx < 4; idx++)
                {
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"QUEUE_64B_AB|Round={round}|Size=64|Touch={(touched ? 1 : 0)}|Arm={namesQueue[idx]}|WallMed={Median(walls[idx]):F1}(min={walls[idx].Min():F1},iqr={Iqr(walls[idx]):F1})|CpuMed={Median(cpus[idx]):F1}(min={cpus[idx].Min():F1},iqr={Iqr(cpus[idx]):F1})|ProdWaits={Median(pwaits[idx]):F4}|ConsWaits={Median(cwaits[idx]):F4}|Load=\"{load0}->{load1}\""));
                }
            }
        }

        FreeNoopRing();
    }

    private static async Task RunHoardBlowupCheckAsync()
    {
        foreach ((int size, int ops) in new[] { (65536, 10_000), (2097152, 512) })
        {
            long baseBytes = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            await RunOnePipelineAsync<L0>(Impl.Nam, size, touched: true, ops: ops).ConfigureAwait(false);
            long endBytes = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            double cachedMiB = Math.Max(0, endBytes - baseBytes) / (1024.0 * 1024.0);
            double maxInFlightMiB = (64.0 * size) / (1024.0 * 1024.0);
            double logicalMiB = ((double)ops * size) / (1024.0 * 1024.0);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"BLOWUP|Size={size}|Ops={ops}|LogicalTrafficMiB={logicalMiB:F1}|MaxInFlightMiB={maxInFlightMiB:F2}|EndCachedMiB={cachedMiB:F2}|HoardBlowup={cachedMiB / maxInFlightMiB:F2}x"));
        }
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
