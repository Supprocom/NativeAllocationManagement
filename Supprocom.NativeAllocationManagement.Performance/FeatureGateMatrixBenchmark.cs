#pragma warning disable CA1031, CA1303, CA1812, CA2000, CA5394, HLQ004, HLQ005, HLQ012, HLQ013 // Measurement harness.
using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static unsafe class FeatureGateMatrixBenchmark
{
    private const int LayoutCount = 8;
    private const int DefaultSamples = 9;
    private static volatile int s_seed = 23;
    private static long s_sink;

    private interface ILayoutPad
    {
        static abstract int Pad(int x);
    }

    private readonly struct L0 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x; }
    private readonly struct L1 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x ^ 0x5A; }
    private readonly struct L2 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => (int)BitOperations.RotateLeft((uint)x, 3) ^ 3; }
    private readonly struct L3 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 3) ^ (x >> 2)) + 7; }
    private readonly struct L4 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 5 + 11) ^ (x >> 3)) + (x & 15); }
    private readonly struct L5 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 7 + 13) ^ (x >> 4)) + ((x << 1) & 31) ^ 0x33; }
    private readonly struct L6 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 9 + 17) ^ (x >> 5)) + ((x << 2) & 63) ^ (x * 11); }
    private readonly struct L7 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 13 + 23) ^ (x >> 6)) + ((x << 3) & 127) ^ (x * 15 + 5); }

    [StructLayout(LayoutKind.Sequential)]
    private struct GateTick
    {
        public long Time;
        public double Price;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct LayoutFields(
        NativeLayoutField<byte> Bytes,
        NativeLayoutField<int> Integers,
        NativeLayoutField<long> Longs);

    private readonly struct WorkspaceFillSumProcessor : INativeSpanProcessor<int, int, long>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long Invoke(Span<int> span, scoped in int state)
        {
            span.Fill(state);
            return span[0] + span[span.Length - 1];
        }
    }

    private static readonly NativeLeaseInitializer<int> PreparedFillOne = static writer => writer.Fill(1);
    private static readonly NativeLeasePairAction<int, int> PairSumAction = static (a, b) =>
    {
        Span<int> sa = a.AsSpan();
        Span<int> sb = b.AsSpan();
        sb[0] = sa[0] + 1;
    };

    private static readonly NativeLeaseSourceQuadSpanInitializer<int, int, int, int, int> QuadInit =
        static (src, a, b, c, d) =>
        {
            int v = src.AsSpan()[0];
            a.Fill(v);
            b.Fill(v + 1);
            c.Fill(v + 2);
            d.Fill(v + 3);
        };

    private static readonly NativeLayoutInitializer<LayoutFields> LayoutInit = static (writer, f) =>
    {
        writer.Region(f.Bytes).Fill(3);
        writer.Region(f.Integers).Fill(7);
        writer.Region(f.Longs).Fill(11);
    };

    private static readonly NativeLayoutFunc<LayoutFields, long> LayoutRead = static (view, f) =>
    {
        Span<byte> b = view.Region(f.Bytes);
        Span<int> i = view.Region(f.Integers);
        Span<long> l = view.Region(f.Longs);
        return b[0] + i[0] + l[0] + l[l.Length - 1];
    };

    private static readonly string[] Symbols = ["AAPL", "MSFT", "NVDA", "GOOG", "AMZN", "META", "TSLA", "AVGO"];
    private static readonly byte[][] SymbolUtf8 = Symbols.Select(static s => Encoding.UTF8.GetBytes(s)).ToArray();

    private sealed class ManagedCustomer
    {
        public long Id;
        public int Tier;
        public int RegionCode;
        public string Code = string.Empty;
    }

    private sealed class ManagedOrder
    {
        public long Id;
        public double Price;
        public ManagedCustomer? Owner;
        public string Symbol = string.Empty;
    }

    private sealed class ManagedFill
    {
        public long Id;
        public int Quantity;
        public int Flags;
        public double Price;
        public ManagedOrder? Order;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utf8ManagedRow
    {
        public int SymbolId;
        public int VenueId;
        public int TagId;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utf8NativeRow
    {
        public NativeUtf8Id SymbolId;
        public NativeUtf8Id VenueId;
        public NativeUtf8Id TagId;
        public long Value;
    }

    internal static int Run(string[] args)
    {
        string suite = "all";
        int samples = DefaultSamples;
        int? filterThreads = null;
        long? filterSize = null;
        string? tempDir = null;

        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--suite", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                suite = args[++i];
            }
            else if (string.Equals(args[i], "--samples", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                samples = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--threads", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                filterThreads = int.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--size", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                filterSize = long.Parse(args[++i], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--dir", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                tempDir = args[++i];
            }
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"# Per-Feature Rotated Gate Matrix UTC={DateTimeOffset.UtcNow:O} Suite={suite} Samples={samples} Layouts={LayoutCount} Processors={Environment.ProcessorCount} ServerGC={System.Runtime.GCSettings.IsServerGC} Jit={JitTierRecord.SettingTag} Load=\"{ReadLoadAvg()}\""));

        int passed = 0;
        int total = 0;

        void Accumulate((int Passed, int Total) r)
        {
            passed += r.Passed;
            total += r.Total;
        }

        bool RunSuite(string name) =>
            string.Equals(suite, "all", StringComparison.OrdinalIgnoreCase)
            || string.Equals(suite, name, StringComparison.OrdinalIgnoreCase);

        if (RunSuite("budgeted-pool"))
        {
            Accumulate(RunMicroSuite("BudgetedPool_Uninit", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("BudgetedPool_Filled", samples, filterThreads, filterSize));
        }

        if (RunSuite("prepared-pool"))
        {
            Accumulate(RunMicroSuite("PreparedPool_Filled", samples, filterThreads, filterSize));
        }

        if (RunSuite("region"))
        {
            Accumulate(RunMicroSuite("Region_Batch16_Uninit", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Region_Batch16_Filled", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Region_Mixed4_Uninit", samples, filterThreads, filterSize));
        }

        if (RunSuite("arena"))
        {
            Accumulate(RunMicroSuite("Arena_Reset_Uninit", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Arena_Reset_Filled", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Arena_Scoped_Uninit", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Arena_Prepared_Init", samples, filterThreads, filterSize));
        }

        if (RunSuite("lease-ops"))
        {
            Accumulate(RunMicroSuite("LeaseOps_InitScoped4", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("LeaseOps_Access2", samples, filterThreads, filterSize));
        }

        if (RunSuite("workspace"))
        {
            Accumulate(RunMicroSuite("Workspace_Held", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Workspace_Batch64", samples, filterThreads, filterSize));
        }

        if (RunSuite("layout"))
        {
            Accumulate(RunMicroSuite("Layout_Lifecycle", samples, filterThreads, filterSize));
            Accumulate(RunMicroSuite("Layout_MultiRead16", samples, filterThreads, filterSize));
        }

        if (RunSuite("mapped-files"))
        {
            string dir = tempDir ?? Path.Combine(Path.GetTempPath(), "nam-feature-gates");
            Accumulate(RunMappedFilesSuite(dir, samples, filterThreads, filterSize));
        }

        if (RunSuite("native-objects"))
        {
            Accumulate(RunNativeObjectsSuite(samples, filterThreads, filterSize));
            Accumulate(RunNativeListSuite(samples, filterThreads, filterSize));
        }

        if (RunSuite("utf8-table"))
        {
            Accumulate(RunUtf8TableSuite(samples, filterThreads, filterSize));
        }

        if (RunSuite("native-map"))
        {
            Accumulate(RunNativeMapSuite(samples, filterThreads, filterSize));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FEATURE_GATE_SUMMARY|Suite={suite}|Passed={passed}/{total}|Jit={JitTierRecord.SettingTag}|EndLoad=\"{ReadLoadAvg()}\"|Sink={Volatile.Read(ref s_sink)}"));

        return passed == total ? 0 : 1;
    }

    private static (int Passed, int Total) RunMicroSuite(
        string feature,
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        int[] threadCounts = [1, 2, 4];
        int[] byteSizes = feature is "Layout_Lifecycle" or "Layout_MultiRead16"
            ? [256, 4096, 65536]
            : feature.StartsWith("Workspace_", StringComparison.Ordinal)
                ? [4096, 65536, 262144]
                : [64, 4096, 65536];

        string[] armNames = GetMicroArms(feature);
        int armCount = armNames.Length;

        int passed = 0;
        int total = 0;

        foreach (int threads in threadCounts)
        {
            if (filterThreads.HasValue && filterThreads.Value != threads)
            {
                continue;
            }

            using MicroWorkerPool pool = new(threads);
            foreach (int bytes in byteSizes)
            {
                if (filterSize.HasValue && filterSize.Value != bytes)
                {
                    continue;
                }

                pool.BeginCell(feature, bytes);
                try
                {
                    int ops = ChooseMicroOps(feature, bytes);
                    int warmOps = Math.Max(32, Math.Min(ops, 1024));

                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                    // Two-window TieredPGO warmup with >= 36 invocations per window across all 8 layouts.
                    WarmMicro(pool, feature, armCount, bytes, Math.Max(8, warmOps / 4), passes: 36);
                    SleepIfTiered(60);
                    WarmMicro(pool, feature, armCount, bytes, warmOps, passes: 36);
                    SleepIfTiered(80);

                    int settleOps = Math.Max(32, Math.Min(ops, 2048));
                    double warmPrev = MeasureMicroMeanWall(pool, feature, arm: 0, bytes, settleOps);
                    double warmLast = MeasureMicroMeanWall(pool, feature, arm: 0, bytes, settleOps);

                    double[] wallMeans = new double[armCount * samples];
                    double[] cpuMeans = new double[armCount * samples];
                    long namAllocBytes = 0;
                    JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns(feature));
                    string loadStart = ReadLoadAvg();

                    for (int s = 0; s < samples; s++)
                    {
                        double[] wAcc = new double[armCount];
                        double[] cAcc = new double[armCount];
                        for (int layout = 0; layout < LayoutCount; layout++)
                        {
                            int rot = (s + layout) % armCount;
                            for (int k = 0; k < armCount; k++)
                            {
                                int arm = (rot + k) % armCount;
                                (double wNs, double cNs, long allocB) = pool.Measure(feature, arm, layout, bytes, ops);
                                wAcc[arm] += wNs;
                                cAcc[arm] += cNs;
                                if (arm == 0)
                                {
                                    namAllocBytes += allocB;
                                }
                            }
                        }

                        for (int arm = 0; arm < armCount; arm++)
                        {
                            wallMeans[(arm * samples) + s] = wAcc[arm] / LayoutCount;
                            cpuMeans[(arm * samples) + s] = cAcc[arm] / LayoutCount;
                        }
                    }

                    string loadEnd = ReadLoadAvg();
                    (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                    total++;
                    if (EvaluateBestBaselineAndPrint(
                        feature,
                        threads,
                        bytes,
                        armNames,
                        wallMeans,
                        cpuMeans,
                        samples,
                        warmPrev,
                        warmLast,
                        namAllocBytes,
                        loadStart,
                        loadEnd,
                        jitProof))
                    {
                        passed++;
                    }
                }
                finally
                {
                    pool.EndCell();
                }
            }
        }

        return (passed, total);
    }

    private static string[] GetMicroArms(string feature) => feature switch
    {
        "BudgetedPool_Uninit" => ["NAM_BudgetedPool", "ArrayPool.Shared", "NewArray"],
        "BudgetedPool_Filled" => ["NAM_BudgetedPool", "ArrayPool.Shared", "NewArray"],
        "PreparedPool_Filled" => ["NAM_PreparedPool", "ArrayPool.Shared", "ArrayPool.Create"],
        "Region_Batch16_Uninit" => ["NAM_Region16", "ArrayPool.Shared16", "NewArray16"],
        "Region_Batch16_Filled" => ["NAM_Region16", "ArrayPool.Shared16", "NewArray16"],
        "Region_Mixed4_Uninit" => ["NAM_RegionMixed4", "ArrayPool.Shared4", "NewArray4"],
        "Arena_Reset_Uninit" => ["NAM_ArenaReset16", "ArrayPool.Shared16", "NewArray16"],
        "Arena_Reset_Filled" => ["NAM_ArenaReset16", "ArrayPool.Shared16", "NewArray16"],
        "Arena_Scoped_Uninit" => ["NAM_ArenaScoped16", "ArrayPool.Shared16", "NewArray16"],
        "Arena_Prepared_Init" => ["NAM_ArenaPrepared16", "ArrayPool.Shared16"],
        "LeaseOps_InitScoped4" => ["NAM_InitScoped4", "ArrayPool.Shared4"],
        "LeaseOps_Access2" => ["NAM_LeaseOpsAccess2", "ArrayPool.Shared2"],
        "Workspace_Held" => ["NAM_WorkspaceHeld", "ArrayPool.Shared", "HeldManagedArray"],
        "Workspace_Batch64" => ["NAM_WorkspaceBatch64", "ArrayPool.Shared64", "NewArrayBatch64"],
        "Layout_Lifecycle" => ["NAM_NativeLayout", "ArrayPool.Shared", "NewArray"],
        "Layout_MultiRead16" => ["NAM_NativeLayoutRead16", "ArrayPool.Shared", "NewArray"],
        _ => throw new ArgumentOutOfRangeException(nameof(feature), feature, "Unknown micro feature."),
    };

    private static int ChooseMicroOps(string feature, int bytes)
    {
        if (string.Equals(feature, "Workspace_Batch64", StringComparison.Ordinal))
        {
            return bytes <= 4096 ? 512 : bytes <= 65536 ? 48 : 16;
        }

        bool batch16 = feature.Contains("16", StringComparison.Ordinal)
            || feature.StartsWith("Arena_", StringComparison.Ordinal);
        bool heavy = feature is "Layout_Lifecycle" or "Layout_MultiRead16";
        if (heavy)
        {
            return bytes <= 256 ? 8_000 : bytes <= 4096 ? 4_000 : 512;
        }

        if (batch16)
        {
            return bytes <= 64 ? 12_000 : bytes <= 4096 ? 1_500 : 256;
        }

        if (string.Equals(feature, "Region_Mixed4_Uninit", StringComparison.Ordinal))
        {
            return bytes <= 64 ? 40_000 : bytes <= 4096 ? 12_000 : 2_048;
        }

        if (feature.Contains("Filled", StringComparison.Ordinal)
            || feature.Contains("Workspace_Held", StringComparison.Ordinal)
            || feature.Contains("InitScoped4", StringComparison.Ordinal))
        {
            return bytes <= 64 ? 120_000 : bytes <= 4096 ? 16_000 : bytes <= 65536 ? 1_536 : 384;
        }

        return bytes <= 64 ? 200_000 : bytes <= 4096 ? 100_000 : 40_000;
    }

    private static void WarmMicro(MicroWorkerPool pool, string feature, int armCount, int bytes, int ops, int passes)
    {
        for (int p = 0; p < passes; p++)
        {
            for (int layout = 0; layout < LayoutCount; layout++)
            {
                for (int arm = 0; arm < armCount; arm++)
                {
                    _ = pool.Measure(feature, arm, layout, bytes, ops);
                }
            }
        }
    }

    private static double MeasureMicroMeanWall(MicroWorkerPool pool, string feature, int arm, int bytes, int ops)
    {
        double sum = 0;
        for (int layout = 0; layout < LayoutCount; layout++)
        {
            sum += pool.Measure(feature, arm, layout, bytes, ops).WallNs;
        }

        return sum / LayoutCount;
    }

    private static void SleepIfTiered(int ms)
    {
        if (JitTierRecord.IsTieredEnabled)
        {
            Thread.Sleep(ms);
        }
    }

    private static string[] GetRequiredJitPatterns(string feature)
    {
        if (feature.StartsWith("MappedFile_", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:RunMappedArm"];
        }

        if (string.Equals(feature, "NativeObjects_GraphLifecycle", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:RunNativeObjectsArm"];
        }

        if (string.Equals(feature, "NativeList_GrowAndRead", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:RunNativeListArm"];
        }

        if (string.Equals(feature, "NativeUtf8Table_CsvParse", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:RunUtf8Arm"];
        }

        if (string.Equals(feature, "NativeMap_MutableLifecycle", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:RunMapMutableArm"];
        }

        if (string.Equals(feature, "NativeMap_Lookup", StringComparison.Ordinal))
        {
            return ["FeatureGateMatrixBenchmark:ProbeLookupSingle"];
        }

        return ["FeatureGateMatrixBenchmark:RunMicroBody", "SharedArrayPool`1"];
    }

    private static bool EvaluateBestBaselineAndPrint(
        string feature,
        int threads,
        long sizeBytes,
        string[] armNames,
        double[] wallMeans,
        double[] cpuMeans,
        int samples,
        double warmPrev,
        double warmLast,
        long namManagedBytes,
        string loadStart,
        string loadEnd,
        string jitProof)
    {
        // Pick the fastest safe C# baseline (lowest median Wall, and separately check against lowest median CPU).
        int bestWallIdx = 1;
        double bestWallMed = double.MaxValue;
        int bestCpuIdx = 1;
        double bestCpuMed = double.MaxValue;

        for (int b = 1; b < armNames.Length; b++)
        {
            double[] bw = SliceSamples(wallMeans, b, samples);
            double[] bc = SliceSamples(cpuMeans, b, samples);
            double mw = Median(bw);
            double mc = Median(bc);
            if (mw < bestWallMed)
            {
                bestWallMed = mw;
                bestWallIdx = b;
            }

            if (mc < bestCpuMed)
            {
                bestCpuMed = mc;
                bestCpuIdx = b;
            }
        }

        double[] namWall = SliceSamples(wallMeans, 0, samples);
        double[] baseWall = SliceSamples(wallMeans, bestWallIdx, samples);
        double[] namCpu = SliceSamples(cpuMeans, 0, samples);
        double[] baseCpu = SliceSamples(cpuMeans, bestCpuIdx, samples);

        double[] wallMargin = new double[samples];
        double[] wallRatio = new double[samples];
        double[] cpuMargin = new double[samples];
        double[] cpuRatio = new double[samples];

        for (int s = 0; s < samples; s++)
        {
            wallMargin[s] = baseWall[s] - namWall[s];
            wallRatio[s] = namWall[s] / baseWall[s];
            cpuMargin[s] = baseCpu[s] - namCpu[s];
            cpuRatio[s] = namCpu[s] / baseCpu[s];
        }

        double wallMedMargin = Median(wallMargin);
        double wallMinMargin = wallMargin.Min();
        double wallNamIqr = Iqr(namWall);
        double wallMarIqr = Iqr(wallMargin);
        bool wallPass = wallMinMargin > 0 && wallMedMargin > 2.0 * wallNamIqr;

        double cpuMedMargin = Median(cpuMargin);
        double cpuMinMargin = cpuMargin.Min();
        double cpuNamIqr = Iqr(namCpu);
        double cpuMarIqr = Iqr(cpuMargin);
        bool cpuPass = cpuMinMargin > 0 && cpuMedMargin > 2.0 * cpuNamIqr;

        bool pass = wallPass && cpuPass;
        string bestBaseLabel = bestWallIdx == bestCpuIdx
            ? armNames[bestWallIdx]
            : $"{armNames[bestWallIdx]}/{armNames[bestCpuIdx]}";

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FGATE|Feat={feature}|T={threads}|Size={sizeBytes}|Nam={armNames[0]}|BestBase={bestBaseLabel}|Pass={pass}(W={wallPass},C={cpuPass})"
            + $"|WallRatio={Median(wallRatio):F4}|NamWall={Median(namWall):F3}(min={namWall.Min():F3},iqr={wallNamIqr:F3})|BaseWall={Median(baseWall):F3}(min={baseWall.Min():F3})"
            + $"|WallMedMar={wallMedMargin:F3}(min={wallMinMargin:F3},marIqr={wallMarIqr:F3})"
            + $"|CpuRatio={Median(cpuRatio):F4}|NamCpu={Median(namCpu):F3}(min={namCpu.Min():F3},iqr={cpuNamIqr:F3})|BaseCpu={Median(baseCpu):F3}(min={baseCpu.Min():F3})"
            + $"|CpuMedMar={cpuMedMargin:F3}(min={cpuMinMargin:F3},marIqr={cpuMarIqr:F3})"
            + $"|Warm={warmPrev:F3}->{warmLast:F3}|ManagedB={namManagedBytes}|Jit={JitTierRecord.SettingTag}|JitProof={jitProof}|Load=\"{loadStart}->{loadEnd}\""));

        return pass;
    }

    private static double[] SliceSamples(double[] flat, int arm, int samples)
    {
        double[] res = new double[samples];
        Array.Copy(flat, arm * samples, res, 0, samples);
        return res;
    }

    [NativeThreadConfined]
    private sealed class MicroWorkerPool : IDisposable
    {
        private enum PoolCmd { InitCell, RunStep, EndCell, Stop }

        private readonly int _threads;
        private readonly Thread[] _workers;
        private readonly Barrier? _startBarrier;
        private readonly Barrier? _endBarrier;
        private volatile PoolCmd _cmd;
        private string _feature = string.Empty;
        private int _arm;
        private int _layout;
        private int _bytes;
        private int _ops;
        private readonly NativeMemoryBudget _sharedBudget = new(1L << 32);
        private WorkerResources? _callerRes;

        internal MicroWorkerPool(int threads)
        {
            _threads = threads;
            if (threads <= 1)
            {
                _workers = [];
                return;
            }

            _startBarrier = new Barrier(threads);
            _endBarrier = new Barrier(threads);
            _workers = new Thread[threads - 1];
            for (int i = 0; i < _workers.Length; i++)
            {
                Thread t = new(WorkerLoop)
                {
                    IsBackground = true,
                    Name = $"nam-fgate-{i + 1}",
                };
                _workers[i] = t;
                t.Start();
            }
        }

        internal void BeginCell(string feature, int bytes)
        {
            _feature = feature;
            _bytes = bytes;
            _callerRes = new WorkerResources(feature, bytes, _sharedBudget);
            if (_threads > 1)
            {
                _cmd = PoolCmd.InitCell;
                _startBarrier!.SignalAndWait();
                _endBarrier!.SignalAndWait();
            }
        }

        internal void EndCell()
        {
            _callerRes?.Dispose();
            _callerRes = null;
            if (_threads > 1)
            {
                _cmd = PoolCmd.EndCell;
                _startBarrier!.SignalAndWait();
                _endBarrier!.SignalAndWait();
            }
        }

        internal (double WallNs, double CpuNs, long AllocBytes) Measure(string feature, int arm, int layout, int bytes, int ops)
        {
            long unitsPerOp = UnitsPerOp(feature);
            long totalOps = (long)ops * unitsPerOp * _threads;

            if (_threads == 1)
            {
                WorkerResources local = _callerRes!;
                TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
                long gc0 = GC.GetTotalAllocatedBytes(precise: true);
                long t0 = Stopwatch.GetTimestamp();

                long s = DispatchMicroLayout(feature, arm, layout, bytes, ops, local);
                Interlocked.Add(ref s_sink, s);

                double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
                long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
                double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
                return (wallNs, cpuNs, allocB);
            }

            _feature = feature;
            _arm = arm;
            _layout = layout;
            _bytes = bytes;
            _ops = ops;
            _cmd = PoolCmd.RunStep;

            WorkerResources callerRes = _callerRes!;
            TimeSpan mCpu0 = Environment.CpuUsage.TotalTime;
            long mGc0 = GC.GetTotalAllocatedBytes(precise: true);
            long mT0 = Stopwatch.GetTimestamp();

            _startBarrier!.SignalAndWait();
            long callerSum = DispatchMicroLayout(feature, arm, layout, bytes, ops, callerRes);
            Interlocked.Add(ref s_sink, callerSum);
            _endBarrier!.SignalAndWait();

            double mWallNs = Stopwatch.GetElapsedTime(mT0).TotalNanoseconds / totalOps;
            long mAllocB = GC.GetTotalAllocatedBytes(precise: true) - mGc0;
            double mCpuNs = (Environment.CpuUsage.TotalTime - mCpu0).TotalNanoseconds / totalOps;
            return (mWallNs, mCpuNs, mAllocB);
        }

        private void WorkerLoop()
        {
            WorkerResources? workerRes = null;
            try
            {
                while (true)
                {
                    _startBarrier!.SignalAndWait();
                    PoolCmd cmd = _cmd;
                    if (cmd == PoolCmd.Stop)
                    {
                        return;
                    }

                    if (cmd == PoolCmd.InitCell)
                    {
                        workerRes = new WorkerResources(_feature, _bytes, _sharedBudget);
                    }
                    else if (cmd == PoolCmd.EndCell)
                    {
                        workerRes?.Dispose();
                        workerRes = null;
                    }
                    else
                    {
                        long s = DispatchMicroLayout(_feature, _arm, _layout, _bytes, _ops, workerRes!);
                        Interlocked.Add(ref s_sink, s);
                    }

                    _endBarrier!.SignalAndWait();
                }
            }
            finally
            {
                workerRes?.Dispose();
            }
        }

        public void Dispose()
        {
            _callerRes?.Dispose();
            _callerRes = null;
            if (_workers.Length == 0)
            {
                return;
            }

            _cmd = PoolCmd.Stop;
            _startBarrier!.SignalAndWait();
            foreach (Thread t in _workers)
            {
                t.Join();
            }

            _startBarrier.Dispose();
            _endBarrier!.Dispose();
        }
    }

    private static long UnitsPerOp(string feature) =>
        string.Equals(feature, "Workspace_Batch64", StringComparison.Ordinal) ? 64L :
        (feature.Contains("16", StringComparison.Ordinal) || feature.StartsWith("Arena_", StringComparison.Ordinal)) ? 16L :
        string.Equals(feature, "Region_Mixed4_Uninit", StringComparison.Ordinal) ? 4L :
        1L;

    [NativeThreadConfined]
    private sealed class WorkerResources : IDisposable
    {
        internal readonly NativeMemoryBudget SharedBudget;
        internal readonly NativeMemoryBudget WorkerBudget = new(1L << 32);
        internal readonly NativePool<int>? BudgetedPool;
        internal readonly NativePreparedPool<int>? PreparedPool;
        internal readonly ArrayPool<int>? CustomArrayPool;
        internal readonly NativeArena? Arena;
        internal readonly NativeArena? PreparedArena;
        internal readonly NativeWorkspace<int>? HeldWorkspace;
        internal readonly int[]? HeldArray;
        internal readonly int[][] ScratchArrays16 = new int[16][];
        internal readonly NativeLayout? Layout;
        internal readonly LayoutFields Fields;

        internal WorkerResources(string feature, int bytes, NativeMemoryBudget sharedBudget)
        {
            SharedBudget = sharedBudget;
            int len = Math.Max(1, bytes / sizeof(int));

            if (feature.StartsWith("BudgetedPool", StringComparison.Ordinal))
            {
                BudgetedPool = new NativePool<int>(sharedBudget, preLease: 0, preAllocateBytes: 0, NativeMemoryReturn.Reuse);
            }
            else if (string.Equals(feature, "PreparedPool_Filled", StringComparison.Ordinal))
            {
                PreparedPool = new NativePreparedPool<int>(new NativePoolPreparation(slotCount: 16, slotCapacity: len, slotsPerPage: 16), budget: null);
                CustomArrayPool = ArrayPool<int>.Create(maxArrayLength: len, maxArraysPerBucket: 16);
            }
            else if (feature.StartsWith("Arena_Reset", StringComparison.Ordinal) || feature.StartsWith("Arena_Scoped", StringComparison.Ordinal) || string.Equals(feature, "LeaseOps_InitScoped4", StringComparison.Ordinal))
            {
                Arena = new NativeArena(preAllocateBytes: (nuint)(bytes * 20 + 4096), NativeMemoryReturn.Reuse);
            }
            else if (string.Equals(feature, "Arena_Prepared_Init", StringComparison.Ordinal))
            {
                nuint laneBytes = (nuint)((bytes + 64) * 20 + 4096);
                PreparedArena = new NativeArena(new NativeArenaPreparation(ordinaryBytes: laneBytes, scopedBytes: 4096), sharedBudget);
            }
            else if (string.Equals(feature, "Workspace_Held", StringComparison.Ordinal))
            {
                HeldWorkspace = new NativeWorkspace<int>(preLease: len);
                HeldArray = new int[len];
            }
            else if (feature is "Layout_Lifecycle" or "Layout_MultiRead16")
            {
                int bCount = bytes / 4;
                int iCount = (bytes / 4) / sizeof(int);
                int lCount = (bytes - bCount - (iCount * sizeof(int))) / sizeof(long);
                NativeLayoutBuilder b = new(3);
                Fields = new LayoutFields(b.Add<byte>(bCount), b.Add<int>(iCount), b.Add<long>(lCount));
                Layout = b.Build();
            }
        }

        public void Dispose()
        {
            BudgetedPool?.Dispose();
            PreparedPool?.Dispose();
            Arena?.Dispose();
            PreparedArena?.Dispose();
            HeldWorkspace?.Dispose();
        }
    }

    private static long DispatchMicroLayout(string feature, int arm, int layout, int bytes, int ops, WorkerResources res) =>
        layout switch
        {
            0 => RunMicroBody<L0>(feature, arm, bytes, ops, res),
            1 => RunMicroBody<L1>(feature, arm, bytes, ops, res),
            2 => RunMicroBody<L2>(feature, arm, bytes, ops, res),
            3 => RunMicroBody<L3>(feature, arm, bytes, ops, res),
            4 => RunMicroBody<L4>(feature, arm, bytes, ops, res),
            5 => RunMicroBody<L5>(feature, arm, bytes, ops, res),
            6 => RunMicroBody<L6>(feature, arm, bytes, ops, res),
            _ => RunMicroBody<L7>(feature, arm, bytes, ops, res),
        };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunMicroBody<TPad>(string feature, int arm, int bytes, int ops, WorkerResources res)
        where TPad : struct, ILayoutPad
    {
        long sum = TPad.Pad(s_seed);
        int len = Math.Max(1, bytes / sizeof(int));

        switch (feature)
        {
            case "BudgetedPool_Uninit":
                if (arm == 0)
                {
                    NativePool<int> pool = res.BudgetedPool!;
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<int> p = pool.RentUninitialized(len);
                        sum += p.Length;
                        p.Dispose();
                    }
                }
                else if (arm == 1)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = ArrayPool<int>.Shared.Rent(len);
                        sum += a.Length;
                        ArrayPool<int>.Shared.Return(a);
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = GC.AllocateUninitializedArray<int>(len);
                        sum += a.Length;
                    }
                }

                break;

            case "BudgetedPool_Filled":
                if (arm == 0)
                {
                    NativePool<int> pool = res.BudgetedPool!;
                    for (int i = 0; i < ops; i++)
                    {
                        Pooled<int> p = pool.Rent(len, 1);
                        sum += p.AsSpan()[0];
                        p.Dispose();
                    }
                }
                else if (arm == 1)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = ArrayPool<int>.Shared.Rent(len);
                        Span<int> s = a.AsSpan(0, len);
                        s.Fill(1);
                        sum += s[0];
                        ArrayPool<int>.Shared.Return(a);
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = GC.AllocateUninitializedArray<int>(len);
                        a.AsSpan().Fill(1);
                        sum += a[0];
                    }
                }

                break;

            case "PreparedPool_Filled":
                if (arm == 0)
                {
                    NativePreparedPool<int> pool = res.PreparedPool!;
                    for (int i = 0; i < ops; i++)
                    {
                        PreparedPooled<int> p = pool.Rent(len, 1);
                        sum += p.AsSpan()[0];
                        p.Dispose();
                    }
                }
                else if (arm == 1)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = ArrayPool<int>.Shared.Rent(len);
                        Span<int> s = a.AsSpan(0, len);
                        s.Fill(1);
                        sum += s[0];
                        ArrayPool<int>.Shared.Return(a);
                    }
                }
                else
                {
                    ArrayPool<int> custom = res.CustomArrayPool!;
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = custom.Rent(len);
                        Span<int> s = a.AsSpan(0, len);
                        s.Fill(1);
                        sum += s[0];
                        custom.Return(a);
                    }
                }

                break;

            case "Region_Batch16_Uninit":
                if (arm == 0)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        using NativeRegion region = new();
                        for (int b = 0; b < 16; b++)
                        {
                            Local<int> l = region.LeaseUninitialized<int>(len);
                            Span<int> s = l.AsSpan();
                            s[0] = b;
                            sum += s[0];
                        }
                    }
                }
                else if (arm == 1)
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            a[0] = b;
                            sum += a[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = GC.AllocateUninitializedArray<int>(len);
                            a[0] = b;
                            sum += a[0];
                        }
                    }
                }

                break;

            case "Region_Batch16_Filled":
                if (arm == 0)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        using NativeRegion region = new();
                        for (int b = 0; b < 16; b++)
                        {
                            Local<int> l = region.Lease<int>(len, 1);
                            sum += l.AsSpan()[0];
                        }
                    }
                }
                else if (arm == 1)
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            Span<int> s = a.AsSpan(0, len);
                            s.Fill(1);
                            sum += s[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = GC.AllocateUninitializedArray<int>(len);
                            a.AsSpan().Fill(1);
                            sum += a[0];
                        }
                    }
                }

                break;

            case "Region_Mixed4_Uninit":
                {
                    int bLen = Math.Max(8, bytes / 4);
                    int iLen = Math.Max(2, (bytes / 4) / sizeof(int));
                    int lLen = Math.Max(1, (bytes / 4) / sizeof(long));
                    int dLen = Math.Max(1, (bytes / 4) / sizeof(double));
                    if (arm == 0)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            using NativeRegion region = new();
                            Local<byte> lb = region.LeaseUninitialized<byte>(bLen);
                            Local<int> li = region.LeaseUninitialized<int>(iLen);
                            Local<long> ll = region.LeaseUninitialized<long>(lLen);
                            Local<double> ld = region.LeaseUninitialized<double>(dLen);
                            lb.AsSpan()[0] = 1;
                            li.AsSpan()[0] = 2;
                            ll.AsSpan()[0] = 3;
                            ld.AsSpan()[0] = 4.0;
                            sum += lb.AsSpan()[0] + li.AsSpan()[0] + ll.AsSpan()[0] + (long)ld.AsSpan()[0];
                        }
                    }
                    else if (arm == 1)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] ab = ArrayPool<byte>.Shared.Rent(bLen);
                            int[] ai = ArrayPool<int>.Shared.Rent(iLen);
                            long[] al = ArrayPool<long>.Shared.Rent(lLen);
                            double[] ad = ArrayPool<double>.Shared.Rent(dLen);
                            ab[0] = 1;
                            ai[0] = 2;
                            al[0] = 3;
                            ad[0] = 4.0;
                            sum += ab[0] + ai[0] + al[0] + (long)ad[0];
                            ArrayPool<double>.Shared.Return(ad);
                            ArrayPool<long>.Shared.Return(al);
                            ArrayPool<int>.Shared.Return(ai);
                            ArrayPool<byte>.Shared.Return(ab);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] ab = GC.AllocateUninitializedArray<byte>(bLen);
                            int[] ai = GC.AllocateUninitializedArray<int>(iLen);
                            long[] al = GC.AllocateUninitializedArray<long>(lLen);
                            double[] ad = GC.AllocateUninitializedArray<double>(dLen);
                            ab[0] = 1;
                            ai[0] = 2;
                            al[0] = 3;
                            ad[0] = 4.0;
                            sum += ab[0] + ai[0] + al[0] + (long)ad[0];
                        }
                    }

                    break;
                }

            case "Arena_Reset_Uninit":
                if (arm == 0)
                {
                    NativeArena arena = res.Arena!;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            ArenaLease<int> l = arena.ScratchUninitialized<int>(len);
                            Span<int> s = l.AsSpan();
                            s[0] = b;
                            sum += s[0];
                        }

                        arena.Reset();
                    }
                }
                else if (arm == 1)
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            a[0] = b;
                            sum += a[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = GC.AllocateUninitializedArray<int>(len);
                            a[0] = b;
                            sum += a[0];
                        }
                    }
                }

                break;

            case "Arena_Reset_Filled":
                if (arm == 0)
                {
                    NativeArena arena = res.Arena!;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            ArenaLease<int> l = arena.Scratch<int>(len, 1);
                            sum += l.AsSpan()[0];
                        }

                        arena.Reset();
                    }
                }
                else if (arm == 1)
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            Span<int> s = a.AsSpan(0, len);
                            s.Fill(1);
                            sum += s[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = GC.AllocateUninitializedArray<int>(len);
                            a.AsSpan().Fill(1);
                            sum += a[0];
                        }
                    }
                }

                break;

            case "Arena_Scoped_Uninit":
                if (arm == 0)
                {
                    NativeArena arena = res.Arena!;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            ArenaLease<int> l = arena.ScratchScopedUninitialized<int>(len);
                            Span<int> s = l.AsSpan();
                            s[0] = b;
                            sum += s[0];
                        }

                        arena.RecycleScoped();
                    }
                }
                else if (arm == 1)
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            a[0] = b;
                            sum += a[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = GC.AllocateUninitializedArray<int>(len);
                            a[0] = b;
                            sum += a[0];
                        }
                    }
                }

                break;

            case "Arena_Prepared_Init":
                if (arm == 0)
                {
                    NativeArena arena = res.PreparedArena!;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            _ = arena.TryScratch<int>(len, PreparedFillOne, out ArenaLease<int> l);
                            sum += l.AsSpan()[0];
                        }

                        arena.Reset();
                    }
                }
                else
                {
                    int[][] bufs = res.ScratchArrays16;
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 16; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            bufs[b] = a;
                            Span<int> s = a.AsSpan(0, len);
                            s.Fill(1);
                            sum += s[0];
                        }

                        for (int b = 0; b < 16; b++)
                        {
                            ArrayPool<int>.Shared.Return(bufs[b]);
                        }
                    }
                }

                break;

            case "LeaseOps_InitScoped4":
                {
                    int quarter = Math.Max(1, len / 4);
                    if (arm == 0)
                    {
                        NativeArena arena = res.Arena!;
                        ArenaLease<int> src = arena.Scratch<int>(4, 1);
                        for (int i = 0; i < ops; i++)
                        {
                            NativeLeaseOperations.InitializeScoped(
                                src, arena, quarter, quarter, quarter, quarter, QuadInit,
                                out ArenaLease<int> f1, out ArenaLease<int> f2, out ArenaLease<int> f3, out ArenaLease<int> f4);
                            sum += f1.AsSpan()[0] + f2.AsSpan()[0] + f3.AsSpan()[0] + f4.AsSpan()[0];
                            arena.RecycleScoped();
                        }

                        arena.Reset();
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            int[] a1 = ArrayPool<int>.Shared.Rent(quarter);
                            int[] a2 = ArrayPool<int>.Shared.Rent(quarter);
                            int[] a3 = ArrayPool<int>.Shared.Rent(quarter);
                            int[] a4 = ArrayPool<int>.Shared.Rent(quarter);
                            a1.AsSpan(0, quarter).Fill(1);
                            a2.AsSpan(0, quarter).Fill(2);
                            a3.AsSpan(0, quarter).Fill(3);
                            a4.AsSpan(0, quarter).Fill(4);
                            sum += a1[0] + a2[0] + a3[0] + a4[0];
                            ArrayPool<int>.Shared.Return(a4);
                            ArrayPool<int>.Shared.Return(a3);
                            ArrayPool<int>.Shared.Return(a2);
                            ArrayPool<int>.Shared.Return(a1);
                        }
                    }

                    break;
                }

            case "LeaseOps_Access2":
                if (arm == 0)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        using Pooled<int> p1 = NativePool<int>.RentSharedUninitialized(len);
                        using Pooled<int> p2 = NativePool<int>.RentSharedUninitialized(len);
                        p1.AsSpan()[0] = 3;
                        NativeLeaseOperations.Access(p1, p2, PairSumAction);
                        sum += p2.AsSpan()[0];
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a1 = ArrayPool<int>.Shared.Rent(len);
                        int[] a2 = ArrayPool<int>.Shared.Rent(len);
                        a1[0] = 3;
                        a2[0] = a1[0] + 1;
                        sum += a2[0];
                        ArrayPool<int>.Shared.Return(a2);
                        ArrayPool<int>.Shared.Return(a1);
                    }
                }

                break;

            case "Workspace_Held":
                if (arm == 0)
                {
                    NativeWorkspace<int> ws = res.HeldWorkspace!;
                    int v = 7;
                    for (int i = 0; i < ops; i++)
                    {
                        sum += ws.Process<int, long, WorkspaceFillSumProcessor>(len, in v);
                    }
                }
                else if (arm == 1)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] a = ArrayPool<int>.Shared.Rent(len);
                        Span<int> s = a.AsSpan(0, len);
                        s.Fill(7);
                        sum += s[0] + s[s.Length - 1];
                        ArrayPool<int>.Shared.Return(a);
                    }
                }
                else
                {
                    int[] arr = res.HeldArray!;
                    for (int i = 0; i < ops; i++)
                    {
                        Span<int> s = arr.AsSpan(0, len);
                        s.Fill(7);
                        sum += s[0] + s[s.Length - 1];
                    }
                }

                break;

            case "Workspace_Batch64":
                if (arm == 0)
                {
                    int v = 7;
                    for (int i = 0; i < ops; i++)
                    {
                        using NativeWorkspace<int> ws = new(preLease: len);
                        for (int b = 0; b < 64; b++)
                        {
                            sum += ws.Process<int, long, WorkspaceFillSumProcessor>(len, in v);
                        }
                    }
                }
                else if (arm == 1)
                {
                    for (int i = 0; i < ops; i++)
                    {
                        for (int b = 0; b < 64; b++)
                        {
                            int[] a = ArrayPool<int>.Shared.Rent(len);
                            Span<int> s = a.AsSpan(0, len);
                            s.Fill(7);
                            sum += s[0] + s[s.Length - 1];
                            ArrayPool<int>.Shared.Return(a);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < ops; i++)
                    {
                        int[] arr = GC.AllocateUninitializedArray<int>(len);
                        for (int b = 0; b < 64; b++)
                        {
                            Span<int> s = arr.AsSpan(0, len);
                            s.Fill(7);
                            sum += s[0] + s[s.Length - 1];
                        }
                    }
                }

                break;

            case "Layout_Lifecycle":
                {
                    int bCount = bytes / 4;
                    int iCount = (bytes / 4) / sizeof(int);
                    int lCount = (bytes - bCount - (iCount * sizeof(int))) / sizeof(long);
                    int payloadBytes = bCount + (iCount * sizeof(int)) + (lCount * sizeof(long));
                    if (arm == 0)
                    {
                        NativeLayout layout = res.Layout!;
                        LayoutFields fields = res.Fields;
                        NativeMemoryBudget budget = res.WorkerBudget;
                        for (int i = 0; i < ops; i++)
                        {
                            _ = layout.TryReserve(budget, out NativeLayoutReservation? perm, out _);
                            using NativeLayoutOwner owner = NativeLayoutReservation.Activate(ref perm, fields, LayoutInit);
                            sum += owner.Read(fields, LayoutRead);
                        }
                    }
                    else if (arm == 1)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(payloadBytes);
                            Span<byte> bSpan = buf.AsSpan(0, bCount);
                            Span<int> iSpan = MemoryMarshal.Cast<byte, int>(buf.AsSpan(bCount, iCount * sizeof(int)));
                            Span<long> lSpan = MemoryMarshal.Cast<byte, long>(buf.AsSpan(bCount + (iCount * sizeof(int)), lCount * sizeof(long)));
                            bSpan.Fill(3);
                            iSpan.Fill(7);
                            lSpan.Fill(11);
                            sum += bSpan[0] + iSpan[0] + lSpan[0] + lSpan[lSpan.Length - 1];
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = GC.AllocateUninitializedArray<byte>(payloadBytes);
                            Span<byte> bSpan = buf.AsSpan(0, bCount);
                            Span<int> iSpan = MemoryMarshal.Cast<byte, int>(buf.AsSpan(bCount, iCount * sizeof(int)));
                            Span<long> lSpan = MemoryMarshal.Cast<byte, long>(buf.AsSpan(bCount + (iCount * sizeof(int)), lCount * sizeof(long)));
                            bSpan.Fill(3);
                            iSpan.Fill(7);
                            lSpan.Fill(11);
                            sum += bSpan[0] + iSpan[0] + lSpan[0] + lSpan[lSpan.Length - 1];
                        }
                    }

                    break;
                }

            case "Layout_MultiRead16":
                {
                    int bCount = bytes / 4;
                    int iCount = (bytes / 4) / sizeof(int);
                    int lCount = (bytes - bCount - (iCount * sizeof(int))) / sizeof(long);
                    int payloadBytes = bCount + (iCount * sizeof(int)) + (lCount * sizeof(long));
                    if (arm == 0)
                    {
                        NativeLayout layout = res.Layout!;
                        LayoutFields fields = res.Fields;
                        NativeMemoryBudget budget = res.WorkerBudget;
                        for (int i = 0; i < ops; i++)
                        {
                            _ = layout.TryReserve(budget, out NativeLayoutReservation? perm, out _);
                            using NativeLayoutOwner owner = NativeLayoutReservation.Activate(ref perm, fields, LayoutInit);
                            for (int r = 0; r < 16; r++)
                            {
                                sum += owner.Read(fields, LayoutRead);
                            }
                        }
                    }
                    else if (arm == 1)
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = ArrayPool<byte>.Shared.Rent(payloadBytes);
                            Span<byte> bSpan = buf.AsSpan(0, bCount);
                            Span<int> iSpan = MemoryMarshal.Cast<byte, int>(buf.AsSpan(bCount, iCount * sizeof(int)));
                            Span<long> lSpan = MemoryMarshal.Cast<byte, long>(buf.AsSpan(bCount + (iCount * sizeof(int)), lCount * sizeof(long)));
                            bSpan.Fill(3);
                            iSpan.Fill(7);
                            lSpan.Fill(11);
                            for (int r = 0; r < 16; r++)
                            {
                                sum += bSpan[0] + iSpan[0] + lSpan[0] + lSpan[lSpan.Length - 1];
                            }

                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = GC.AllocateUninitializedArray<byte>(payloadBytes);
                            Span<byte> bSpan = buf.AsSpan(0, bCount);
                            Span<int> iSpan = MemoryMarshal.Cast<byte, int>(buf.AsSpan(bCount, iCount * sizeof(int)));
                            Span<long> lSpan = MemoryMarshal.Cast<byte, long>(buf.AsSpan(bCount + (iCount * sizeof(int)), lCount * sizeof(long)));
                            bSpan.Fill(3);
                            iSpan.Fill(7);
                            lSpan.Fill(11);
                            for (int r = 0; r < 16; r++)
                            {
                                sum += bSpan[0] + iSpan[0] + lSpan[0] + lSpan[lSpan.Length - 1];
                            }
                        }
                    }

                    break;
                }
        }

        return sum;
    }

    // -------------------------------------------------------------------------
    // [proposal 1] NativeMappedFile & MappedView<T>: 3 sizes x 1, 2, 4 threads
    // -------------------------------------------------------------------------
    private static (int Passed, int Total) RunMappedFilesSuite(
        string directory,
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        Directory.CreateDirectory(directory);
        long[] sizesMib = [4, 32, 256];
        int[] threadCounts = [1, 2, 4];
        int passed = 0;
        int total = 0;

        foreach (long mib in sizesMib)
        {
            long sizeBytes = mib << 20;
            if (filterSize.HasValue && filterSize.Value != sizeBytes && filterSize.Value != mib)
            {
                continue;
            }

            string path = Path.Combine(directory, $"nam-fgate-mmap-{mib}m-{Guid.NewGuid():N}.bin");
            try
            {
                WriteTickFile(path, sizeBytes);
                long tickCount = sizeBytes / sizeof(GateTick);
                int randomReads = 262_144;
                long[] indices = new long[randomReads];
                Random rng = new(12345);
                for (int i = 0; i < indices.Length; i++)
                {
                    indices[i] = rng.NextInt64(tickCount);
                }

                // Prime OS page cache.
                _ = ScanMappedSequentialNam(path, tickCount, 1);

                foreach (int threads in threadCounts)
                {
                    if (filterThreads.HasValue && filterThreads.Value != threads)
                    {
                        continue;
                    }

                    foreach (bool randomMode in new[] { false, true })
                    {
                        string feat = randomMode ? "MappedFile_Random" : "MappedFile_Sequential";
                        string[] arms = randomMode
                            ? ["NAM_MappedView", "Accessor.Read<T>", "RandomAccess.Read"]
                            : ["NAM_MappedView", "Accessor.ReadArray", "RandomAccess+ArrayPool"];

                        // Two-window TieredPGO warmup. For randomMode, map the full tickCount so all warmIdx offsets are valid.
                        long warmTicks = randomMode ? tickCount : Math.Min(tickCount, 65_536);
                        long[] warmIdx = indices[..4096];
                        for (int w = 0; w < 2; w++)
                        {
                            for (int p = 0; p < 36; p++)
                            {
                                for (int a = 0; a < arms.Length; a++)
                                {
                                    _ = RunMappedArm(path, a, randomMode, warmTicks, warmIdx, threads, passes: 1);
                                }
                            }

                            SleepIfTiered(80);
                        }

                        int samplePasses = !randomMode && mib <= 4 ? 8 : 1;
                        double warmPrev = MeasureMappedOnce(path, 0, randomMode, tickCount, indices, threads, samplePasses).WallNs;
                        double warmLast = MeasureMappedOnce(path, 0, randomMode, tickCount, indices, threads, samplePasses).WallNs;

                        double[] wallSamples = new double[arms.Length * samples];
                        double[] cpuSamples = new double[arms.Length * samples];
                        long namAlloc = 0;
                        JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns(feat));
                        string loadStart = ReadLoadAvg();

                        for (int s = 0; s < samples; s++)
                        {
                            int rot = s % arms.Length;
                            for (int k = 0; k < arms.Length; k++)
                            {
                                int arm = (rot + k) % arms.Length;
                                (double wNs, double cNs, long allocB) = MeasureMappedOnce(path, arm, randomMode, tickCount, indices, threads, samplePasses);
                                wallSamples[(arm * samples) + s] = wNs;
                                cpuSamples[(arm * samples) + s] = cNs;
                                if (arm == 0)
                                {
                                    namAlloc += allocB;
                                }
                            }
                        }

                        string loadEnd = ReadLoadAvg();
                        (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                        total++;
                        if (EvaluateBestBaselineAndPrint(feat, threads, sizeBytes, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                        {
                            passed++;
                        }
                    }
                }
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }

        return (passed, total);
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureMappedOnce(
        string path,
        int arm,
        bool randomMode,
        long tickCount,
        long[] indices,
        int threads,
        int passes)
    {
        long opsPerThread = (randomMode ? indices.Length : tickCount) * passes;
        long totalOps = opsPerThread * threads;

        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long sum = RunMappedArm(path, arm, randomMode, tickCount, indices, threads, passes);
        Interlocked.Add(ref s_sink, sum);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunMappedArm(string path, int arm, bool randomMode, long tickCount, long[] indices, int threads, int passes)
    {
        long acc = 0;
        for (int p = 0; p < passes; p++)
        {
            if (!randomMode)
            {
                acc += arm switch
                {
                    0 => ScanMappedSequentialNam(path, tickCount, threads),
                    1 => ScanMappedSequentialAccessor(path, tickCount, threads),
                    _ => ScanMappedSequentialRandomAccess(path, tickCount, threads),
                };
            }
            else
            {
                acc += arm switch
                {
                    0 => ReadMappedRandomNam(path, tickCount, indices, threads),
                    1 => ReadMappedRandomAccessor(path, tickCount, indices, threads),
                    _ => ReadMappedRandomRandomAccess(path, indices, threads),
                };
            }
        }

        return acc;
    }

    private static long ScanMappedSequentialNam(string path, long tickCount, int threads)
    {
        using NativeMappedFile file = NativeMappedFile.OpenRead(path);
        return RunParallelLong(threads, tid =>
        {
            _ = tid;
            using MappedView<GateTick> view = file.View<GateTick>(0, tickCount);
            ReadOnlySpan<GateTick> span = view.AsReadOnlySpan(0);
            long s = 0;
            for (int i = 0; i < span.Length; i++)
            {
                s += span[i].Time;
            }

            return s;
        });
    }

    private static long ScanMappedSequentialAccessor(string path, long tickCount, int threads)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        return RunParallelLong(threads, _ =>
        {
            using MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, tickCount * sizeof(GateTick), MemoryMappedFileAccess.Read);
            GateTick[] buf = ArrayPool<GateTick>.Shared.Rent(4096);
            try
            {
                long s = 0;
                long pos = 0;
                long rem = tickCount;
                while (rem > 0)
                {
                    int chunk = (int)Math.Min(rem, 4096);
                    int read = acc.ReadArray(pos, buf, 0, chunk);
                    for (int i = 0; i < read; i++)
                    {
                        s += buf[i].Time;
                    }

                    pos += (long)read * sizeof(GateTick);
                    rem -= read;
                }

                return s;
            }
            finally
            {
                ArrayPool<GateTick>.Shared.Return(buf);
            }
        });
    }

    private static long ScanMappedSequentialRandomAccess(string path, long tickCount, int threads)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return RunParallelLong(threads, _ =>
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(4096 * sizeof(GateTick));
            try
            {
                long s = 0;
                long bytePos = 0;
                long remBytes = tickCount * sizeof(GateTick);
                while (remBytes > 0)
                {
                    int toRead = (int)Math.Min(remBytes, buf.Length);
                    int got = RandomAccess.Read(handle, buf.AsSpan(0, toRead), bytePos);
                    ReadOnlySpan<GateTick> ticks = MemoryMarshal.Cast<byte, GateTick>(buf.AsSpan(0, got));
                    for (int i = 0; i < ticks.Length; i++)
                    {
                        s += ticks[i].Time;
                    }

                    bytePos += got;
                    remBytes -= got;
                }

                return s;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        });
    }

    private static long ReadMappedRandomNam(string path, long tickCount, long[] indices, int threads)
    {
        using NativeMappedFile file = NativeMappedFile.OpenRead(path);
        return RunParallelLong(threads, _ =>
        {
            using MappedView<GateTick> view = file.View<GateTick>(0, tickCount);
            long s = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                s += view.Get(indices[i]).Time;
            }

            return s;
        });
    }

    private static long ReadMappedRandomAccessor(string path, long tickCount, long[] indices, int threads)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using MemoryMappedFile mmf = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        return RunParallelLong(threads, _ =>
        {
            using MemoryMappedViewAccessor acc = mmf.CreateViewAccessor(0, tickCount * sizeof(GateTick), MemoryMappedFileAccess.Read);
            long s = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                acc.Read(indices[i] * sizeof(GateTick), out GateTick t);
                s += t.Time;
            }

            return s;
        });
    }

    private static long ReadMappedRandomRandomAccess(string path, long[] indices, int threads)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return RunParallelLong(threads, tid =>
        {
            _ = tid;
            Span<GateTick> one = stackalloc GateTick[1];
            Span<byte> bytes = MemoryMarshal.AsBytes(one);
            long s = 0;
            for (int i = 0; i < indices.Length; i++)
            {
                _ = RandomAccess.Read(handle, bytes, indices[i] * sizeof(GateTick));
                s += one[0].Time;
            }

            return s;
        });
    }

    private static void WriteTickFile(string path, long sizeBytes)
    {
        using FileStream fs = new(path, FileMode.Create, FileAccess.Write, FileShare.None);
        GateTick[] buf = new GateTick[4096];
        long written = 0;
        long idx = 0;
        while (written < sizeBytes)
        {
            int count = (int)Math.Min(buf.Length, (sizeBytes - written) / sizeof(GateTick));
            for (int i = 0; i < count; i++)
            {
                buf[i] = new GateTick { Time = (idx * 3L) + 1L, Price = 100.0 + (idx & 1023) * 0.25 };
                idx++;
            }

            fs.Write(MemoryMarshal.AsBytes(buf.AsSpan(0, count)));
            written += (long)count * sizeof(GateTick);
        }

        fs.Flush(flushToDisk: false);
    }

    // -------------------------------------------------------------------------
    // [proposal 7] [NativeObject]: 3 graph sizes x 1, 2, 4 threads
    // -------------------------------------------------------------------------
    private static (int Passed, int Total) RunNativeObjectsSuite(
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        int[] graphSizes = [50_000, 250_000, 1_000_000];
        int[] threadCounts = [1, 2, 4];
        string[] arms = ["NAM_ObjectsArena", "ManagedClasses"];
        int passed = 0;
        int total = 0;

        foreach (int totalObjects in graphSizes)
        {
            if (filterSize.HasValue && filterSize.Value != totalObjects)
            {
                continue;
            }

            foreach (int threads in threadCounts)
            {
                if (filterThreads.HasValue && filterThreads.Value != threads)
                {
                    continue;
                }

                int objectsPerThread = Math.Max(20, totalObjects / threads);

                // Warmup both arms across TieredPGO windows.
                for (int w = 0; w < 2; w++)
                {
                    for (int p = 0; p < 36; p++)
                    {
                        _ = RunNativeObjectsArm(0, 1_000, threads);
                        _ = RunNativeObjectsArm(1, 1_000, threads);
                    }

                    SleepIfTiered(80);
                }

                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                // Prime NativeLargeBlocks after forced Gen-2 GC so Sample 0 starts warm like steady state.
                double warmPrev = MeasureObjectsOnce(0, objectsPerThread, threads).WallNs;
                double warmLast = MeasureObjectsOnce(0, objectsPerThread, threads).WallNs;

                double[] wallSamples = new double[arms.Length * samples];
                double[] cpuSamples = new double[arms.Length * samples];
                long namAlloc = 0;
                JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeObjects_GraphLifecycle"));
                string loadStart = ReadLoadAvg();

                for (int s = 0; s < samples; s++)
                {
                    int rot = s % arms.Length;
                    for (int k = 0; k < arms.Length; k++)
                    {
                        int arm = (rot + k) % arms.Length;
                        (double wNs, double cNs, long allocB) = MeasureObjectsOnce(arm, objectsPerThread, threads);
                        wallSamples[(arm * samples) + s] = wNs;
                        cpuSamples[(arm * samples) + s] = cNs;
                        if (arm == 0)
                        {
                            namAlloc += allocB;
                        }
                    }
                }

                string loadEnd = ReadLoadAvg();
                (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                total++;
                if (EvaluateBestBaselineAndPrint("NativeObjects_GraphLifecycle", threads, totalObjects, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                {
                    passed++;
                }
            }
        }

        return (passed, total);
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureObjectsOnce(int arm, int objectsPerThread, int threads)
    {
        long totalOps = (long)objectsPerThread * threads;
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long sum = RunNativeObjectsArm(arm, objectsPerThread, threads);
        Interlocked.Add(ref s_sink, sum);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunNativeObjectsArm(int arm, int totalObjects, int threads)
    {
        int customers = Math.Max(1, totalObjects / 20);
        int orders = Math.Max(1, totalObjects / 4);
        int fills = totalObjects - customers - orders;

        if (arm == 0)
        {
            return RunParallelLong(threads, _ =>
            {
                nuint preBytes = (nuint)((long)customers * Unsafe.SizeOf<BenchCustomerData>()
                    + (long)orders * Unsafe.SizeOf<BenchOrderData>()
                    + (long)fills * Unsafe.SizeOf<BenchFillData>()
                    + 65_536);
                using NativeArena arena = new(preBytes, NativeMemoryReturn.Reuse);
                using NativeRegion handleRegion = new(
                    (nuint)((long)(customers + orders + fills) * Unsafe.SizeOf<NativeRef<BenchFill>>() + 4096),
                    NativeMemoryReturn.Reuse);
                Local<NativeRef<BenchCustomer>> custHandles = handleRegion.LeaseUninitialized<NativeRef<BenchCustomer>>(customers);
                Local<NativeRef<BenchOrder>> ordHandles = handleRegion.LeaseUninitialized<NativeRef<BenchOrder>>(orders);
                Local<NativeRef<BenchFill>> fillHandles = handleRegion.LeaseUninitialized<NativeRef<BenchFill>>(fills);

                Span<NativeRef<BenchCustomer>> custSpan = custHandles.AsSpan();
                Span<NativeRef<BenchOrder>> ordSpan = ordHandles.AsSpan();
                Span<NativeRef<BenchFill>> fillSpan = fillHandles.AsSpan();

                for (int i = 0; i < customers; i++)
                {
                    NativeRef<BenchCustomer> r = arena.New<BenchCustomer>();
                    BenchCustomerView v = arena.Get(r);
                    v.Id = i + 1;
                    v.Tier = (i & 3) + 1;
                    v.RegionCode = i % 7;
                    v.Code = SymbolUtf8[i & 7];
                    custSpan[i] = r;
                }

                for (int i = 0; i < orders; i++)
                {
                    NativeRef<BenchOrder> r = arena.New<BenchOrder>();
                    BenchOrderView v = arena.Get(r);
                    v.Id = 10_000_000L + i;
                    v.Price = 100.0 + (i & 255) * 0.25;
                    v.Owner = custSpan[(int)((uint)(i * 2654435761u) % (uint)customers)];
                    v.Symbol = SymbolUtf8[i & 7];
                    ordSpan[i] = r;
                }

                for (int i = 0; i < fills; i++)
                {
                    NativeRef<BenchFill> r = arena.New<BenchFill>();
                    BenchFillView v = arena.Get(r);
                    v.Id = 50_000_000L + i;
                    v.Quantity = ((i & 15) + 1) * 10;
                    v.Flags = i & 7;
                    v.Price = 100.5 + (i & 127) * 0.5;
                    v.Order = ordSpan[(int)((uint)(i * 2246822519u) % (uint)orders)];
                    fillSpan[i] = r;
                }

                long sum = 0;
                for (int i = 0; i < fillSpan.Length; i++)
                {
                    BenchFillView f = arena.Get(fillSpan[i]);
                    BenchOrderView o = arena.Get(f.Order);
                    BenchCustomerView c = arena.Get(o.Owner);
                    sum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + o.Symbol[0] + c.RegionCode;
                }

                return sum;
            });
        }

        return RunParallelLong(threads, _ =>
        {
            ManagedCustomer[] custArr = new ManagedCustomer[customers];
            for (int i = 0; i < customers; i++)
            {
                custArr[i] = new ManagedCustomer
                {
                    Id = i + 1,
                    Tier = (i & 3) + 1,
                    RegionCode = i % 7,
                    Code = Encoding.UTF8.GetString(SymbolUtf8[i & 7]),
                };
            }

            ManagedOrder[] ordArr = new ManagedOrder[orders];
            for (int i = 0; i < orders; i++)
            {
                ordArr[i] = new ManagedOrder
                {
                    Id = 10_000_000L + i,
                    Price = 100.0 + (i & 255) * 0.25,
                    Owner = custArr[(int)((uint)(i * 2654435761u) % (uint)customers)],
                    Symbol = Encoding.UTF8.GetString(SymbolUtf8[i & 7]),
                };
            }

            ManagedFill[] fillArr = new ManagedFill[fills];
            for (int i = 0; i < fills; i++)
            {
                fillArr[i] = new ManagedFill
                {
                    Id = 50_000_000L + i,
                    Quantity = ((i & 15) + 1) * 10,
                    Flags = i & 7,
                    Price = 100.5 + (i & 127) * 0.5,
                    Order = ordArr[(int)((uint)(i * 2246822519u) % (uint)orders)],
                };
            }

            long sum = 0;
            for (int i = 0; i < fillArr.Length; i++)
            {
                ManagedFill f = fillArr[i];
                ManagedOrder o = f.Order!;
                ManagedCustomer c = o.Owner!;
                sum += f.Quantity * c.Tier + (long)(f.Price * 4.0) + (long)(o.Price * 4.0) + o.Symbol[0] + c.RegionCode;
            }

            return sum;
        });
    }

    private static (int Passed, int Total) RunNativeListSuite(
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        long[] elementTotals = [50_000, 250_000, 1_000_000];
        int[] threadCounts = [1, 2, 4];
        string[] arms = ["NAM_NativeListArena", "ManagedList<int>"];
        int passed = 0;
        int total = 0;

        foreach (long totalElements in elementTotals)
        {
            if (filterSize.HasValue && filterSize.Value != totalElements)
            {
                continue;
            }

            foreach (int threads in threadCounts)
            {
                if (filterThreads.HasValue && filterThreads.Value != threads)
                {
                    continue;
                }

                int elemsPerThread = Math.Max(64, (int)(totalElements / threads));
                int warmElems = Math.Min(elemsPerThread, 2048);
                for (int w = 0; w < 2; w++)
                {
                    for (int p = 0; p < 36; p++)
                    {
                        _ = RunNativeListArm(0, warmElems, threads);
                        _ = RunNativeListArm(1, warmElems, threads);
                    }

                    SleepIfTiered(80);
                }

                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                double warmPrev = MeasureNativeListOnce(0, elemsPerThread, threads).WallNs;
                double warmLast = MeasureNativeListOnce(0, elemsPerThread, threads).WallNs;

                double[] wallSamples = new double[arms.Length * samples];
                double[] cpuSamples = new double[arms.Length * samples];
                long namAlloc = 0;
                JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeList_GrowAndRead"));
                string loadStart = ReadLoadAvg();

                for (int s = 0; s < samples; s++)
                {
                    int rot = s % arms.Length;
                    for (int k = 0; k < arms.Length; k++)
                    {
                        int arm = (rot + k) % arms.Length;
                        (double wNs, double cNs, long allocB) = MeasureNativeListOnce(arm, elemsPerThread, threads);
                        wallSamples[(arm * samples) + s] = wNs;
                        cpuSamples[(arm * samples) + s] = cNs;
                        if (arm == 0)
                        {
                            namAlloc += allocB;
                        }
                    }
                }

                string loadEnd = ReadLoadAvg();
                (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                total++;
                if (EvaluateBestBaselineAndPrint("NativeList_GrowAndRead", threads, totalElements, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                {
                    passed++;
                }
            }
        }

        return (passed, total);
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureNativeListOnce(int arm, int elemsPerThread, int threads)
    {
        long totalOps = (long)elemsPerThread * threads;
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long sum = RunNativeListArm(arm, elemsPerThread, threads);
        Interlocked.Add(ref s_sink, sum);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunNativeListArm(int arm, int elemsPerThread, int threads)
    {
        const int ItemsPerList = 64;
        int listCount = Math.Max(1, elemsPerThread / ItemsPerList);

        if (arm == 0)
        {
            return RunParallelLong(threads, _ =>
            {
                nuint arenaBytes = (nuint)((long)listCount * 640L + 65_536L);
                using NativeArena arena = new(arenaBytes, NativeMemoryReturn.Reuse);
                using NativeRegion handleRegion = new(
                    (nuint)((long)listCount * Unsafe.SizeOf<NativeList<int>>() + 4096L),
                    NativeMemoryReturn.Reuse);
                Local<NativeList<int>> handles = handleRegion.LeaseUninitialized<NativeList<int>>(listCount);
                Span<NativeList<int>> listSpan = handles.AsSpan();

                for (int li = 0; li < listCount; li++)
                {
                    listSpan[li] = NativeList<int>.Create(arena);
                }

                for (int j = 0; j < ItemsPerList; j++)
                {
                    for (int li = 0; li < listCount; li++)
                    {
                        listSpan[li].Add(arena, (li * 17) + j);
                    }
                }

                long sum = 0;
                for (int li = 0; li < listCount; li++)
                {
                    ReadOnlySpan<int> span = listSpan[li].AsSpan(arena);
                    for (int j = 0; j < span.Length; j++)
                    {
                        sum += span[j];
                    }
                }

                return sum;
            });
        }

        return RunParallelLong(threads, _ =>
        {
            List<int>[] lists = new List<int>[listCount];
            for (int li = 0; li < listCount; li++)
            {
                lists[li] = new List<int>();
            }

            for (int j = 0; j < ItemsPerList; j++)
            {
                for (int li = 0; li < listCount; li++)
                {
                    lists[li].Add((li * 17) + j);
                }
            }

            long sum = 0;
            for (int li = 0; li < listCount; li++)
            {
                ReadOnlySpan<int> span = CollectionsMarshal.AsSpan(lists[li]);
                for (int j = 0; j < span.Length; j++)
                {
                    sum += span[j];
                }
            }

            return sum;
        });
    }

    // -------------------------------------------------------------------------
    // [proposal 4] NativeUtf8Table & NativeUtf8Id: 3 CSV sizes x 1, 2, 4 threads
    // -------------------------------------------------------------------------
    private static (int Passed, int Total) RunUtf8TableSuite(
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        const int RowBytes = 64;
        long[] csvByteSizes = [4L << 20, 16L << 20, 64L << 20];
        int[] threadCounts = [1, 2, 4];
        string[] arms = ["NAM_Utf8Table", "DictAlternateSpanLookup"];
        int passed = 0;
        int total = 0;

        foreach (long csvBytes in csvByteSizes)
        {
            if (filterSize.HasValue && filterSize.Value != csvBytes)
            {
                continue;
            }

            int rowCount = checked((int)(csvBytes / RowBytes));
            byte* csvBuf = (byte*)NativeMemory.Alloc((nuint)csvBytes);
            try
            {
                GenerateUtf8Csv(csvBuf, rowCount);

                foreach (int threads in threadCounts)
                {
                    if (filterThreads.HasValue && filterThreads.Value != threads)
                    {
                        continue;
                    }

                    int warmRows = Math.Min(rowCount, 1024);
                    for (int w = 0; w < 2; w++)
                    {
                        for (int p = 0; p < 36; p++)
                        {
                            _ = RunUtf8Arm(0, csvBuf, warmRows, threads);
                            _ = RunUtf8Arm(1, csvBuf, warmRows, threads);
                        }

                        SleepIfTiered(80);
                    }

                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                    double warmPrev = MeasureUtf8Once(0, csvBuf, rowCount, threads).WallNs;
                    double warmLast = MeasureUtf8Once(0, csvBuf, rowCount, threads).WallNs;

                    double[] wallSamples = new double[arms.Length * samples];
                    double[] cpuSamples = new double[arms.Length * samples];
                    long namAlloc = 0;
                    JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeUtf8Table_CsvParse"));
                    string loadStart = ReadLoadAvg();

                    for (int s = 0; s < samples; s++)
                    {
                        int rot = s % arms.Length;
                        for (int k = 0; k < arms.Length; k++)
                        {
                            int arm = (rot + k) % arms.Length;
                            (double wNs, double cNs, long allocB) = MeasureUtf8Once(arm, csvBuf, rowCount, threads);
                            wallSamples[(arm * samples) + s] = wNs;
                            cpuSamples[(arm * samples) + s] = cNs;
                            if (arm == 0)
                            {
                                namAlloc += allocB;
                            }
                        }
                    }

                    string loadEnd = ReadLoadAvg();
                    (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                    total++;
                    if (EvaluateBestBaselineAndPrint("NativeUtf8Table_CsvParse", threads, csvBytes, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                    {
                        passed++;
                    }
                }
            }
            finally
            {
                NativeMemory.Free(csvBuf);
            }
        }

        return (passed, total);
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureUtf8Once(int arm, byte* csvBuf, int rowCount, int threads)
    {
        long totalRows = (long)rowCount * threads;
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long sum = RunUtf8Arm(arm, csvBuf, rowCount, threads);
        Interlocked.Add(ref s_sink, sum);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalRows;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalRows;
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunUtf8Arm(int arm, byte* csvBuf, int rowCount, int threads)
    {
        if (arm == 0)
        {
            return RunParallelLong(threads, _ =>
            {
                using NativeUtf8Table table = new();
                using NativeRegion region = new((nuint)((long)rowCount * sizeof(Utf8NativeRow) + 4096), NativeMemoryReturn.Reuse);
                Local<Utf8NativeRow> rows = region.LeaseUninitialized<Utf8NativeRow>(rowCount);
                Span<Utf8NativeRow> span = rows.AsSpan();
                for (int i = 0; i < rowCount; i++)
                {
                    byte* r = csvBuf + ((long)i * 64);
                    span[i] = new Utf8NativeRow
                    {
                        SymbolId = table.Add(new ReadOnlySpan<byte>(r + 14, 11)),
                        VenueId = table.Add(new ReadOnlySpan<byte>(r + 26, 13)),
                        TagId = table.Add(new ReadOnlySpan<byte>(r + 40, 17)),
                        Value = Parse5Digits(r + 58),
                    };
                }

                long sum = 0;
                for (int i = 0; i < rowCount; i += 64)
                {
                    sum += table[span[i].SymbolId][3] + table[span[i].TagId][11] + span[i].Value;
                }

                return sum;
            });
        }

        return RunParallelLong(threads, tid =>
        {
            _ = tid;
            Dictionary<string, int> dict = new(StringComparer.Ordinal);
            Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup = dict.GetAlternateLookup<ReadOnlySpan<char>>();
            List<string> strings = new();
            Utf8ManagedRow[] rows = new Utf8ManagedRow[rowCount];
            Span<char> chars = stackalloc char[32];

            int Intern(ReadOnlySpan<byte> utf8, Span<char> scratch)
            {
                int n = Encoding.UTF8.GetChars(utf8, scratch);
                ReadOnlySpan<char> cs = scratch[..n];
                if (lookup.TryGetValue(cs, out int id))
                {
                    return id;
                }

                string s = new(cs);
                int next = strings.Count;
                strings.Add(s);
                dict[s] = next;
                return next;
            }

            for (int i = 0; i < rowCount; i++)
            {
                byte* r = csvBuf + ((long)i * 64);
                rows[i] = new Utf8ManagedRow
                {
                    SymbolId = Intern(new ReadOnlySpan<byte>(r + 14, 11), chars),
                    VenueId = Intern(new ReadOnlySpan<byte>(r + 26, 13), chars),
                    TagId = Intern(new ReadOnlySpan<byte>(r + 40, 17), chars),
                    Value = Parse5Digits(r + 58),
                };
            }

            long sum = 0;
            for (int i = 0; i < rowCount; i += 64)
            {
                sum += strings[rows[i].SymbolId][3] + strings[rows[i].TagId][11] + rows[i].Value;
            }

            return sum;
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Parse5Digits(byte* p) =>
        ((p[0] - '0') * 10_000) + ((p[1] - '0') * 1_000) + ((p[2] - '0') * 100) + ((p[3] - '0') * 10) + (p[4] - '0');

    private static void GenerateUtf8Csv(byte* dst, int rowCount)
    {
        for (int i = 0; i < rowCount; i++)
        {
            byte* row = dst + ((long)i * 64);
            "1733670000000,"u8.CopyTo(new Span<byte>(row, 14));
            int sym = (int)(((uint)i * 2654435761u) & 4095u);
            "SYM0000USDT,"u8.CopyTo(new Span<byte>(row + 14, 12));
            WriteDigits(row + 17, 4, sym);
            int venue = (int)(((uint)i * 2246822519u) & 63u);
            "VENUE-SPOT-00,"u8.CopyTo(new Span<byte>(row + 26, 14));
            WriteDigits(row + 37, 2, venue);
            int tag = (int)(((uint)i * 3266489917u) & 65535u);
            "CLIENT-REF-000000,"u8.CopyTo(new Span<byte>(row + 40, 18));
            WriteDigits(row + 51, 6, tag);
            WriteDigits(row + 58, 5, 10_000 + (i % 90_000));
            row[63] = (byte)'\n';
        }
    }

    private static void WriteDigits(byte* dst, int width, int value)
    {
        for (int d = width - 1; d >= 0; d--)
        {
            dst[d] = (byte)('0' + (value % 10));
            value /= 10;
        }
    }

    // -------------------------------------------------------------------------
    // [proposal 8] NativeMap<TKey, TValue>: 3 map sizes x 1, 2, 4 threads
    // -------------------------------------------------------------------------
    private static (int Passed, int Total) RunNativeMapSuite(
        int samples,
        int? filterThreads,
        long? filterSize)
    {
        int[] counts = [10_000, 250_000, 1_000_000];
        int[] threadCounts = [1, 2, 4];
        int passed = 0;
        int total = 0;

        foreach (int count in counts)
        {
            if (filterSize.HasValue && filterSize.Value != count)
            {
                continue;
            }

            long* keys = (long*)NativeMemory.Alloc((nuint)count * sizeof(long));
            long* probes = (long*)NativeMemory.Alloc((nuint)count * sizeof(long));
            try
            {
                for (int i = 0; i < count; i++)
                {
                    keys[i] = unchecked((long)((ulong)(uint)i * 0x9E37_79B9_7F4A_7C15UL) ^ 0x517C_C1B7_2722_0A95L);
                }

                for (int i = 0; i < count; i++)
                {
                    probes[i] = keys[(int)(((long)i * 7919L + 104729L) % count)];
                }

                int reps = count <= 10_000 ? 16 : count <= 250_000 ? 2 : 1;

                foreach (int threads in threadCounts)
                {
                    if (filterThreads.HasValue && filterThreads.Value != threads)
                    {
                        continue;
                    }

                    // 1. Mutable lifecycle (Insert + Lookup + 50% Remove): NativeMap vs Dictionary
                    {
                        string[] arms = ["NAM_NativeMap", "Dictionary<long,long>"];
                        int warmCount = Math.Min(count, 1024);
                        for (int w = 0; w < 2; w++)
                        {
                            for (int p = 0; p < 36; p++)
                            {
                                _ = RunMapMutableArm(0, keys, keys, warmCount, 1, threads);
                                _ = RunMapMutableArm(1, keys, keys, warmCount, 1, threads);
                            }

                            SleepIfTiered(80);
                        }

                        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                        GC.WaitForPendingFinalizers();
                        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                        double warmPrev = MeasureMapMutableOnce(0, keys, probes, count, reps, threads).WallNs;
                        double warmLast = MeasureMapMutableOnce(0, keys, probes, count, reps, threads).WallNs;

                        double[] wallSamples = new double[arms.Length * samples];
                        double[] cpuSamples = new double[arms.Length * samples];
                        long namAlloc = 0;
                        JitWindowMark jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeMap_MutableLifecycle"));
                        string loadStart = ReadLoadAvg();

                        for (int s = 0; s < samples; s++)
                        {
                            int rot = s % arms.Length;
                            for (int k = 0; k < arms.Length; k++)
                            {
                                int arm = (rot + k) % arms.Length;
                                (double wNs, double cNs, long allocB) = MeasureMapMutableOnce(arm, keys, probes, count, reps, threads);
                                wallSamples[(arm * samples) + s] = wNs;
                                cpuSamples[(arm * samples) + s] = cNs;
                                if (arm == 0)
                                {
                                    namAlloc += allocB;
                                }
                            }
                        }

                        string loadEnd = ReadLoadAvg();
                        (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                        total++;
                        if (EvaluateBestBaselineAndPrint("NativeMap_MutableLifecycle", threads, count, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                        {
                            passed++;
                        }
                    }

                    // 2. Read-only lookup: NativeMap vs Dictionary and FrozenDictionary
                    {
                        string[] arms = ["NAM_NativeMapLookup", "DictionaryLookup", "FrozenDictionaryLookup"];
                        Dictionary<long, long> preDict = new(count);
                        for (int i = 0; i < count; i++)
                        {
                            preDict[keys[i]] = (i * 3L) + 1L;
                        }

                        FrozenDictionary<long, long> preFrozen = preDict.ToFrozenDictionary();
                        int lkpReps = count <= 10_000 ? 64 : count <= 250_000 ? 4 : 1;
                        int warmProbeCount = Math.Min(count, 2048);

                        using NativeMap<long, long> callerMap = new(capacity: count);
                        for (int i = 0; i < count; i++)
                        {
                            callerMap[keys[i]] = (i * 3L) + 1L;
                        }

                        double[] wallSamples = new double[arms.Length * samples];
                        double[] cpuSamples = new double[arms.Length * samples];
                        long namAlloc = 0;
                        double warmPrev;
                        double warmLast;
                        string loadStart;

                        JitWindowMark jitMark;
                        if (threads == 1)
                        {
                            for (int w = 0; w < 2; w++)
                            {
                                for (int p = 0; p < 36; p++)
                                {
                                    for (int a = 0; a < arms.Length; a++)
                                    {
                                        _ = ProbeLookupSingle(a, callerMap, preDict, preFrozen, probes, warmProbeCount, 1);
                                    }
                                }

                                SleepIfTiered(80);
                            }

                            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                            GC.WaitForPendingFinalizers();
                            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                            warmPrev = MeasureLookupSingleThreadOnce(0, callerMap, preDict, preFrozen, probes, count, lkpReps).WallNs;
                            warmLast = MeasureLookupSingleThreadOnce(0, callerMap, preDict, preFrozen, probes, count, lkpReps).WallNs;
                            jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeMap_Lookup"));
                            loadStart = ReadLoadAvg();

                            for (int s = 0; s < samples; s++)
                            {
                                int rot = s % arms.Length;
                                for (int k = 0; k < arms.Length; k++)
                                {
                                    int arm = (rot + k) % arms.Length;
                                    (double wNs, double cNs, long allocB) = MeasureLookupSingleThreadOnce(arm, callerMap, preDict, preFrozen, probes, count, lkpReps);
                                    wallSamples[(arm * samples) + s] = wNs;
                                    cpuSamples[(arm * samples) + s] = cNs;
                                    if (arm == 0)
                                    {
                                        namAlloc += allocB;
                                    }
                                }
                            }
                        }
                        else
                        {
                            using Barrier ready = new(threads);
                            using Barrier go = new(threads);
                            using Barrier done = new(threads);
                            Thread[] workers = new Thread[threads - 1];
                            long[] results = new long[threads];
                            int cmdArm = 0;
                            int cmdProbeCount = warmProbeCount;
                            int cmdReps = 1;
                            bool cmdStop = false;
                            int startedWorkers = 0;

                            try
                            {
                                for (int ti = 0; ti < workers.Length; ti++)
                                {
                                    int slot = ti + 1;
                                    Thread worker = new(() =>
                                    {
                                        using NativeMap<long, long> workerMap = new(capacity: count);
                                        for (int i = 0; i < count; i++)
                                        {
                                            workerMap[keys[i]] = (i * 3L) + 1L;
                                        }

                                        while (true)
                                        {
                                            ready.SignalAndWait();
                                            go.SignalAndWait();
                                            if (Volatile.Read(ref cmdStop))
                                            {
                                                break;
                                            }

                                            results[slot] = ProbeLookupSingle(
                                                Volatile.Read(ref cmdArm),
                                                workerMap,
                                                preDict,
                                                preFrozen,
                                                probes,
                                                Volatile.Read(ref cmdProbeCount),
                                                Volatile.Read(ref cmdReps));
                                            done.SignalAndWait();
                                        }
                                    })
                                    {
                                        IsBackground = true,
                                    };
                                    workers[ti] = worker;
                                    worker.Start();
                                    startedWorkers++;
                                }

                                (double WallNs, double CpuNs, long AllocBytes) RunParallelRound(int roundArm, int roundProbes, int roundReps, bool timed)
                                {
                                    ready.SignalAndWait();
                                    Volatile.Write(ref cmdArm, roundArm);
                                    Volatile.Write(ref cmdProbeCount, roundProbes);
                                    Volatile.Write(ref cmdReps, roundReps);

                                    if (!timed)
                                    {
                                        go.SignalAndWait();
                                        results[0] = ProbeLookupSingle(roundArm, callerMap, preDict, preFrozen, probes, roundProbes, roundReps);
                                        done.SignalAndWait();
                                        return default;
                                    }

                                    long totalOps = (long)roundProbes * roundReps * threads;
                                    TimeSpan mCpu0 = Environment.CpuUsage.TotalTime;
                                    long mGc0 = GC.GetTotalAllocatedBytes(precise: true);
                                    long mT0 = Stopwatch.GetTimestamp();
                                    go.SignalAndWait();
                                    results[0] = ProbeLookupSingle(roundArm, callerMap, preDict, preFrozen, probes, roundProbes, roundReps);
                                    done.SignalAndWait();
                                    double mWallNs = Stopwatch.GetElapsedTime(mT0).TotalNanoseconds / totalOps;
                                    long mAllocB = GC.GetTotalAllocatedBytes(precise: true) - mGc0;
                                    double mCpuNs = (Environment.CpuUsage.TotalTime - mCpu0).TotalNanoseconds / totalOps;

                                    long totalSum = 0;
                                    for (int ti = 0; ti < results.Length; ti++)
                                    {
                                        totalSum += results[ti];
                                    }

                                    Interlocked.Add(ref s_sink, totalSum);
                                    return (mWallNs, mCpuNs, mAllocB);
                                }

                                for (int w = 0; w < 2; w++)
                                {
                                    for (int p = 0; p < 36; p++)
                                    {
                                        for (int a = 0; a < arms.Length; a++)
                                        {
                                            _ = RunParallelRound(a, warmProbeCount, 1, timed: false);
                                        }
                                    }

                                    SleepIfTiered(80);
                                }

                                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                                GC.WaitForPendingFinalizers();
                                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

                                warmPrev = RunParallelRound(0, count, lkpReps, timed: true).WallNs;
                                warmLast = RunParallelRound(0, count, lkpReps, timed: true).WallNs;
                                jitMark = JitTierRecord.MarkPreTimed(GetRequiredJitPatterns("NativeMap_Lookup"));
                                loadStart = ReadLoadAvg();

                                for (int s = 0; s < samples; s++)
                                {
                                    int rot = s % arms.Length;
                                    for (int k = 0; k < arms.Length; k++)
                                    {
                                        int arm = (rot + k) % arms.Length;
                                        (double wNs, double cNs, long allocB) = RunParallelRound(arm, count, lkpReps, timed: true);
                                        wallSamples[(arm * samples) + s] = wNs;
                                        cpuSamples[(arm * samples) + s] = cNs;
                                        if (arm == 0)
                                        {
                                            namAlloc += allocB;
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                if (startedWorkers == workers.Length)
                                {
                                    ready.SignalAndWait();
                                    Volatile.Write(ref cmdStop, true);
                                    go.SignalAndWait();
                                    for (int ti = 0; ti < workers.Length; ti++)
                                    {
                                        workers[ti].Join();
                                    }
                                }
                            }
                        }

                        string loadEnd = ReadLoadAvg();
                        (_, string jitProof) = JitTierRecord.CompleteTimed(in jitMark);
                        total++;
                        if (EvaluateBestBaselineAndPrint("NativeMap_Lookup", threads, count, arms, wallSamples, cpuSamples, samples, warmPrev, warmLast, namAlloc, loadStart, loadEnd, jitProof))
                        {
                            passed++;
                        }
                    }
                }
            }
            finally
            {
                NativeMemory.Free(keys);
                NativeMemory.Free(probes);
            }
        }

        return (passed, total);
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureMapMutableOnce(int arm, long* keys, long* probes, int count, int reps, int threads)
    {
        long totalOps = (long)count * reps * threads;
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        long sum = RunMapMutableArm(arm, keys, probes, count, reps, threads);
        Interlocked.Add(ref s_sink, sum);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long RunMapMutableArm(int arm, long* keys, long* probes, int count, int reps, int threads)
    {
        if (arm == 0)
        {
            return RunParallelLong(threads, tid =>
            {
                _ = tid;
                long sum = 0;
                for (int r = 0; r < reps; r++)
                {
                    using NativeMap<long, long> map = new(capacity: count);
                    for (int i = 0; i < count; i++)
                    {
                        map[keys[i]] = (i * 3L) + 1L;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        if (map.TryGetValue(probes[i], out long v))
                        {
                            sum += v;
                        }
                    }

                    int half = count >> 1;
                    for (int i = 0; i < half; i++)
                    {
                        _ = map.Remove(keys[i]);
                    }
                }

                return sum;
            });
        }

        return RunParallelLong(threads, tid =>
        {
            _ = tid;
            long sum = 0;
            for (int r = 0; r < reps; r++)
            {
                Dictionary<long, long> dict = new(capacity: count);
                for (int i = 0; i < count; i++)
                {
                    dict[keys[i]] = (i * 3L) + 1L;
                }

                for (int i = 0; i < count; i++)
                {
                    if (dict.TryGetValue(probes[i], out long v))
                    {
                        sum += v;
                    }
                }

                int half = count >> 1;
                for (int i = 0; i < half; i++)
                {
                    _ = dict.Remove(keys[i]);
                }
            }

            return sum;
        });
    }

    private static (double WallNs, double CpuNs, long AllocBytes) MeasureLookupSingleThreadOnce(
        int arm,
        NativeMap<long, long> map,
        Dictionary<long, long> preDict,
        FrozenDictionary<long, long> preFrozen,
        long* probes,
        int probeCount,
        int reps)
    {
        long totalOps = (long)probeCount * reps;
        TimeSpan cpu0 = Environment.CpuUsage.TotalTime;
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();
        long s = ProbeLookupSingle(arm, map, preDict, preFrozen, probes, probeCount, reps);
        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / totalOps;
        long allocB = GC.GetTotalAllocatedBytes(precise: true) - gc0;
        double cpuNs = (Environment.CpuUsage.TotalTime - cpu0).TotalNanoseconds / totalOps;
        Interlocked.Add(ref s_sink, s);
        return (wallNs, cpuNs, allocB);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ProbeLookupSingle(
        int arm,
        NativeMap<long, long> map,
        Dictionary<long, long> preDict,
        FrozenDictionary<long, long> preFrozen,
        long* probes,
        int probeCount,
        int reps)
    {
        long s = 0;
        if (arm == 0)
        {
            for (int r = 0; r < reps; r++)
            {
                for (int i = 0; i < probeCount; i++)
                {
                    if (map.TryGetValue(probes[i], out long v))
                    {
                        s += v;
                    }
                }
            }

            return s;
        }

        if (arm == 1)
        {
            for (int r = 0; r < reps; r++)
            {
                for (int i = 0; i < probeCount; i++)
                {
                    if (preDict.TryGetValue(probes[i], out long v))
                    {
                        s += v;
                    }
                }
            }

            return s;
        }

        for (int r = 0; r < reps; r++)
        {
            for (int i = 0; i < probeCount; i++)
            {
                if (preFrozen.TryGetValue(probes[i], out long v))
                {
                    s += v;
                }
            }
        }

        return s;
    }

    private static long RunParallelLong(int threads, Func<int, long> body)
    {
        if (threads <= 1)
        {
            return body(0);
        }

        long[] partial = new long[threads];
        Thread[] helpers = new Thread[threads - 1];
        for (int i = 0; i < helpers.Length; i++)
        {
            int idx = i + 1;
            Thread t = new(() => partial[idx] = body(idx))
            {
                IsBackground = true,
            };
            helpers[i] = t;
            t.Start();
        }

        partial[0] = body(0);
        long total = partial[0];
        for (int i = 0; i < helpers.Length; i++)
        {
            helpers[i].Join();
            total += partial[i + 1];
        }

        return total;
    }

    private static double Median(ReadOnlySpan<double> values)
    {
        double[] copy = values.ToArray();
        Array.Sort(copy);
        int mid = copy.Length / 2;
        return (copy.Length & 1) == 1 ? copy[mid] : 0.5 * (copy[mid - 1] + copy[mid]);
    }

    private static double Iqr(ReadOnlySpan<double> values)
    {
        double[] copy = values.ToArray();
        Array.Sort(copy);
        return Percentile(copy, 0.75) - Percentile(copy, 0.25);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        double pos = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        double frac = pos - lo;
        return sorted[lo] + (frac * (sorted[hi] - sorted[lo]));
    }

    private static string ReadLoadAvg()
    {
        try
        {
            return File.Exists("/proc/loadavg")
                ? File.ReadAllText("/proc/loadavg").Trim()
                : "n/a";
        }
        catch (IOException)
        {
            return "n/a";
        }
    }
}
