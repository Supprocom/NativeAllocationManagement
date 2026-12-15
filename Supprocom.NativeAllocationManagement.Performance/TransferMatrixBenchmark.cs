#pragma warning disable CA2000 // Measurement harness.
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class TransferMatrixBenchmark
{
    private const int P1Capacity = 64;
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

    private enum P1Arm
    {
        Nam = 0,
        BcArrayPool = 1,
        BcNewArray = 2,
        CqArrayPool = 3,
        CqNewArray = 4,
        BlkArrayPool = 5,
        BlkNewArray = 6,
    }

    private static readonly string[] P1ArmNames =
    [
        "NamChannel",
        "BC+ArrayPool",
        "BC+NewArray",
        "CQSpin+ArrayPool",
        "CQSpin+NewArray",
        "BlkCol+ArrayPool",
        "BlkCol+NewArray",
    ];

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
                _ = Dispatch(pat, impl, 0, size, touched, 16, threads);
            }
            _ = Dispatch(pat, impl, 0, size, touched, Math.Max(64, ops / 8), threads);
            _ = Dispatch(pat, impl, 0, size, touched, ops, threads);
            return s_sink == long.MinValue ? 1 : 0;
        }

        string? filterPattern = ReadOpt(args, "--pattern");
        int? filterThreads = ReadOpt(args, "--threads") is string th ? int.Parse(th, CultureInfo.InvariantCulture) : null;
        int? filterSize = ReadOpt(args, "--size") is string sz ? int.Parse(sz, CultureInfo.InvariantCulture) : null;
        int? filterTouch = ReadOpt(args, "--touch") is string tc ? int.Parse(tc, CultureInfo.InvariantCulture) : null;
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 12;
        bool reverse = ReadOpt(args, "--reverse") is "1" or "true";

        await PreJitAsync(filterPattern).ConfigureAwait(false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# Multithreading Matrix Gate UTC={DateTimeOffset.UtcNow:O} Samples={samples} Reverse={reverse} Processors={Environment.ProcessorCount} Jit={JitTierRecord.SettingTag} Load=\"{ReadLoadAvg()}\""));

        int[] sizes = [64, 4096, 65536, 131072, 1048576, 2097152];
        bool[] touches = [false, true];
        string[] pipelinePatterns = ["P1", "P2", "P3", "P4", "P5"];
        if (reverse)
        {
            Array.Reverse(sizes);
            Array.Reverse(touches);
            Array.Reverse(pipelinePatterns);
        }

        int totalCells = 0;
        int passedCells = 0;

        foreach (string pat in pipelinePatterns)
        {
            if (!MatchesPattern(filterPattern, pat))
            {
                continue;
            }

            foreach (bool touched in touches)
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
                    if (await RunPipelineCellAsync(pat, size, touched, samples).ConfigureAwait(false))
                    {
                        passedCells++;
                    }
                }
            }
        }

        if (MatchesPattern(filterPattern, "P6"))
        {
            int[] threadCounts = [1, 2, 4];
            if (reverse)
            {
                Array.Reverse(threadCounts);
            }

            foreach (int threads in threadCounts)
            {
                if (filterThreads is not null && filterThreads.Value != threads)
                {
                    continue;
                }

                foreach (bool touched in touches)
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

        bool blowupOk = true;
        if (filterPattern is null
            || string.Equals(filterPattern, "ALL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(filterPattern, "BLOWUP", StringComparison.OrdinalIgnoreCase))
        {
            blowupOk = await RunBlowupChecksAsync().ConfigureAwait(false);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY|Passed={passedCells}/{totalCells}|BlowupOk={blowupOk}|Jit={JitTierRecord.SettingTag}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_sink}"));
        return passedCells == totalCells && blowupOk ? 0 : 2;
    }

    private static bool MatchesPattern(string? filterPattern, string pat) =>
        filterPattern is null
        || string.Equals(filterPattern, "ALL", StringComparison.OrdinalIgnoreCase)
        || string.Equals(filterPattern, pat, StringComparison.OrdinalIgnoreCase);

    private static void BlockingFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
    }

    private static async Task PreJitAsync(string? filterPattern)
    {
        string[] pipelinePatterns = ["P1", "P2", "P3", "P4", "P5"];
        bool anyPipeline = false;
        foreach (string pat in pipelinePatterns)
        {
            if (MatchesPattern(filterPattern, pat))
            {
                anyPipeline = true;
                break;
            }
        }

        if (anyPipeline)
        {
            WarmArrayPoolSlots(64);
            WarmArrayPoolSlots(65536);

            foreach (string pat in pipelinePatterns)
            {
                if (!MatchesPattern(filterPattern, pat))
                {
                    continue;
                }

                bool p5 = string.Equals(pat, "P5", StringComparison.Ordinal);
                using P1CellPipelines warmSmallA = new(singleWriter: true, singleReader: !p5);
                using P1CellPipelines? warmSmallB = string.Equals(pat, "P1", StringComparison.Ordinal)
                    ? null
                    : new P1CellPipelines(singleWriter: !p5, singleReader: true);

                for (int pass = 0; pass < 2; pass++)
                {
                    for (int layout = 0; layout < 4; layout++)
                    {
                        for (int i = 0; i < 40; i++)
                        {
                            bool touched = (i & 1) != 0;
                            for (int a = 0; a < 7; a++)
                            {
                                _ = await DispatchPipelineAsync(pat, warmSmallA, warmSmallB, (P1Arm)a, layout, 64, touched, 32).ConfigureAwait(false);
                            }
                        }
                    }

                    if (JitTierRecord.IsTieredEnabled)
                    {
                        await Task.Delay(50).ConfigureAwait(false);
                    }
                }
            }
        }

        if (MatchesPattern(filterPattern, "P6"))
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int layout = 0; layout < 4; layout++)
                {
                    for (int i = 0; i < 80; i++)
                    {
                        bool touched = (i & 1) != 0;
                        _ = Dispatch("P6", Impl.Nam, layout, 64, touched, 128, 1);
                        _ = Dispatch("P6", Impl.ArrayPool, layout, 64, touched, 128, 1);
                        _ = Dispatch("P6", Impl.NewArray, layout, 64, touched, 128, 1);
                        _ = Dispatch("P6", Impl.Nam, layout, 65536, touched, 16, 1);
                        _ = Dispatch("P6", Impl.ArrayPool, layout, 65536, touched, 16, 1);
                        _ = Dispatch("P6", Impl.Nam, layout, 64, touched, 128, 2);
                        _ = Dispatch("P6", Impl.ArrayPool, layout, 64, touched, 128, 2);
                        _ = Dispatch("P6", Impl.NewArray, layout, 64, touched, 128, 2);
                    }
                }

                if (JitTierRecord.IsTieredEnabled)
                {
                    await Task.Delay(60).ConfigureAwait(false);
                }
            }
        }

        BlockingFullGc();
    }

    private static void WarmArrayPoolSlots(int size)
    {
        int count = size >= 512 * 1024 ? 8 : P1Capacity;
        byte[][] held = new byte[count][];
        foreach (ref byte[] slot in held.AsSpan())
        {
            byte[] arr = ArrayPool<byte>.Shared.Rent(size);
            arr.AsSpan(0, size).Clear();
            slot = arr;
        }

        foreach (byte[] arr in held)
        {
            ArrayPool<byte>.Shared.Return(arr);
        }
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
            return size <= 4096 ? 120_000 : 60_000;
        }

        return size switch
        {
            <= 64 => 200_000,
            <= 4096 => 40_000,
            <= 131072 => 4_000,
            _ => 256,
        };
    }

    private static int BlkOpsForP1Cell(int size, bool touched, int ops) =>
        !touched || size <= 4096 ? Math.Min(ops, 40_000) : ops;

    private static int NewArrayOpsForCell(int size, int ops) =>
        Math.Min(
            ops,
            size switch
            {
                < 65536 => ops,
                <= 131072 => 512,
                _ => 64,
            });

    private static string[] GetPipelineJitPatterns(string pattern) => pattern switch
    {
        "P1" or "P2" =>
        [
            "TransferMatrixBenchmark:RunP1Producer",
            "TransferMatrixBenchmark:RunP1Consumer",
            "TransferMatrixBenchmark:RunP1BoundedChannelAsync",
            "SharedArrayPool`1[byte]:Rent(",
            "SharedArrayPool`1[byte]:Return(",
        ],
        "P3" =>
        [
            "TransferMatrixBenchmark:RunP3Creator",
            "TransferMatrixBenchmark:RunRelayStage",
            "TransferMatrixBenchmark:RunP3BoundedChannelAsync",
            "SharedArrayPool`1[byte]:Rent(",
            "SharedArrayPool`1[byte]:Return(",
        ],
        "P4" =>
        [
            "TransferMatrixBenchmark:RunP1Producer",
            "TransferMatrixBenchmark:RunRelayStage",
            "TransferMatrixBenchmark:RunP1Consumer",
            "TransferMatrixBenchmark:RunP4BoundedChannelAsync",
            "SharedArrayPool`1[byte]:Rent(",
            "SharedArrayPool`1[byte]:Return(",
        ],
        "P5" =>
        [
            "TransferMatrixBenchmark:RunP5Producer",
            "TransferMatrixBenchmark:RunP5Worker",
            "TransferMatrixBenchmark:RunP1Consumer",
            "TransferMatrixBenchmark:RunP5BoundedChannelAsync",
            "SharedArrayPool`1[byte]:Rent(",
            "SharedArrayPool`1[byte]:Return(",
        ],
        _ => ["SharedArrayPool`1[byte]:Rent(", "SharedArrayPool`1[byte]:Return("],
    };

    private static async Task<bool> RunPipelineCellAsync(string pattern, int size, bool touched, int samples)
    {
        int threads = pattern switch
        {
            "P1" or "P3" => 2,
            "P4" => 3,
            _ => 4,
        };
        int ops = OpsForCell(size, touched);
        if (string.Equals(pattern, "P2", StringComparison.Ordinal))
        {
            ops = Math.Max(64, ops / 2);
        }

        int warmOps = Math.Max(64, ops / 4);
        bool p5 = string.Equals(pattern, "P5", StringComparison.Ordinal);

        WarmArrayPoolSlots(size);
        using P1CellPipelines pipeA = new(singleWriter: true, singleReader: !p5);
        using P1CellPipelines? pipeB = string.Equals(pattern, "P1", StringComparison.Ordinal)
            ? null
            : new P1CellPipelines(singleWriter: !p5, singleReader: true);

        double warmPrev = 0;
        double warmLast = 0;
        for (int w = 0; w < 6; w++)
        {
            int layout = w & 3;
            int naWarm = NewArrayOpsForCell(size, warmOps);
            int blkWarm = BlkOpsForP1Cell(size, touched, warmOps);
            SampleMetric mNam = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.Nam, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.BcArrayPool, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.CqArrayPool, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.BlkArrayPool, layout, size, touched, blkWarm).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.BcNewArray, layout, size, touched, naWarm).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.CqNewArray, layout, size, touched, naWarm).ConfigureAwait(false);
            _ = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, P1Arm.BlkNewArray, layout, size, touched, Math.Min(naWarm, blkWarm)).ConfigureAwait(false);
            if (size >= 65536)
            {
                BlockingFullGc();
            }

            warmPrev = warmLast;
            warmLast = mNam.WallNs;
        }

        BlockingFullGc();

        JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetPipelineJitPatterns(pattern));
        string loadStart = ReadLoadAvg();
        const int ArmCount = 7;
        SampleMetric[][] armSamples = new SampleMetric[ArmCount][];
        foreach (ref SampleMetric[] row in armSamples.AsSpan())
        {
            row = new SampleMetric[samples];
        }

        for (int s = 0; s < samples; s++)
        {
            int layout = s & 3;
            for (int step = 0; step < ArmCount; step++)
            {
                int armIdx = (s & 1) == 0
                    ? (s + step) % ArmCount
                    : (s + ArmCount - 1 - step) % ArmCount;
                P1Arm arm = (P1Arm)armIdx;

                bool isNewArray = arm is P1Arm.BcNewArray or P1Arm.CqNewArray or P1Arm.BlkNewArray;
                bool isBlk = arm is P1Arm.BlkArrayPool or P1Arm.BlkNewArray;
                if (size >= 65536 && !isNewArray)
                {
                    _ = await DispatchPipelineAsync(pattern, pipeA, pipeB, arm, layout, size, touched, Math.Min(ops, 8)).ConfigureAwait(false);
                }

                int armOps = isNewArray ? NewArrayOpsForCell(size, ops) : ops;
                if (isBlk)
                {
                    armOps = BlkOpsForP1Cell(size, touched, armOps);
                }

                SampleMetric m = await MeasurePipelineOnceAsync(pattern, pipeA, pipeB, arm, layout, size, touched, armOps).ConfigureAwait(false);
                armSamples[armIdx][s] = m;

                if (isNewArray && size >= 65536)
                {
                    BlockingFullGc();
                }
            }
        }

        string loadEnd = ReadLoadAvg();
        (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);

        double[][] armWalls = new double[ArmCount][];
        double[][] armCpus = new double[ArmCount][];
        double[] medWalls = new double[ArmCount];
        double[] medCpus = new double[ArmCount];
        for (int a = 0; a < ArmCount; a++)
        {
            armWalls[a] = [.. armSamples[a].Select(static x => x.WallNs)];
            armCpus[a] = [.. armSamples[a].Select(static x => x.CpuNs)];
            medWalls[a] = Median(armWalls[a]);
            medCpus[a] = Median(armCpus[a]);
        }

        int bestWallArm = 1;
        int bestCpuArm = 1;
        for (int a = 2; a < ArmCount; a++)
        {
            if (medWalls[a] < medWalls[bestWallArm])
            {
                bestWallArm = a;
            }

            if (medCpus[a] < medCpus[bestCpuArm])
            {
                bestCpuArm = a;
            }
        }

        double[] wallPairRatios = new double[samples];
        double[] cpuPairRatios = new double[samples];
        for (int s = 0; s < samples; s++)
        {
            double bestWall = double.MaxValue;
            double bestCpu = double.MaxValue;
            foreach (ref readonly SampleMetric[] baselineSamples in armSamples.AsSpan(1))
            {
                if (baselineSamples[s].WallNs < bestWall)
                {
                    bestWall = baselineSamples[s].WallNs;
                }

                if (baselineSamples[s].CpuNs < bestCpu)
                {
                    bestCpu = baselineSamples[s].CpuNs;
                }
            }

            wallPairRatios[s] = armSamples[0][s].WallNs / Math.Max(1.0, bestWall);
            cpuPairRatios[s] = armSamples[0][s].CpuNs / Math.Max(1.0, bestCpu);
        }

        double medWallRatio = Median(wallPairRatios);
        double medCpuRatio = Median(cpuPairRatios);
        bool pass = medWallRatio < 1.000 && medCpuRatio < 1.000;

        double namMedWall = medWalls[0];
        double namMinWall = armWalls[0].Min();
        double namWallIqr = Iqr(armWalls[0]);

        double namMedCpu = medCpus[0];
        double namMinCpu = armCpus[0].Min();
        double namCpuIqr = Iqr(armCpus[0]);

        double medManagedB = Median([.. armSamples[0].Select(static x => x.ManagedBytes)]);
        double medNatAlloc = Median([.. armSamples[0].Select(static x => x.NativeAllocs)]);
        long steadyNatB = armSamples[0][^1].SteadyNativeBytes;
        long maxRssKiB = armSamples[0].Max(static x => x.MaxRssKiB);
        BlockingFullGc();
        long heapB = GC.GetTotalMemory(forceFullCollection: false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CELL|Pat={pattern}|T={threads}|Size={size}|Touch={(touched ? 1 : 0)}|Pass={pass}"
            + $"|WallRatio={medWallRatio:F4}|CpuRatio={medCpuRatio:F4}"
            + $"|NamWall={namMedWall:F1}(min={namMinWall:F1},iqr={namWallIqr:F1})"
            + $"|BcApWall={medWalls[1]:F1}|BcNaWall={medWalls[2]:F1}|CqApWall={medWalls[3]:F1}|CqNaWall={medWalls[4]:F1}|BlkApWall={medWalls[5]:F1}|BlkNaWall={medWalls[6]:F1}(best={P1ArmNames[bestWallArm]})"
            + $"|NamCpu={namMedCpu:F1}(min={namMinCpu:F1},iqr={namCpuIqr:F1})"
            + $"|BcApCpu={medCpus[1]:F1}|BcNaCpu={medCpus[2]:F1}|CqApCpu={medCpus[3]:F1}|CqNaCpu={medCpus[4]:F1}|BlkApCpu={medCpus[5]:F1}|BlkNaCpu={medCpus[6]:F1}(best={P1ArmNames[bestCpuArm]})"
            + $"|Warm={warmPrev:F1}->{warmLast:F1}|ManagedB={medManagedB:F2}|NatAlloc={medNatAlloc:F4}|SteadyNatB={steadyNatB}|HeapB={heapB}|PeakRssKiB={maxRssKiB}|Jit={JitTierRecord.SettingTag}|JitProof={jitProof}|Load=\"{loadStart}->{loadEnd}\""));

        return pass;
    }

    private static async Task<SampleMetric> MeasurePipelineOnceAsync(
        string pattern,
        P1CellPipelines pipeA,
        P1CellPipelines? pipeB,
        P1Arm arm,
        int layout,
        int size,
        bool touched,
        int ops)
    {
        NativeMemoryStatistics snap0 = NativeMemoryDiagnostics.Snapshot();
        Environment.ProcessCpuUsage cpu0 = Environment.CpuUsage;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long totalOps = await DispatchPipelineAsync(pattern, pipeA, pipeB, arm, layout, size, touched, ops).ConfigureAwait(false);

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

    private static async Task<long> DispatchPipelineAsync(
        string pattern,
        P1CellPipelines pipeA,
        P1CellPipelines? pipeB,
        P1Arm arm,
        int layout,
        int size,
        bool touched,
        int ops)
    {
        int pad = layout switch
        {
            0 => L0.Pad(s_padSeed),
            1 => L1.Pad(s_padSeed),
            2 => L2.Pad(s_padSeed),
            _ => L3.Pad(s_padSeed),
        };
        Interlocked.Add(ref s_sink, pad);

        if (arm is P1Arm.BcArrayPool or P1Arm.BcNewArray)
        {
            bool useArrayPool = arm == P1Arm.BcArrayPool;
            switch (pattern)
            {
                case "P1":
                    switch (layout)
                    {
                        case 0: await RunP1BoundedChannelAsync<L0>(pipeA.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 1: await RunP1BoundedChannelAsync<L1>(pipeA.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 2: await RunP1BoundedChannelAsync<L2>(pipeA.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        default: await RunP1BoundedChannelAsync<L3>(pipeA.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                    }

                    return ops;

                case "P2":
                    switch (layout)
                    {
                        case 0:
                            await Task.WhenAll(
                                RunP1BoundedChannelAsync<L0>(pipeA.BoundedChannel, useArrayPool, size, touched, ops),
                                RunP1BoundedChannelAsync<L0>(pipeB!.BoundedChannel, useArrayPool, size, touched, ops)).ConfigureAwait(false);
                            break;
                        case 1:
                            await Task.WhenAll(
                                RunP1BoundedChannelAsync<L1>(pipeA.BoundedChannel, useArrayPool, size, touched, ops),
                                RunP1BoundedChannelAsync<L1>(pipeB!.BoundedChannel, useArrayPool, size, touched, ops)).ConfigureAwait(false);
                            break;
                        case 2:
                            await Task.WhenAll(
                                RunP1BoundedChannelAsync<L2>(pipeA.BoundedChannel, useArrayPool, size, touched, ops),
                                RunP1BoundedChannelAsync<L2>(pipeB!.BoundedChannel, useArrayPool, size, touched, ops)).ConfigureAwait(false);
                            break;
                        default:
                            await Task.WhenAll(
                                RunP1BoundedChannelAsync<L3>(pipeA.BoundedChannel, useArrayPool, size, touched, ops),
                                RunP1BoundedChannelAsync<L3>(pipeB!.BoundedChannel, useArrayPool, size, touched, ops)).ConfigureAwait(false);
                            break;
                    }

                    return 2L * ops;

                case "P3":
                    switch (layout)
                    {
                        case 0: await RunP3BoundedChannelAsync<L0>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 1: await RunP3BoundedChannelAsync<L1>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 2: await RunP3BoundedChannelAsync<L2>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        default: await RunP3BoundedChannelAsync<L3>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                    }

                    return ops;

                case "P4":
                    switch (layout)
                    {
                        case 0: await RunP4BoundedChannelAsync<L0>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 1: await RunP4BoundedChannelAsync<L1>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 2: await RunP4BoundedChannelAsync<L2>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        default: await RunP4BoundedChannelAsync<L3>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                    }

                    return ops;

                case "P5":
                    switch (layout)
                    {
                        case 0: await RunP5BoundedChannelAsync<L0>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 1: await RunP5BoundedChannelAsync<L1>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        case 2: await RunP5BoundedChannelAsync<L2>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                        default: await RunP5BoundedChannelAsync<L3>(pipeA.BoundedChannel, pipeB!.BoundedChannel, useArrayPool, size, touched, ops).ConfigureAwait(false); break;
                    }

                    return ops;
            }
        }

        switch (pattern)
        {
            case "P1":
                GetP1Rig().Run(pipeA, arm, layout, size, touched, ops);
                return ops;
            case "P2":
                GetP2Rig().Run(pipeA, pipeB!, arm, layout, size, touched, ops);
                return 2L * ops;
            case "P3":
                GetP3Rig().Run(pipeA, pipeB!, arm, layout, size, touched, ops);
                return ops;
            case "P4":
                GetP4Rig().Run(pipeA, pipeB!, arm, layout, size, touched, ops);
                return ops;
            case "P5":
                GetP5Rig().Run(pipeA, pipeB!, arm, layout, size, touched, ops);
                return ops;
            default:
                throw new ArgumentOutOfRangeException(nameof(pattern), pattern, null);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task RunP1BoundedChannelAsync<TPad>(
        Channel<byte[]> channel,
        bool useArrayPool,
        int size,
        bool touched,
        int ops)
        where TPad : struct, ILayoutPad
    {
        ChannelWriter<byte[]> writer = channel.Writer;
        ChannelReader<byte[]> reader = channel.Reader;
        int p = TPad.Pad(size);

        Task prod = Task.Run(async () =>
        {
            long pSum = 0;
            if (useArrayPool)
            {
                if (touched)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                        buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                        if (!writer.TryWrite(buf))
                        {
                            await writer.WriteAsync(buf).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                        pSum += buf.Length;
                        if (!writer.TryWrite(buf))
                        {
                            await writer.WriteAsync(buf).ConfigureAwait(false);
                        }
                    }
                }
            }
            else
            {
                if (touched)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        byte[] buf = new byte[size];
                        buf.AsSpan().Fill((byte)((i + p) & 0x7F));
                        if (!writer.TryWrite(buf))
                        {
                            await writer.WriteAsync(buf).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        byte[] buf = new byte[size];
                        pSum += buf.Length;
                        if (!writer.TryWrite(buf))
                        {
                            await writer.WriteAsync(buf).ConfigureAwait(false);
                        }
                    }
                }
            }

            Interlocked.Add(ref s_sink, pSum);
        });

        Task cons = Task.Run(async () =>
        {
            long cSum = p;
            int received = 0;
            if (useArrayPool)
            {
                if (touched)
                {
                    while (received < ops)
                    {
                        while (received < ops && reader.TryRead(out byte[]? buf))
                        {
                            cSum += ChecksumAllBytes(buf.AsSpan(0, size));
                            ArrayPool<byte>.Shared.Return(buf);
                            received++;
                        }

                        if (received < ops)
                        {
                            _ = await reader.WaitToReadAsync().ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    while (received < ops)
                    {
                        while (received < ops && reader.TryRead(out byte[]? buf))
                        {
                            cSum += size;
                            ArrayPool<byte>.Shared.Return(buf);
                            received++;
                        }

                        if (received < ops)
                        {
                            _ = await reader.WaitToReadAsync().ConfigureAwait(false);
                        }
                    }
                }
            }
            else
            {
                if (touched)
                {
                    while (received < ops)
                    {
                        while (received < ops && reader.TryRead(out byte[]? buf))
                        {
                            cSum += ChecksumAllBytes(buf.AsSpan(0, size));
                            received++;
                        }

                        if (received < ops)
                        {
                            _ = await reader.WaitToReadAsync().ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    while (received < ops)
                    {
                        while (received < ops && reader.TryRead(out byte[]? buf))
                        {
                            cSum += buf.Length;
                            received++;
                        }

                        if (received < ops)
                        {
                            _ = await reader.WaitToReadAsync().ConfigureAwait(false);
                        }
                    }
                }
            }

            Interlocked.Add(ref s_sink, cSum);
        });

        return Task.WhenAll(prod, cons);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task RunP3BoundedChannelAsync<TPad>(
        Channel<byte[]> channelAB,
        Channel<byte[]> channelBA,
        bool useArrayPool,
        int size,
        bool touched,
        int ops)
        where TPad : struct, ILayoutPad
    {
        ChannelWriter<byte[]> writerAB = channelAB.Writer;
        ChannelReader<byte[]> readerAB = channelAB.Reader;
        ChannelWriter<byte[]> writerBA = channelBA.Writer;
        ChannelReader<byte[]> readerBA = channelBA.Reader;
        int p = TPad.Pad(size);
        const int Window = 32;

        Task creator = Task.Run(async () =>
        {
            long sum = 0;
            int sent = 0;
            int recv = 0;
            while (recv < ops)
            {
                while (sent < ops && (sent - recv) < Window)
                {
                    byte[] buf = useArrayPool ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                    if (touched)
                    {
                        buf.AsSpan(0, size).Fill((byte)((sent + p) & 0x7F));
                    }
                    else
                    {
                        sum += buf.Length;
                    }

                    if (!writerAB.TryWrite(buf))
                    {
                        await writerAB.WriteAsync(buf).ConfigureAwait(false);
                    }

                    sent++;
                }

                while (recv < ops && readerBA.TryRead(out byte[]? back))
                {
                    if (touched)
                    {
                        sum += ChecksumAllBytes(back.AsSpan(0, size));
                    }
                    else
                    {
                        sum += size;
                    }

                    if (useArrayPool)
                    {
                        ArrayPool<byte>.Shared.Return(back);
                    }

                    recv++;
                }

                if (recv < ops && (sent == ops || (sent - recv) >= Window))
                {
                    _ = await readerBA.WaitToReadAsync().ConfigureAwait(false);
                }
            }

            Interlocked.Add(ref s_sink, sum);
        });

        Task echo = Task.Run(async () =>
        {
            int echoed = 0;
            while (echoed < ops)
            {
                while (echoed < ops && readerAB.TryRead(out byte[]? buf))
                {
                    if (touched)
                    {
                        buf[0] ^= 0x5A;
                        buf[size - 1] ^= 0xA5;
                    }

                    if (!writerBA.TryWrite(buf))
                    {
                        await writerBA.WriteAsync(buf).ConfigureAwait(false);
                    }

                    echoed++;
                }

                if (echoed < ops)
                {
                    _ = await readerAB.WaitToReadAsync().ConfigureAwait(false);
                }
            }
        });

        return Task.WhenAll(creator, echo);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task RunP4BoundedChannelAsync<TPad>(
        Channel<byte[]> channelAB,
        Channel<byte[]> channelBC,
        bool useArrayPool,
        int size,
        bool touched,
        int ops)
        where TPad : struct, ILayoutPad
    {
        ChannelWriter<byte[]> writerAB = channelAB.Writer;
        ChannelReader<byte[]> readerAB = channelAB.Reader;
        ChannelWriter<byte[]> writerBC = channelBC.Writer;
        ChannelReader<byte[]> readerBC = channelBC.Reader;
        int p = TPad.Pad(size);

        Task stageA = Task.Run(async () =>
        {
            long sum = 0;
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = useArrayPool ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched)
                {
                    buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                }
                else
                {
                    sum += buf.Length;
                }

                if (!writerAB.TryWrite(buf))
                {
                    await writerAB.WriteAsync(buf).ConfigureAwait(false);
                }
            }

            Interlocked.Add(ref s_sink, sum);
        });

        Task stageB = Task.Run(async () =>
        {
            int relayed = 0;
            while (relayed < ops)
            {
                while (relayed < ops && readerAB.TryRead(out byte[]? buf))
                {
                    if (touched)
                    {
                        buf[0] ^= 0x5A;
                        buf[size - 1] ^= 0xA5;
                    }

                    if (!writerBC.TryWrite(buf))
                    {
                        await writerBC.WriteAsync(buf).ConfigureAwait(false);
                    }

                    relayed++;
                }

                if (relayed < ops)
                {
                    _ = await readerAB.WaitToReadAsync().ConfigureAwait(false);
                }
            }
        });

        Task stageC = Task.Run(async () =>
        {
            long sum = p;
            int recv = 0;
            while (recv < ops)
            {
                while (recv < ops && readerBC.TryRead(out byte[]? buf))
                {
                    if (touched)
                    {
                        sum += ChecksumAllBytes(buf.AsSpan(0, size));
                    }
                    else
                    {
                        sum += size;
                    }

                    if (useArrayPool)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }

                    recv++;
                }

                if (recv < ops)
                {
                    _ = await readerBC.WaitToReadAsync().ConfigureAwait(false);
                }
            }

            Interlocked.Add(ref s_sink, sum);
        });

        return Task.WhenAll(stageA, stageB, stageC);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Task RunP5BoundedChannelAsync<TPad>(
        Channel<byte[]> channelOut,
        Channel<byte[]> channelIn,
        bool useArrayPool,
        int size,
        bool touched,
        int ops)
        where TPad : struct, ILayoutPad
    {
        ChannelWriter<byte[]> writerOut = channelOut.Writer;
        ChannelReader<byte[]> readerOut = channelOut.Reader;
        ChannelWriter<byte[]> writerIn = channelIn.Writer;
        ChannelReader<byte[]> readerIn = channelIn.Reader;
        int p = TPad.Pad(size);

        Task prod = Task.Run(async () =>
        {
            long sum = 0;
            for (int i = 0; i < ops; i++)
            {
                byte[] buf = useArrayPool ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                if (touched)
                {
                    buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                }
                else
                {
                    sum += buf.Length;
                }

                if (!writerOut.TryWrite(buf))
                {
                    await writerOut.WriteAsync(buf).ConfigureAwait(false);
                }
            }

            byte[] sentinel = [];
            for (int k = 0; k < 2; k++)
            {
                if (!writerOut.TryWrite(sentinel))
                {
                    await writerOut.WriteAsync(sentinel).ConfigureAwait(false);
                }
            }

            Interlocked.Add(ref s_sink, sum);
        });

        async Task WorkerAsync()
        {
            while (true)
            {
                while (readerOut.TryRead(out byte[]? buf))
                {
                    if (buf.Length == 0)
                    {
                        return;
                    }

                    if (touched)
                    {
                        buf[0] ^= 0x5A;
                        buf[size - 1] ^= 0xA5;
                    }

                    if (!writerIn.TryWrite(buf))
                    {
                        await writerIn.WriteAsync(buf).ConfigureAwait(false);
                    }
                }

                _ = await readerOut.WaitToReadAsync().ConfigureAwait(false);
            }
        }

        Task w0 = Task.Run(WorkerAsync);
        Task w1 = Task.Run(WorkerAsync);

        Task sink = Task.Run(async () =>
        {
            long sum = p;
            int recv = 0;
            while (recv < ops)
            {
                while (recv < ops && readerIn.TryRead(out byte[]? buf))
                {
                    if (touched)
                    {
                        sum += ChecksumAllBytes(buf.AsSpan(0, size));
                    }
                    else
                    {
                        sum += size;
                    }

                    if (useArrayPool)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }

                    recv++;
                }

                if (recv < ops)
                {
                    _ = await readerIn.WaitToReadAsync().ConfigureAwait(false);
                }
            }

            Interlocked.Add(ref s_sink, sum);
        });

        return Task.WhenAll(prod, w0, w1, sink);
    }

    private sealed class BoundedConcQueue64 : IDisposable
    {
        private readonly ConcurrentQueue<byte[]> _queue = new();
        private readonly ManualResetEventSlim _canRead = new(initialState: false, spinCount: 0);
        private readonly ManualResetEventSlim _canWrite = new(initialState: false, spinCount: 0);
        private int _count;
        private int _writerWaiting;
        private int _readerWaiting;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Write(byte[] item)
        {
            if (Volatile.Read(ref _count) >= P1Capacity)
            {
                WaitForWriteSpace();
            }

            _queue.Enqueue(item);
            int after = Interlocked.Increment(ref _count);
            if (after >= 1 && Volatile.Read(ref _readerWaiting) != 0)
            {
                _canRead.Set();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WaitForWriteSpace()
        {
            SpinWait sw = default;
            while (Volatile.Read(ref _count) >= P1Capacity)
            {
                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                _canWrite.Reset();
                Volatile.Write(ref _writerWaiting, 1);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _count) < P1Capacity)
                {
                    Volatile.Write(ref _writerWaiting, 0);
                    return;
                }

                _canWrite.Wait();
                Volatile.Write(ref _writerWaiting, 0);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryRead([NotNullWhen(true)] out byte[]? item)
        {
            if (_queue.TryDequeue(out item))
            {
                int after = Interlocked.Decrement(ref _count);
                if (after < P1Capacity && Volatile.Read(ref _writerWaiting) != 0)
                {
                    _canWrite.Set();
                }

                return true;
            }

            return false;
        }

        internal void WaitToRead()
        {
            if (Volatile.Read(ref _count) > 0)
            {
                return;
            }

            SpinWait sw = default;
            while (Volatile.Read(ref _count) == 0)
            {
                if (sw.Count < 32)
                {
                    sw.SpinOnce(sleep1Threshold: -1);
                    continue;
                }

                _canRead.Reset();
                Volatile.Write(ref _readerWaiting, 1);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _count) > 0)
                {
                    Volatile.Write(ref _readerWaiting, 0);
                    return;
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

    private sealed class P1CellPipelines : IDisposable
    {
        internal readonly NativeChannel<byte> NamChannel;
        internal readonly Channel<byte[]> BoundedChannel;
        internal readonly BoundedConcQueue64 ConcQueue = new();
        internal readonly BlockingCollection<byte[]> BlockingCol = new(new ConcurrentQueue<byte[]>(), P1Capacity);

        internal P1CellPipelines(bool singleWriter = true, bool singleReader = true)
        {
            NamChannel = new NativeChannel<byte>(P1Capacity, singleWriter, singleReader, NativeMemoryReturn.Free);
            BoundedChannel = Channel.CreateBounded<byte[]>(
                new BoundedChannelOptions(P1Capacity)
                {
                    SingleWriter = singleWriter,
                    SingleReader = singleReader,
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                });
        }

        public void Dispose()
        {
            NamChannel.Dispose();
            ConcQueue.Dispose();
            BlockingCol.Dispose();
        }
    }

    private sealed class P1WorkerRig : IDisposable
    {
        private readonly Thread _producerThread;
        private readonly Barrier _startBarrier = new(2);
        private readonly Barrier _endBarrier = new(2);
        private P1CellPipelines? _pipes;
        private P1Arm _arm;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P1WorkerRig()
        {
            _producerThread = new Thread(ProducerLoop)
            {
                IsBackground = true,
                Name = "P1Producer",
            };
            _producerThread.Start();
        }

        private void ProducerLoop()
        {
            while (true)
            {
                _startBarrier.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                DispatchP1Producer(_pipes!, _arm, _layout, _size, _touched, _ops);
                _endBarrier.SignalAndWait();
            }
        }

        internal void Run(P1CellPipelines pipes, P1Arm arm, int layout, int size, bool touched, int ops)
        {
            _pipes = pipes;
            _arm = arm;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _startBarrier.SignalAndWait();
            DispatchP1Consumer(pipes, arm, layout, size, touched, ops);
            _endBarrier.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _startBarrier.SignalAndWait();
            _producerThread.Join();
            _startBarrier.Dispose();
            _endBarrier.Dispose();
        }
    }

    private static P1WorkerRig? s_p1Rig;
    private static P2WorkerRig? s_p2Rig;
    private static P3WorkerRig? s_p3Rig;
    private static P4WorkerRig? s_p4Rig;
    private static P5WorkerRig? s_p5Rig;

    private static P1WorkerRig GetP1Rig() => s_p1Rig ??= new P1WorkerRig();
    private static P2WorkerRig GetP2Rig() => s_p2Rig ??= new P2WorkerRig();
    private static P3WorkerRig GetP3Rig() => s_p3Rig ??= new P3WorkerRig();
    private static P4WorkerRig GetP4Rig() => s_p4Rig ??= new P4WorkerRig();
    private static P5WorkerRig GetP5Rig() => s_p5Rig ??= new P5WorkerRig();

    private sealed class P2WorkerRig : IDisposable
    {
        private readonly Thread _prod0;
        private readonly Thread _cons0;
        private readonly Thread _prod1;
        private readonly Barrier _start = new(4);
        private readonly Barrier _end = new(4);
        private P1CellPipelines? _pipe0;
        private P1CellPipelines? _pipe1;
        private P1Arm _arm;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P2WorkerRig()
        {
            _prod0 = new Thread(() => Loop(0)) { IsBackground = true, Name = "P2Prod0" };
            _cons0 = new Thread(() => Loop(1)) { IsBackground = true, Name = "P2Cons0" };
            _prod1 = new Thread(() => Loop(2)) { IsBackground = true, Name = "P2Prod1" };
            _prod0.Start();
            _cons0.Start();
            _prod1.Start();
        }

        private void Loop(int role)
        {
            while (true)
            {
                _start.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                switch (role)
                {
                    case 0: DispatchP1Producer(_pipe0!, _arm, _layout, _size, _touched, _ops); break;
                    case 1: DispatchP1Consumer(_pipe0!, _arm, _layout, _size, _touched, _ops); break;
                    default: DispatchP1Producer(_pipe1!, _arm, _layout, _size, _touched, _ops); break;
                }

                _end.SignalAndWait();
            }
        }

        internal void Run(P1CellPipelines pipe0, P1CellPipelines pipe1, P1Arm arm, int layout, int size, bool touched, int ops)
        {
            _pipe0 = pipe0;
            _pipe1 = pipe1;
            _arm = arm;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _start.SignalAndWait();
            DispatchP1Consumer(pipe1, arm, layout, size, touched, ops);
            _end.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _start.SignalAndWait();
            _prod0.Join();
            _cons0.Join();
            _prod1.Join();
            _start.Dispose();
            _end.Dispose();
        }
    }

    private sealed class P3WorkerRig : IDisposable
    {
        private readonly Thread _echoThread;
        private readonly Barrier _start = new(2);
        private readonly Barrier _end = new(2);
        private P1CellPipelines? _pipeAB;
        private P1CellPipelines? _pipeBA;
        private P1Arm _arm;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P3WorkerRig()
        {
            _echoThread = new Thread(EchoLoop) { IsBackground = true, Name = "P3Echo" };
            _echoThread.Start();
        }

        private void EchoLoop()
        {
            while (true)
            {
                _start.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                DispatchRelayStage(_pipeAB!, _pipeBA!, _arm, _layout, _size, _touched, _ops);
                _end.SignalAndWait();
            }
        }

        internal void Run(P1CellPipelines pipeAB, P1CellPipelines pipeBA, P1Arm arm, int layout, int size, bool touched, int ops)
        {
            _pipeAB = pipeAB;
            _pipeBA = pipeBA;
            _arm = arm;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _start.SignalAndWait();
            DispatchP3Creator(pipeAB, pipeBA, arm, layout, size, touched, ops);
            _end.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _start.SignalAndWait();
            _echoThread.Join();
            _start.Dispose();
            _end.Dispose();
        }
    }

    private sealed class P4WorkerRig : IDisposable
    {
        private readonly Thread _stageA;
        private readonly Thread _stageB;
        private readonly Barrier _start = new(3);
        private readonly Barrier _end = new(3);
        private P1CellPipelines? _pipeAB;
        private P1CellPipelines? _pipeBC;
        private P1Arm _arm;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P4WorkerRig()
        {
            _stageA = new Thread(() => Loop(0)) { IsBackground = true, Name = "P4StageA" };
            _stageB = new Thread(() => Loop(1)) { IsBackground = true, Name = "P4StageB" };
            _stageA.Start();
            _stageB.Start();
        }

        private void Loop(int role)
        {
            while (true)
            {
                _start.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                if (role == 0)
                {
                    DispatchP1Producer(_pipeAB!, _arm, _layout, _size, _touched, _ops);
                }
                else
                {
                    DispatchRelayStage(_pipeAB!, _pipeBC!, _arm, _layout, _size, _touched, _ops);
                }

                _end.SignalAndWait();
            }
        }

        internal void Run(P1CellPipelines pipeAB, P1CellPipelines pipeBC, P1Arm arm, int layout, int size, bool touched, int ops)
        {
            _pipeAB = pipeAB;
            _pipeBC = pipeBC;
            _arm = arm;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _start.SignalAndWait();
            DispatchP1Consumer(pipeBC, arm, layout, size, touched, ops);
            _end.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _start.SignalAndWait();
            _stageA.Join();
            _stageB.Join();
            _start.Dispose();
            _end.Dispose();
        }
    }

    private sealed class P5WorkerRig : IDisposable
    {
        private readonly Thread _prod;
        private readonly Thread _worker0;
        private readonly Thread _worker1;
        private readonly Barrier _start = new(4);
        private readonly Barrier _end = new(4);
        private P1CellPipelines? _pipeOut;
        private P1CellPipelines? _pipeIn;
        private P1Arm _arm;
        private int _layout;
        private int _size;
        private bool _touched;
        private int _ops;
        private volatile bool _stop;

        internal P5WorkerRig()
        {
            _prod = new Thread(() => Loop(0)) { IsBackground = true, Name = "P5Prod" };
            _worker0 = new Thread(() => Loop(1)) { IsBackground = true, Name = "P5Worker0" };
            _worker1 = new Thread(() => Loop(2)) { IsBackground = true, Name = "P5Worker1" };
            _prod.Start();
            _worker0.Start();
            _worker1.Start();
        }

        private void Loop(int role)
        {
            while (true)
            {
                _start.SignalAndWait();
                if (_stop)
                {
                    return;
                }

                if (role == 0)
                {
                    DispatchP5Producer(_pipeOut!, _arm, _layout, _size, _touched, _ops);
                }
                else
                {
                    DispatchP5Worker(_pipeOut!, _pipeIn!, _arm, _layout, _size, _touched);
                }

                _end.SignalAndWait();
            }
        }

        internal void Run(P1CellPipelines pipeOut, P1CellPipelines pipeIn, P1Arm arm, int layout, int size, bool touched, int ops)
        {
            _pipeOut = pipeOut;
            _pipeIn = pipeIn;
            _arm = arm;
            _layout = layout;
            _size = size;
            _touched = touched;
            _ops = ops;
            _start.SignalAndWait();
            DispatchP1Consumer(pipeIn, arm, layout, size, touched, ops);
            _end.SignalAndWait();
        }

        public void Dispose()
        {
            _stop = true;
            _start.SignalAndWait();
            _prod.Join();
            _worker0.Join();
            _worker1.Join();
            _start.Dispose();
            _end.Dispose();
        }
    }

    private static void DispatchP3Creator(P1CellPipelines pipeAB, P1CellPipelines pipeBA, P1Arm arm, int layout, int size, bool touched, int ops)
    {
        switch (layout)
        {
            case 0: RunP3Creator<L0>(pipeAB, pipeBA, arm, size, touched, ops); break;
            case 1: RunP3Creator<L1>(pipeAB, pipeBA, arm, size, touched, ops); break;
            case 2: RunP3Creator<L2>(pipeAB, pipeBA, arm, size, touched, ops); break;
            default: RunP3Creator<L3>(pipeAB, pipeBA, arm, size, touched, ops); break;
        }
    }

    private static void DispatchRelayStage(P1CellPipelines pipeIn, P1CellPipelines pipeOut, P1Arm arm, int layout, int size, bool touched, int ops)
    {
        switch (layout)
        {
            case 0: RunRelayStage<L0>(pipeIn, pipeOut, arm, size, touched, ops); break;
            case 1: RunRelayStage<L1>(pipeIn, pipeOut, arm, size, touched, ops); break;
            case 2: RunRelayStage<L2>(pipeIn, pipeOut, arm, size, touched, ops); break;
            default: RunRelayStage<L3>(pipeIn, pipeOut, arm, size, touched, ops); break;
        }
    }

    private static void DispatchP5Producer(P1CellPipelines pipeOut, P1Arm arm, int layout, int size, bool touched, int ops)
    {
        switch (layout)
        {
            case 0: RunP5Producer<L0>(pipeOut, arm, size, touched, ops); break;
            case 1: RunP5Producer<L1>(pipeOut, arm, size, touched, ops); break;
            case 2: RunP5Producer<L2>(pipeOut, arm, size, touched, ops); break;
            default: RunP5Producer<L3>(pipeOut, arm, size, touched, ops); break;
        }
    }

    private static void DispatchP5Worker(P1CellPipelines pipeOut, P1CellPipelines pipeIn, P1Arm arm, int layout, int size, bool touched)
    {
        switch (layout)
        {
            case 0: RunP5Worker<L0>(pipeOut, pipeIn, arm, size, touched); break;
            case 1: RunP5Worker<L1>(pipeOut, pipeIn, arm, size, touched); break;
            case 2: RunP5Worker<L2>(pipeOut, pipeIn, arm, size, touched); break;
            default: RunP5Worker<L3>(pipeOut, pipeIn, arm, size, touched); break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP3Creator<TPad>(P1CellPipelines pipeAB, P1CellPipelines pipeBA, P1Arm arm, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        long sum = 0;
        int sent = 0;
        int recv = 0;
        const int Window = 32;

        switch (arm)
        {
            case P1Arm.Nam:
                {
                    NativeChannel<byte> chAB = pipeAB.NamChannel;
                    NativeChannel<byte> chBA = pipeBA.NamChannel;
                    while (recv < ops)
                    {
                        while (sent < ops && (sent - recv) < Window)
                        {
                            if (touched)
                            {
                                NativeChannelLease<byte> lease = chAB.Rent(size, (byte)((sent + p) & 0x7F));
                                chAB.Write(ref lease);
                            }
                            else
                            {
                                NativeChannelLease<byte> lease = chAB.RentUninitialized(size);
                                sum += lease.Length;
                                chAB.Write(ref lease);
                            }

                            sent++;
                        }

                        while (recv < ops && chBA.TryRead(out NativeChannelLease<byte> back))
                        {
                            if (touched)
                            {
                                sum += ChecksumAllBytes(back.AsSpan());
                            }
                            else
                            {
                                sum += back.Length;
                            }

                            back.Dispose();
                            recv++;
                        }

                        if (recv < ops && (sent == ops || (sent - recv) >= Window))
                        {
                            _ = chBA.WaitToRead();
                        }
                    }

                    break;
                }
            case P1Arm.CqArrayPool:
            case P1Arm.CqNewArray:
                {
                    bool useAp = arm == P1Arm.CqArrayPool;
                    BoundedConcQueue64 cqAB = pipeAB.ConcQueue;
                    BoundedConcQueue64 cqBA = pipeBA.ConcQueue;
                    while (recv < ops)
                    {
                        while (sent < ops && (sent - recv) < Window)
                        {
                            byte[] buf = useAp ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((sent + p) & 0x7F));
                            }
                            else
                            {
                                sum += buf.Length;
                            }

                            cqAB.Write(buf);
                            sent++;
                        }

                        while (recv < ops && cqBA.TryRead(out byte[]? back))
                        {
                            if (touched)
                            {
                                sum += ChecksumAllBytes(back.AsSpan(0, size));
                            }
                            else
                            {
                                sum += size;
                            }

                            if (useAp)
                            {
                                ArrayPool<byte>.Shared.Return(back);
                            }

                            recv++;
                        }

                        if (recv < ops && (sent == ops || (sent - recv) >= Window))
                        {
                            cqBA.WaitToRead();
                        }
                    }

                    break;
                }
            default:
                {
                    bool useAp = arm == P1Arm.BlkArrayPool;
                    BlockingCollection<byte[]> blkAB = pipeAB.BlockingCol;
                    BlockingCollection<byte[]> blkBA = pipeBA.BlockingCol;
                    while (recv < ops)
                    {
                        while (sent < ops && (sent - recv) < Window)
                        {
                            byte[] buf = useAp ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((sent + p) & 0x7F));
                            }
                            else
                            {
                                sum += buf.Length;
                            }

                            blkAB.Add(buf);
                            sent++;
                        }

                        while (recv < ops && blkBA.TryTake(out byte[]? back))
                        {
                            if (touched)
                            {
                                sum += ChecksumAllBytes(back.AsSpan(0, size));
                            }
                            else
                            {
                                sum += size;
                            }

                            if (useAp)
                            {
                                ArrayPool<byte>.Shared.Return(back);
                            }

                            recv++;
                        }

                        if (recv < ops && (sent == ops || (sent - recv) >= Window))
                        {
                            byte[] back = blkBA.Take();
                            if (touched)
                            {
                                sum += ChecksumAllBytes(back.AsSpan(0, size));
                            }
                            else
                            {
                                sum += size;
                            }

                            if (useAp)
                            {
                                ArrayPool<byte>.Shared.Return(back);
                            }

                            recv++;
                        }
                    }

                    break;
                }
        }

        Interlocked.Add(ref s_sink, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunRelayStage<TPad>(P1CellPipelines pipeIn, P1CellPipelines pipeOut, P1Arm arm, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        Interlocked.Add(ref s_sink, p & 7);
        int relayed = 0;

        switch (arm)
        {
            case P1Arm.Nam:
                {
                    NativeChannel<byte> chIn = pipeIn.NamChannel;
                    NativeChannel<byte> chOut = pipeOut.NamChannel;
                    while (relayed < ops)
                    {
                        while (relayed < ops && chIn.TryRead(out NativeChannelLease<byte> lease))
                        {
                            if (touched)
                            {
                                Span<byte> s = lease.AsSpan();
                                s[0] ^= 0x5A;
                                s[size - 1] ^= 0xA5;
                            }

                            chOut.Write(ref lease);
                            relayed++;
                        }

                        if (relayed < ops)
                        {
                            _ = chIn.WaitToRead();
                        }
                    }

                    break;
                }
            case P1Arm.CqArrayPool:
            case P1Arm.CqNewArray:
                {
                    BoundedConcQueue64 cqIn = pipeIn.ConcQueue;
                    BoundedConcQueue64 cqOut = pipeOut.ConcQueue;
                    while (relayed < ops)
                    {
                        while (relayed < ops && cqIn.TryRead(out byte[]? buf))
                        {
                            if (touched)
                            {
                                buf[0] ^= 0x5A;
                                buf[size - 1] ^= 0xA5;
                            }

                            cqOut.Write(buf);
                            relayed++;
                        }

                        if (relayed < ops)
                        {
                            cqIn.WaitToRead();
                        }
                    }

                    break;
                }
            default:
                {
                    BlockingCollection<byte[]> blkIn = pipeIn.BlockingCol;
                    BlockingCollection<byte[]> blkOut = pipeOut.BlockingCol;
                    for (int i = 0; i < ops; i++)
                    {
                        byte[] buf = blkIn.Take();
                        if (touched)
                        {
                            buf[0] ^= 0x5A;
                            buf[size - 1] ^= 0xA5;
                        }

                        blkOut.Add(buf);
                    }

                    break;
                }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP5Producer<TPad>(P1CellPipelines pipeOut, P1Arm arm, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        RunP1Producer<TPad>(pipeOut, arm, size, touched, ops);
        switch (arm)
        {
            case P1Arm.Nam:
                for (int k = 0; k < 2; k++)
                {
                    NativeChannelLease<byte> end = pipeOut.NamChannel.RentUninitialized(0);
                    pipeOut.NamChannel.Write(ref end);
                }

                break;
            case P1Arm.CqArrayPool:
            case P1Arm.CqNewArray:
                for (int k = 0; k < 2; k++)
                {
                    pipeOut.ConcQueue.Write([]);
                }

                break;
            default:
                for (int k = 0; k < 2; k++)
                {
                    pipeOut.BlockingCol.Add([]);
                }

                break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP5Worker<TPad>(P1CellPipelines pipeOut, P1CellPipelines pipeIn, P1Arm arm, int size, bool touched)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        Interlocked.Add(ref s_sink, p & 7);

        switch (arm)
        {
            case P1Arm.Nam:
                {
                    NativeChannel<byte> chOut = pipeOut.NamChannel;
                    NativeChannel<byte> chIn = pipeIn.NamChannel;
                    while (true)
                    {
                        while (chOut.TryRead(out NativeChannelLease<byte> lease))
                        {
                            if (lease.Length == 0)
                            {
                                lease.Dispose();
                                return;
                            }

                            if (touched)
                            {
                                Span<byte> s = lease.AsSpan();
                                s[0] ^= 0x5A;
                                s[size - 1] ^= 0xA5;
                            }

                            chIn.Write(ref lease);
                        }

                        _ = chOut.WaitToRead();
                    }
                }
            case P1Arm.CqArrayPool:
            case P1Arm.CqNewArray:
                {
                    BoundedConcQueue64 cqOut = pipeOut.ConcQueue;
                    BoundedConcQueue64 cqIn = pipeIn.ConcQueue;
                    while (true)
                    {
                        while (cqOut.TryRead(out byte[]? buf))
                        {
                            if (buf.Length == 0)
                            {
                                return;
                            }

                            if (touched)
                            {
                                buf[0] ^= 0x5A;
                                buf[size - 1] ^= 0xA5;
                            }

                            cqIn.Write(buf);
                        }

                        cqOut.WaitToRead();
                    }
                }
            default:
                {
                    BlockingCollection<byte[]> blkOut = pipeOut.BlockingCol;
                    BlockingCollection<byte[]> blkIn = pipeIn.BlockingCol;
                    while (true)
                    {
                        byte[] buf = blkOut.Take();
                        if (buf.Length == 0)
                        {
                            return;
                        }

                        if (touched)
                        {
                            buf[0] ^= 0x5A;
                            buf[size - 1] ^= 0xA5;
                        }

                        blkIn.Add(buf);
                    }
                }
        }
    }

    private static async Task<bool> RunBlowupChecksAsync()
    {
        string[] patterns = ["P1", "P2", "P3", "P4", "P5"];
        (int Size, int Ops)[] cases =
        [
            (65536, 10_000),
            (2097152, 512),
        ];

        bool allOk = true;
        foreach (string pat in patterns)
        {
            bool p5 = string.Equals(pat, "P5", StringComparison.Ordinal);
            bool twoPipes = !string.Equals(pat, "P1", StringComparison.Ordinal);
            foreach ((int size, int ops) in cases)
            {
                BlockingFullGc();
                long baseNat = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
                long steadyNat;
                using (P1CellPipelines pipeA = new(singleWriter: true, singleReader: !p5))
                using (P1CellPipelines? pipeB = twoPipes ? new P1CellPipelines(singleWriter: !p5, singleReader: true) : null)
                {
                    _ = await DispatchPipelineAsync(pat, pipeA, pipeB, P1Arm.Nam, layout: 0, size, touched: true, ops).ConfigureAwait(false);
                    steadyNat = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNat);
                }

                long postDisposeNat = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNat);
                int maxInFlightSlots = twoPipes ? (P1Capacity * 2) : P1Capacity;
                double maxInFlightMiB = ((double)maxInFlightSlots * size) / (1024.0 * 1024.0);
                double logicalMiB = ((double)(string.Equals(pat, "P2", StringComparison.Ordinal) ? 2L * ops : ops) * size) / (1024.0 * 1024.0);
                double endCachedMiB = steadyNat / (1024.0 * 1024.0);
                double blowup = endCachedMiB / Math.Max(0.01, maxInFlightMiB);
                bool ok = blowup <= 3.00 && postDisposeNat == 0;
                if (!ok)
                {
                    allOk = false;
                }

                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"BLOWUP|Pat={pat}|Size={size}|Ops={ops}|Pass={ok}|LogicalTrafficMiB={logicalMiB:F1}|MaxInFlightMiB={maxInFlightMiB:F2}|EndCachedMiB={endCachedMiB:F2}|HoardBlowup={blowup:F2}x|PostDisposeDeltaB={postDisposeNat}"));
            }
        }

        return allOk;
    }

    private static void DispatchP1Producer(P1CellPipelines pipes, P1Arm arm, int layout, int size, bool touched, int ops)
    {
        switch (layout)
        {
            case 0: RunP1Producer<L0>(pipes, arm, size, touched, ops); break;
            case 1: RunP1Producer<L1>(pipes, arm, size, touched, ops); break;
            case 2: RunP1Producer<L2>(pipes, arm, size, touched, ops); break;
            default: RunP1Producer<L3>(pipes, arm, size, touched, ops); break;
        }
    }

    private static void DispatchP1Consumer(P1CellPipelines pipes, P1Arm arm, int layout, int size, bool touched, int ops)
    {
        switch (layout)
        {
            case 0: RunP1Consumer<L0>(pipes, arm, size, touched, ops); break;
            case 1: RunP1Consumer<L1>(pipes, arm, size, touched, ops); break;
            case 2: RunP1Consumer<L2>(pipes, arm, size, touched, ops); break;
            default: RunP1Consumer<L3>(pipes, arm, size, touched, ops); break;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP1Producer<TPad>(P1CellPipelines pipes, P1Arm arm, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int p = TPad.Pad(size);
        long sum = 0;
        switch (arm)
        {
            case P1Arm.Nam:
                {
                    NativeChannel<byte> ch = pipes.NamChannel;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            NativeChannelLease<byte> lease = ch.Rent(size, (byte)((i + p) & 0x7F));
                            ch.Write(ref lease);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            NativeChannelLease<byte> lease = ch.RentUninitialized(size);
                            sum += lease.Length;
                            ch.Write(ref lease);
                        }
                    }

                    break;
                }
            case P1Arm.CqArrayPool:
                {
                    BoundedConcQueue64 cq = pipes.ConcQueue;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                            buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            cq.Write(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                            sum += buf.Length;
                            cq.Write(buf);
                        }
                    }

                    break;
                }
            case P1Arm.CqNewArray:
                {
                    BoundedConcQueue64 cq = pipes.ConcQueue;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            buf.AsSpan().Fill((byte)((i + p) & 0x7F));
                            cq.Write(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            sum += buf.Length;
                            cq.Write(buf);
                        }
                    }

                    break;
                }
            case P1Arm.BlkArrayPool:
                {
                    BlockingCollection<byte[]> blk = pipes.BlockingCol;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                            buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            blk.Add(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(size);
                            sum += buf.Length;
                            blk.Add(buf);
                        }
                    }

                    break;
                }
            case P1Arm.BlkNewArray:
                {
                    BlockingCollection<byte[]> blk = pipes.BlockingCol;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            buf.AsSpan().Fill((byte)((i + p) & 0x7F));
                            blk.Add(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            sum += buf.Length;
                            blk.Add(buf);
                        }
                    }

                    break;
                }
        }

        Interlocked.Add(ref s_sink, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunP1Consumer<TPad>(P1CellPipelines pipes, P1Arm arm, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(size);
        int received = 0;
        switch (arm)
        {
            case P1Arm.Nam:
                {
                    NativeChannel<byte> ch = pipes.NamChannel;
                    if (touched)
                    {
                        while (received < ops)
                        {
                            while (received < ops && ch.TryRead(out NativeChannelLease<byte> lease))
                            {
                                sum += ChecksumAllBytes(lease.AsSpan());
                                lease.Dispose();
                                received++;
                            }

                            if (received < ops)
                            {
                                _ = ch.WaitToRead();
                            }
                        }
                    }
                    else
                    {
                        while (received < ops)
                        {
                            while (received < ops && ch.TryRead(out NativeChannelLease<byte> lease))
                            {
                                sum += lease.Length;
                                lease.Dispose();
                                received++;
                            }

                            if (received < ops)
                            {
                                _ = ch.WaitToRead();
                            }
                        }
                    }

                    break;
                }
            case P1Arm.CqArrayPool:
                {
                    BoundedConcQueue64 cq = pipes.ConcQueue;
                    if (touched)
                    {
                        while (received < ops)
                        {
                            while (received < ops && cq.TryRead(out byte[]? buf))
                            {
                                sum += ChecksumAllBytes(buf.AsSpan(0, size));
                                ArrayPool<byte>.Shared.Return(buf);
                                received++;
                            }

                            if (received < ops)
                            {
                                cq.WaitToRead();
                            }
                        }
                    }
                    else
                    {
                        while (received < ops)
                        {
                            while (received < ops && cq.TryRead(out byte[]? buf))
                            {
                                sum += size;
                                ArrayPool<byte>.Shared.Return(buf);
                                received++;
                            }

                            if (received < ops)
                            {
                                cq.WaitToRead();
                            }
                        }
                    }

                    break;
                }
            case P1Arm.CqNewArray:
                {
                    BoundedConcQueue64 cq = pipes.ConcQueue;
                    if (touched)
                    {
                        while (received < ops)
                        {
                            while (received < ops && cq.TryRead(out byte[]? buf))
                            {
                                sum += ChecksumAllBytes(buf.AsSpan(0, size));
                                received++;
                            }

                            if (received < ops)
                            {
                                cq.WaitToRead();
                            }
                        }
                    }
                    else
                    {
                        while (received < ops)
                        {
                            while (received < ops && cq.TryRead(out byte[]? buf))
                            {
                                sum += buf.Length;
                                received++;
                            }

                            if (received < ops)
                            {
                                cq.WaitToRead();
                            }
                        }
                    }

                    break;
                }
            case P1Arm.BlkArrayPool:
                {
                    BlockingCollection<byte[]> blk = pipes.BlockingCol;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = blk.Take();
                            sum += ChecksumAllBytes(buf.AsSpan(0, size));
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = blk.Take();
                            sum += size;
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }

                    break;
                }
            case P1Arm.BlkNewArray:
                {
                    BlockingCollection<byte[]> blk = pipes.BlockingCol;
                    if (touched)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = blk.Take();
                            sum += ChecksumAllBytes(buf.AsSpan(0, size));
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = blk.Take();
                            sum += buf.Length;
                        }
                    }

                    break;
                }
        }

        Interlocked.Add(ref s_sink, sum);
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

        string p6Runner = touched
            ? "TransferMatrixBenchmark:RunP6WorkerTouched"
            : "TransferMatrixBenchmark:RunP6WorkerUntouched";
        JitWindowMark jitMark = JitTierRecord.MarkPreTimed(
            p6Runner,
            "SharedArrayPool`1[byte]:Rent(",
            "SharedArrayPool`1[byte]:Return(");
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
        (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);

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
        bool pass = medWallRatio < 1.000 && medCpuRatio < 1.000;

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
        BlockingFullGc();
        long heapB = GC.GetTotalMemory(forceFullCollection: false);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"CELL|Pat={pattern}|T={threads}|Size={size}|Touch={(touched ? 1 : 0)}|Pass={pass}"
            + $"|WallRatio={medWallRatio:F4}|CpuRatio={medCpuRatio:F4}"
            + $"|NamWall={namMedWall:F1}(min={namMinWall:F1},iqr={namWallIqr:F1})|ApWall={apMedWall:F1}|NaWall={naMedWall:F1}(best={bestWallBaseName})"
            + $"|NamCpu={namMedCpu:F1}(min={namMinCpu:F1},iqr={namCpuIqr:F1})|ApCpu={apMedCpu:F1}|NaCpu={naMedCpu:F1}(best={bestCpuBaseName})"
            + $"|Warm={warmPrev:F1}->{warmLast:F1}|ManagedB={medManagedB:F2}|NatAlloc={medNatAlloc:F4}|SteadyNatB={steadyNatB}|HeapB={heapB}|PeakRssKiB={maxRssKiB}|Jit={JitTierRecord.SettingTag}|JitProof={jitProof}|Load=\"{loadStart}->{loadEnd}\""));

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
