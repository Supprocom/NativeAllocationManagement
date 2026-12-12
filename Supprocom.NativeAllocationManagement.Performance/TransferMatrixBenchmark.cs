using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Supprocom.NativeAllocationManagement.Performance;

// NAM side uses the public lease API (Read/Access) of dev; the 9 Dec source used an unshipped AsSpan.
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

    internal static async Task<int> RunCommandAsync(string[] args)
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
                await DispatchAsync(pat, impl, 0, size, touched, 16, threads).ConfigureAwait(false);
            }
            await DispatchAsync(pat, impl, 0, size, touched, Math.Max(64, ops / 8), threads).ConfigureAwait(false);
            s_producerWaits = 0;
            s_consumerWaits = 0;
            s_producerBusyTicks = 0;
            s_consumerBusyTicks = 0;
            long contentions = Monitor.LockContentionCount;
            long poolItems = ThreadPool.CompletedWorkItemCount;
            int gen0 = GC.CollectionCount(0);
            await DispatchAsync(pat, impl, 0, size, touched, ops, threads).ConfigureAwait(false);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"WAITS|Impl={impl}|Size={size}|Ops={ops}|ProducerWaitsPerOp={(double)s_producerWaits / ops:F4}|ConsumerWaitsPerOp={(double)s_consumerWaits / ops:F4}|LockContentionsPerOp={(double)(Monitor.LockContentionCount - contentions) / ops:F4}|PoolItemsPerOp={(double)(ThreadPool.CompletedWorkItemCount - poolItems) / ops:F4}|PoolThreads={ThreadPool.ThreadCount}|Gen0PerOp={(double)(GC.CollectionCount(0) - gen0) / ops:F6}|ProducerBusyNsPerOp={s_producerBusyTicks * 1e9 / Stopwatch.Frequency / ops:F1}|ConsumerBusyNsPerOp={s_consumerBusyTicks * 1e9 / Stopwatch.Frequency / ops:F1}|ProducerSpinNs={s_producerSpinTicks * 1e9 / Stopwatch.Frequency:F0}|ConsumerSpinNs={s_consumerSpinTicks * 1e9 / Stopwatch.Frequency:F0}"));
            return s_sink == long.MinValue ? 1 : 0;
        }

        string? filterPattern = ReadOpt(args, "--pattern");
        int? filterSize = ReadOpt(args, "--size") is string sz ? int.Parse(sz, CultureInfo.InvariantCulture) : null;
        int? filterTouch = ReadOpt(args, "--touch") is string tc ? int.Parse(tc, CultureInfo.InvariantCulture) : null;
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 7;

        // Promote all async state-machine MoveNext() bodies across all 4 layouts to Tier-1 Dynamic PGO
        // (CoreCLR disables OSR inside async state machines, requiring >= 30 invocations per MoveNext).
        await PreJitAsync(filterPattern).ConfigureAwait(false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# Multithreading Matrix Gate UTC={DateTimeOffset.UtcNow:O} Samples={samples} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        int[] sizes = [64, 4096, 65536, 131072, 1048576, 2097152];
        string[] transferPatterns = ["P1", "P2", "P3", "P4", "P5"];
        int totalCells = 0;
        int passedCells = 0;

        foreach (string pat in transferPatterns)
        {
            if (filterPattern is not null && !string.Equals(filterPattern, pat, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int threads = pat switch
            {
                "P1" or "P3" => 2,
                "P4" => 3,
                _ => 4,
            };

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
                    if (await RunCellAsync(pat, threads, size, touched, samples).ConfigureAwait(false))
                    {
                        passedCells++;
                    }
                }
            }
        }

        if (filterPattern is null || string.Equals(filterPattern, "P6", StringComparison.OrdinalIgnoreCase))
        {
            foreach (int threads in new[] { 1, 2, 4 })
            {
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
                        if (await RunCellAsync("P6", threads, size, touched, samples).ConfigureAwait(false))
                        {
                            passedCells++;
                        }
                    }
                }
            }
        }

        if (filterPattern is null || string.Equals(filterPattern, "BLOWUP", StringComparison.OrdinalIgnoreCase))
        {
            await RunHoardBlowupCheckAsync().ConfigureAwait(false);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY|Passed={passedCells}/{totalCells}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_sink}"));
        return passedCells == totalCells ? 0 : 2;
    }

    private static async Task PreJitAsync(string? filterPattern)
    {
        string[] patterns = ["P1", "P2", "P3", "P4", "P5", "P6"];
        foreach (string pat in patterns)
        {
            if (filterPattern is not null
                && !string.Equals(filterPattern, pat, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int threads = pat switch { "P1" or "P3" => 2, "P4" => 3, "P2" or "P5" => 4, _ => 2 };
            for (int layout = 0; layout < 4; layout++)
            {
                for (int i = 0; i < 36; i++)
                {
                    bool touched = (i & 1) != 0;
                    _ = await DispatchAsync(pat, Impl.Nam, layout, 64, touched, 16, threads).ConfigureAwait(false);
                    _ = await DispatchAsync(pat, Impl.ArrayPool, layout, 64, touched, 16, threads).ConfigureAwait(false);
                    _ = await DispatchAsync(pat, Impl.NewArray, layout, 64, touched, 16, threads).ConfigureAwait(false);
                }
            }
        }
    }

    private static int OpsForCell(string pattern, int size, bool touched)
    {
        if (pattern is "P6")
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

    private static async Task<bool> RunCellAsync(string pattern, int threads, int size, bool touched, int samples)
    {
        int ops = OpsForCell(pattern, size, touched);
        int warmOps = Math.Max(64, ops / 4);

        double warmPrev = 0;
        double warmLast = 0;
        for (int w = 0; w < 8; w++)
        {
            int layout = w & 3;
            SampleMetric mNam = await MeasureOnceAsync(pattern, Impl.Nam, layout, size, touched, warmOps, threads).ConfigureAwait(false);
            _ = await MeasureOnceAsync(pattern, Impl.ArrayPool, layout, size, touched, warmOps, threads).ConfigureAwait(false);
            int naWarm = size >= 65536 ? Math.Min(warmOps, 64) : warmOps;
            _ = await MeasureOnceAsync(pattern, Impl.NewArray, layout, size, touched, naWarm, threads).ConfigureAwait(false);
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
                // new T[] at 64 KiB and up costs 50-1000x a pooled transfer per op: fewer ops keep
                // its sample near the others' length (metrics are per op).
                int implOps = impl == Impl.NewArray && size >= 65536 ? Math.Max(64, ops / 16) : ops;
                SampleMetric m = await MeasureOnceAsync(pattern, impl, layout, size, touched, implOps, threads).ConfigureAwait(false);
                switch (impl)
                {
                    case Impl.Nam: namSamples[s] = m; break;
                    case Impl.ArrayPool: apSamples[s] = m; break;
                    case Impl.NewArray: naSamples[s] = m; break;
                }

                // Reclaim NewArray's LOH allocations outside the timer so Background LOH GC
                // does not run concurrently inside the immediately following NAM or ArrayPool step.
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

    private static async Task<SampleMetric> MeasureOnceAsync(
        string pattern,
        Impl impl,
        int layout,
        int size,
        bool touched,
        int ops,
        int threads)
    {
        var snap0 = NativeMemoryDiagnostics.Snapshot();
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        var cpu0 = Environment.CpuUsage;
        long t0 = Stopwatch.GetTimestamp();

        long totalTransfers = await DispatchAsync(pattern, impl, layout, size, touched, ops, threads).ConfigureAwait(false);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalTransfers;
        var cpu1 = Environment.CpuUsage;
        long gc1 = GC.GetTotalAllocatedBytes(precise: true);
        var snap1 = NativeMemoryDiagnostics.Snapshot();

        double userNs = (cpu1.UserTime - cpu0.UserTime).TotalNanoseconds / totalTransfers;
        double sysNs = (cpu1.PrivilegedTime - cpu0.PrivilegedTime).TotalNanoseconds / totalTransfers;
        double managedB = Math.Max(0, gc1 - gc0) / (double)totalTransfers;
        double natAllocs = (snap1.AllocationCount - snap0.AllocationCount) / (double)totalTransfers;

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

    private static Task<long> DispatchAsync(string pattern, Impl impl, int layout, int size, bool touched, int ops, int threads) =>
        layout switch
        {
            0 => ExecutePatternAsync<L0>(pattern, impl, size, touched, ops, threads),
            1 => ExecutePatternAsync<L1>(pattern, impl, size, touched, ops, threads),
            2 => ExecutePatternAsync<L2>(pattern, impl, size, touched, ops, threads),
            _ => ExecutePatternAsync<L3>(pattern, impl, size, touched, ops, threads),
        };

    private static async Task<long> ExecutePatternAsync<TPad>(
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

        switch (pattern)
        {
            case "P1":
                await RunOnePipelineAsync<TPad>(impl, size, touched, ops).ConfigureAwait(false);
                return ops;

            case "P2":
                await Task.WhenAll(
                    RunOnePipelineAsync<TPad>(impl, size, touched, ops),
                    RunOnePipelineAsync<TPad>(impl, size, touched, ops)).ConfigureAwait(false);
                return ops * 2L;

            case "P3":
                await RunPingPongAsync<TPad>(impl, size, touched, ops).ConfigureAwait(false);
                return ops * 2L;

            case "P4":
                await RunThreeStageAsync<TPad>(impl, size, touched, ops).ConfigureAwait(false);
                return ops * 2L;

            case "P5":
                await RunFanOutFanInAsync<TPad>(impl, size, touched, ops).ConfigureAwait(false);
                return ops * 2L;

            case "P6":
                RunConcurrentIndependent<TPad>(impl, size, touched, ops, threads);
                return (long)ops * threads;

            default:
                throw new ArgumentException(pattern, nameof(pattern));
        }
    }

    // P1 channel waits: a write that cannot complete at once (channel full, producer sleeps) and a
    // read wait that cannot complete at once (channel empty, consumer sleeps). Each counter has one
    // writer thread at a time (SingleWriter / SingleReader channels).
    private static long s_producerWaits;
    private static long s_consumerWaits;

    // P1 side costs: NAM_P1_BUSY=1 sums each side's own work per transfer (producer: create or rent
    // and fill; consumer: read and dispose or return; channel calls excluded on both sides), and
    // NAM_P1_PRODUCER_SPIN_NS / NAM_P1_CONSUMER_SPIN_NS add a busy-wait of that many ns per
    // transfer to one side, to test whether the sides' imbalance causes the channel waits.
    private static readonly bool s_measureBusy = Environment.GetEnvironmentVariable("NAM_P1_BUSY") is "1";
    private static readonly long s_producerSpinTicks = SpinTicks("NAM_P1_PRODUCER_SPIN_NS");
    private static readonly long s_consumerSpinTicks = SpinTicks("NAM_P1_CONSUMER_SPIN_NS");
    private static long s_producerBusyTicks;
    private static long s_consumerBusyTicks;

    private static readonly bool s_sideCosts = s_measureBusy || s_producerSpinTicks != 0 || s_consumerSpinTicks != 0;

    private static long SpinTicks(string variable) =>
        long.Parse(Environment.GetEnvironmentVariable(variable) ?? "0", CultureInfo.InvariantCulture) * Stopwatch.Frequency / 1_000_000_000;

    // Without NAM_P1_* both are free (the JIT folds the readonly flag), so gate cells stay unchanged.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long StartSideWork() => s_sideCosts ? Stopwatch.GetTimestamp() : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EndSideWork(long start, long spinTicks, ref long busyTicks)
    {
        if (s_sideCosts)
        {
            AddSideWork(start, spinTicks, ref busyTicks);
        }
    }

    // Adds the side's spin and, when measuring, the side's work since start.
    private static void AddSideWork(long start, long spinTicks, ref long busyTicks)
    {
        long now = Stopwatch.GetTimestamp();
        if (spinTicks != 0)
        {
            long end = now + spinTicks;
            while ((now = Stopwatch.GetTimestamp()) < end)
            {
                Thread.SpinWait(1);
            }
        }

        if (s_measureBusy)
        {
            busyTicks += now - start;
        }
    }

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

    private static BoundedChannelOptions ChannelOpts(bool singleWriter = true, bool singleReader = true) => new(64)
    {
        SingleWriter = singleWriter,
        SingleReader = singleReader,
        FullMode = BoundedChannelFullMode.Wait,
    };

    // ---------------- P1 & P2: 1 -> 1 Pipeline ----------------
    private static async Task RunOnePipelineAsync<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        if (impl == Impl.Nam)
        {
            Channel<NativeTransfer<byte>> ch = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            ChannelWriter<NativeTransfer<byte>> w = ch.Writer;
            ChannelReader<NativeTransfer<byte>> r = ch.Reader;
            Task prod = Task.Run(async () =>
            {
                int p = TPad.Pad(size);
                for (int i = 0; i < ops; i++)
                {
                    long start = StartSideWork();
                    NativeTransfer<byte> item = touched
                        ? NativeTransfer<byte>.Create(size, (byte)((i + p) & 0x7F))
                        : NativeTransfer<byte>.CreateUninitialized(size);
                    EndSideWork(start, s_producerSpinTicks, ref s_producerBusyTicks);
                    await CountedWriteAsync(w, item).ConfigureAwait(false);
                }
                w.Complete();
            });
            Task cons = Task.Run(async () =>
            {
                long sum = 0;
                while (await CountedWaitAsync(r).ConfigureAwait(false))
                {
                    while (r.TryRead(out NativeTransfer<byte> item))
                    {
                        long start = StartSideWork();
                        sum += touched ? item.Read(static view => ChecksumAllBytes(view.AsSpan())) : item.Length;
                        item.Dispose();
                        EndSideWork(start, s_consumerSpinTicks, ref s_consumerBusyTicks);
                    }
                }
                Interlocked.Add(ref s_sink, sum);
            });
            await Task.WhenAll(prod, cons).ConfigureAwait(false);
            return;
        }

        Channel<byte[]> bch = Channel.CreateBounded<byte[]>(ChannelOpts());
        ChannelWriter<byte[]> bw = bch.Writer;
        ChannelReader<byte[]> br = bch.Reader;
        bool pooled = impl == Impl.ArrayPool;
        Task bprod = Task.Run(async () =>
        {
            int p = TPad.Pad(size);
            for (int i = 0; i < ops; i++)
            {
                long start = StartSideWork();
                byte[] buf = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched)
                {
                    buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                }
                EndSideWork(start, s_producerSpinTicks, ref s_producerBusyTicks);
                await CountedWriteAsync(bw, buf).ConfigureAwait(false);
            }
            bw.Complete();
        });
        Task bcons = Task.Run(async () =>
        {
            long sum = 0;
            while (await CountedWaitAsync(br).ConfigureAwait(false))
            {
                while (br.TryRead(out byte[]? buf))
                {
                    long start = StartSideWork();
                    sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                    if (pooled)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                    EndSideWork(start, s_consumerSpinTicks, ref s_consumerBusyTicks);
                }
            }
            Interlocked.Add(ref s_sink, sum);
        });
        await Task.WhenAll(bprod, bcons).ConfigureAwait(false);
    }

    // ---------------- P3: Ping-Pong (block goes back to its creator) ----------------
    private static async Task RunPingPongAsync<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        const int Window = 16;
        int initialBatch = Math.Min(Window, ops);
        if (impl == Impl.Nam)
        {
            Channel<NativeTransfer<byte>> fwd = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            Channel<NativeTransfer<byte>> back = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            Task creator = Task.Run(async () =>
            {
                int p = TPad.Pad(size);
                long sum = 0;
                int sent = 0;
                for (; sent < initialBatch; sent++)
                {
                    await fwd.Writer.WriteAsync(
                        touched
                            ? NativeTransfer<byte>.Create(size, (byte)((sent + p) & 0x7F))
                            : NativeTransfer<byte>.CreateUninitialized(size)).ConfigureAwait(false);
                }

                int received = 0;
                while (received < ops && await back.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (back.Reader.TryRead(out NativeTransfer<byte> ret))
                    {
                        sum += touched ? ret.Read(static view => ChecksumAllBytes(view.AsSpan())) : ret.Length;
                        ret.Dispose();
                        received++;
                        if (sent < ops)
                        {
                            await fwd.Writer.WriteAsync(
                                touched
                                    ? NativeTransfer<byte>.Create(size, (byte)((sent + p) & 0x7F))
                                    : NativeTransfer<byte>.CreateUninitialized(size)).ConfigureAwait(false);
                            sent++;
                        }
                    }
                }
                fwd.Writer.Complete();
                Interlocked.Add(ref s_sink, sum);
            });
            Task responder = Task.Run(async () =>
            {
                long sum = 0;
                while (await fwd.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (fwd.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        NativeTransfer<byte>? box = item;
                        if (touched)
                        {
                            sum += box.Value.Read(static view =>
                            {
                                Span<byte> s = view.AsSpan();
                                long c = ChecksumAllBytes(s);
                                s.Fill((byte)(s[0] ^ 0x33));
                                return c;
                            });
                        }
                        await back.Writer.WriteAsync(NativeTransfer<byte>.Move(ref box)).ConfigureAwait(false);
                    }
                }
                back.Writer.Complete();
                Interlocked.Add(ref s_sink, sum);
            });
            await Task.WhenAll(creator, responder).ConfigureAwait(false);
            return;
        }

        bool pooled = impl == Impl.ArrayPool;
        Channel<byte[]> bfwd = Channel.CreateBounded<byte[]>(ChannelOpts());
        Channel<byte[]> bback = Channel.CreateBounded<byte[]>(ChannelOpts());
        Task bcreator = Task.Run(async () =>
        {
            int p = TPad.Pad(size);
            long sum = 0;
            int sent = 0;
            for (; sent < initialBatch; sent++)
            {
                byte[] buf = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched) buf.AsSpan(0, size).Fill((byte)((sent + p) & 0x7F));
                await bfwd.Writer.WriteAsync(buf).ConfigureAwait(false);
            }

            int received = 0;
            while (received < ops && await bback.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bback.Reader.TryRead(out byte[]? ret))
                {
                    sum += touched ? ChecksumAllBytes(ret.AsSpan(0, size)) : ret.Length;
                    if (pooled) ArrayPool<byte>.Shared.Return(ret);
                    received++;
                    if (sent < ops)
                    {
                        byte[] next = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                        if (touched) next.AsSpan(0, size).Fill((byte)((sent + p) & 0x7F));
                        await bfwd.Writer.WriteAsync(next).ConfigureAwait(false);
                        sent++;
                    }
                }
            }
            bfwd.Writer.Complete();
            Interlocked.Add(ref s_sink, sum);
        });
        Task bresponder = Task.Run(async () =>
        {
            long sum = 0;
            while (await bfwd.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bfwd.Reader.TryRead(out byte[]? item))
                {
                    if (touched)
                    {
                        Span<byte> s = item.AsSpan(0, size);
                        sum += ChecksumAllBytes(s);
                        s.Fill((byte)(s[0] ^ 0x33));
                    }
                    await bback.Writer.WriteAsync(item).ConfigureAwait(false);
                }
            }
            bback.Writer.Complete();
            Interlocked.Add(ref s_sink, sum);
        });
        await Task.WhenAll(bcreator, bresponder).ConfigureAwait(false);
    }

    // ---------------- P4: 3-Stage Pipeline (A -> B -> C) ----------------
    private static async Task RunThreeStageAsync<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        if (impl == Impl.Nam)
        {
            Channel<NativeTransfer<byte>> ab = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            Channel<NativeTransfer<byte>> bc = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            Task stageA = Task.Run(async () =>
            {
                int p = TPad.Pad(size);
                for (int i = 0; i < ops; i++)
                {
                    await ab.Writer.WriteAsync(
                        touched
                            ? NativeTransfer<byte>.Create(size, (byte)((i + p) & 0x7F))
                            : NativeTransfer<byte>.CreateUninitialized(size)).ConfigureAwait(false);
                }
                ab.Writer.Complete();
            });
            Task stageB = Task.Run(async () =>
            {
                long sum = 0;
                while (await ab.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (ab.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        NativeTransfer<byte>? box = item;
                        if (touched)
                        {
                            sum += box.Value.Read(static view =>
                            {
                                Span<byte> s = view.AsSpan();
                                long first = s[0];
                                s[0] ^= 0x55;
                                return first;
                            });
                        }
                        await bc.Writer.WriteAsync(NativeTransfer<byte>.Move(ref box)).ConfigureAwait(false);
                    }
                }
                bc.Writer.Complete();
                Interlocked.Add(ref s_sink, sum);
            });
            Task stageC = Task.Run(async () =>
            {
                long sum = 0;
                while (await bc.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (bc.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        sum += touched ? item.Read(static view => ChecksumAllBytes(view.AsSpan())) : item.Length;
                        item.Dispose();
                    }
                }
                Interlocked.Add(ref s_sink, sum);
            });
            await Task.WhenAll(stageA, stageB, stageC).ConfigureAwait(false);
            return;
        }

        bool pooled = impl == Impl.ArrayPool;
        Channel<byte[]> bab = Channel.CreateBounded<byte[]>(ChannelOpts());
        Channel<byte[]> bbc = Channel.CreateBounded<byte[]>(ChannelOpts());
        Task bA = Task.Run(async () =>
        {
            int p = TPad.Pad(size);
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched) buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                await bab.Writer.WriteAsync(buf).ConfigureAwait(false);
            }
            bab.Writer.Complete();
        });
        Task bB = Task.Run(async () =>
        {
            long sum = 0;
            while (await bab.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bab.Reader.TryRead(out byte[]? item))
                {
                    if (touched)
                    {
                        sum += item[0];
                        item[0] ^= 0x55;
                    }
                    await bbc.Writer.WriteAsync(item).ConfigureAwait(false);
                }
            }
            bbc.Writer.Complete();
            Interlocked.Add(ref s_sink, sum);
        });
        Task bC = Task.Run(async () =>
        {
            long sum = 0;
            while (await bbc.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bbc.Reader.TryRead(out byte[]? item))
                {
                    sum += touched ? ChecksumAllBytes(item.AsSpan(0, size)) : item.Length;
                    if (pooled) ArrayPool<byte>.Shared.Return(item);
                }
            }
            Interlocked.Add(ref s_sink, sum);
        });
        await Task.WhenAll(bA, bB, bC).ConfigureAwait(false);
    }

    // ---------------- P5: Fan-Out & Fan-In (1 -> 2 -> 1) ----------------
    private static async Task RunFanOutFanInAsync<TPad>(Impl impl, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        if (impl == Impl.Nam)
        {
            Channel<NativeTransfer<byte>> fanOut = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts(singleWriter: true, singleReader: false));
            Channel<NativeTransfer<byte>> fanIn = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts(singleWriter: false, singleReader: true));
            Task dist = Task.Run(async () =>
            {
                int p = TPad.Pad(size);
                for (int i = 0; i < ops; i++)
                {
                    await fanOut.Writer.WriteAsync(
                        touched
                            ? NativeTransfer<byte>.Create(size, (byte)((i + p) & 0x7F))
                            : NativeTransfer<byte>.CreateUninitialized(size)).ConfigureAwait(false);
                }
                fanOut.Writer.Complete();
            });
            async Task WorkerAsync()
            {
                long sum = 0;
                while (await fanOut.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (fanOut.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        NativeTransfer<byte>? box = item;
                        if (touched)
                        {
                            sum += box.Value.Read(static view =>
                            {
                                Span<byte> s = view.AsSpan();
                                long first = s[0];
                                s[0] ^= 0x1F;
                                return first;
                            });
                        }
                        await fanIn.Writer.WriteAsync(NativeTransfer<byte>.Move(ref box)).ConfigureAwait(false);
                    }
                }
                Interlocked.Add(ref s_sink, sum);
            }
            Task w1 = Task.Run(WorkerAsync);
            Task w2 = Task.Run(WorkerAsync);
            Task agg = Task.Run(async () =>
            {
                long sum = 0;
                while (await fanIn.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (fanIn.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        sum += touched ? item.Read(static view => ChecksumAllBytes(view.AsSpan())) : item.Length;
                        item.Dispose();
                    }
                }
                Interlocked.Add(ref s_sink, sum);
            });
            await Task.WhenAll(dist, w1, w2).ConfigureAwait(false);
            fanIn.Writer.Complete();
            await agg.ConfigureAwait(false);
            return;
        }

        bool pooled = impl == Impl.ArrayPool;
        Channel<byte[]> bOut = Channel.CreateBounded<byte[]>(ChannelOpts(singleWriter: true, singleReader: false));
        Channel<byte[]> bIn = Channel.CreateBounded<byte[]>(ChannelOpts(singleWriter: false, singleReader: true));
        Task bDist = Task.Run(async () =>
        {
            int p = TPad.Pad(size);
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched) buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                await bOut.Writer.WriteAsync(buf).ConfigureAwait(false);
            }
            bOut.Writer.Complete();
        });
        async Task BWorkerAsync()
        {
            long sum = 0;
            while (await bOut.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bOut.Reader.TryRead(out byte[]? item))
                {
                    if (touched)
                    {
                        sum += item[0];
                        item[0] ^= 0x1F;
                    }
                    await bIn.Writer.WriteAsync(item).ConfigureAwait(false);
                }
            }
            Interlocked.Add(ref s_sink, sum);
        }
        Task bw1 = Task.Run(BWorkerAsync);
        Task bw2 = Task.Run(BWorkerAsync);
        Task bAgg = Task.Run(async () =>
        {
            long sum = 0;
            while (await bIn.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (bIn.Reader.TryRead(out byte[]? item))
                {
                    sum += touched ? ChecksumAllBytes(item.AsSpan(0, size)) : item.Length;
                    if (pooled) ArrayPool<byte>.Shared.Return(item);
                }
            }
            Interlocked.Add(ref s_sink, sum);
        });
        await Task.WhenAll(bDist, bw1, bw2).ConfigureAwait(false);
        bIn.Writer.Complete();
        await bAgg.ConfigureAwait(false);
    }

    // ---------------- P6: Concurrent Independent Thread Allocation/Return ----------------
    // Persistent worker pool per thread-count so timed samples measure warm concurrent
    // allocation/return rather than OS pthread_create/Join and first-touch TLS allocation.
    private sealed class P6WorkerPool : IDisposable
    {
        private readonly Thread[] _threads;
        private readonly Barrier _startBarrier;
        private readonly Barrier _endBarrier;
        private Action? _work;
        private volatile bool _stop;

        public P6WorkerPool(int count)
        {
            _threads = new Thread[count];
            _startBarrier = new Barrier(count + 1);
            _endBarrier = new Barrier(count + 1);
            for (int i = 0; i < count; i++)
            {
                _threads[i] = new Thread(Loop) { IsBackground = true, Name = $"P6Worker-{count}-{i}" };
                _threads[i].Start();
            }
        }

        private void Loop()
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

    // ---------------- Hoard Memory Blowup Verification ----------------
    private static async Task RunHoardBlowupCheckAsync()
    {
        foreach ((int size, int ops) in new[] { (65536, 10_000), (2097152, 512) })
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            long baselineOut = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            long peakObserved = 0;
            Channel<NativeTransfer<byte>> ch = Channel.CreateBounded<NativeTransfer<byte>>(ChannelOpts());
            Task prod = Task.Run(async () =>
            {
                for (int i = 0; i < ops; i++)
                {
                    NativeTransfer<byte>? t = NativeTransfer<byte>.CreateUninitialized(size);
                    t.Value.Access(static view => view.AsSpan()[0] = 1);
                    if ((i & 15) == 15)
                    {
                        long cur = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baselineOut);
                        long prev = Volatile.Read(ref peakObserved);
                        if (cur > prev) Volatile.Write(ref peakObserved, cur);
                    }
                    await ch.Writer.WriteAsync(NativeTransfer<byte>.Move(ref t)).ConfigureAwait(false);
                }
                ch.Writer.Complete();
            });
            Task cons = Task.Run(async () =>
            {
                long sum = 0;
                int n = 0;
                while (await ch.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    while (ch.Reader.TryRead(out NativeTransfer<byte> item))
                    {
                        sum += item.Read(static view => (long)view.AsSpan()[0]);
                        item.Dispose();
                        if ((++n & 31) == 0) Thread.SpinWait(64);
                    }
                }
                Interlocked.Add(ref s_sink, sum);
            });
            await Task.WhenAll(prod, cons).ConfigureAwait(false);
            long endDelta = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baselineOut);
            peakObserved = Math.Max(peakObserved, endDelta);
            long maxLiveWorkingSet = 64L * size;
            long totalLogicalTraffic = (long)ops * size;
            double blowupFactor = peakObserved / (double)maxLiveWorkingSet;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"BLOWUP|Size={size}|Ops={ops}|LogicalTrafficMiB={totalLogicalTraffic / (1024.0 * 1024.0):F1}|MaxInFlightMiB={maxLiveWorkingSet / (1024.0 * 1024.0):F2}|PeakNativeMiB={peakObserved / (1024.0 * 1024.0):F2}|EndCachedMiB={endDelta / (1024.0 * 1024.0):F2}|HoardBlowup={blowupFactor:F2}x"));
        }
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
