#pragma warning disable CA1031, CA1051, CA1303, CA1812, CA5392, CA5394, HLQ005, HLQ012, HLQ013
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

[StructLayout(LayoutKind.Sequential)]
internal struct CacheRecord64
{
    public long Key;
    public long Timestamp;
    public double Price;
    public double Volume;
    public long Bid;
    public long Ask;
    public long Flags;
    public long Checksum;
}

[InlineArray(127)]
internal struct CacheRecordBlock127
{
    private CacheRecord64 _element0;
}

[NativeObject]
internal sealed partial class CachePage8K
{
    public int Key;
    public int RecordCount;
    public long Sequence;
    public CachePage8K? Next;
    public CacheRecordBlock127 Records;
}

internal static unsafe partial class ContainerCacheBenchmark
{
    [LibraryImport("libc", EntryPoint = "malloc_trim")]
    private static partial int LinuxMallocTrim(nuint pad);

    internal sealed record WorkerReport(
        string Scenario,
        string Mode,
        bool Survived,
        int ExitCode,
        bool OomKilled,
        int OutOfMemoryExceptions,
        long CgroupMemoryMaxBytes,
        long GrowRssBytes,
        long GrowCgroupBytes,
        long ChurnPeakRssBytes,
        long ChurnPeakCgroupBytes,
        long PostShrinkImmediateRssBytes,
        long PostShrinkImmediateCgroupBytes,
        long PostShrinkSteadyRssBytes,
        long PostShrinkSteadyCgroupBytes,
        double TotalCpuMs,
        double TotalWallMs,
        double P50Us,
        double P95Us,
        double P99Us,
        double P999Us,
        double MaxUs,
        double GcPauseMs,
        int Gen0,
        int Gen1,
        int Gen2,
        long Checksum,
        string LoadAfter);

    private sealed class ManagedPagedNode
    {
        public int Key;
        public int RecordCount;
        public long Sequence;
        public ManagedPagedNode? Next;
        public CacheRecord64[] Records = new CacheRecord64[127];
    }

    internal static int RunWorker(string[] args)
    {
        string scenario = "GrowChurnShrink";
        string mode = "NamBudgetTrim";
        int memoryMaxMib = 1024;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--scenario", StringComparison.Ordinal))
            {
                scenario = args[i + 1];
            }
            else if (string.Equals(args[i], "--mode", StringComparison.Ordinal))
            {
                mode = args[i + 1];
            }
            else if (string.Equals(args[i], "--memory-max-mib", StringComparison.Ordinal))
            {
                memoryMaxMib = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        // Brief JIT warmup before timed phases.
        Warmup(mode);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        WorkerReport report = string.Equals(scenario, "BurstOverLimit", StringComparison.Ordinal)
            ? ExecuteBurstScenario(mode, memoryMaxMib)
            : ExecuteGrowChurnShrinkScenario(mode, memoryMaxMib);

        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }

    private static void Warmup(string mode)
    {
        if (mode.StartsWith("Nam", StringComparison.Ordinal))
        {
            NativeMemoryBudget budget = new(16 * 1024 * 1024);
            using NativePool<CachePage8KData> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
            using NativeMap<int, NativeRef<CachePage8K>> map = new(budget, capacity: 64);
            for (int w = 0; w < 48; w++)
            {
                NativeRef<CachePage8K> p = pool.New();
                CachePage8KView v = pool.Get(p);
                v.Key = 1;
                v.RecordCount = 1;
                map[1] = p;
                if (map.TryGetValue(1, out NativeRef<CachePage8K> hit))
                {
                    _ = pool.Get(hit).Key;
                }

                if (map.Remove(1, out NativeRef<CachePage8K> removed))
                {
                    pool.Free(removed);
                }
            }

            _ = pool.TrimRetainedMemory();
        }
        else if (string.Equals(mode, "ManagedPagedHardLimit75", StringComparison.Ordinal))
        {
            Dictionary<int, ManagedPagedNode> d = new(16);
            for (int w = 0; w < 48; w++)
            {
                d[1] = new ManagedPagedNode { Key = 1, RecordCount = 1 };
                _ = d.TryGetValue(1, out _);
                _ = d.Remove(1);
            }
        }
        else
        {
            Dictionary<int, CacheRecord64[]> d = new(16);
            for (int w = 0; w < 48; w++)
            {
                d[1] = new CacheRecord64[128];
                _ = d.TryGetValue(1, out _);
                _ = d.Remove(1);
            }
        }

        if (JitTierRecord.IsTieredEnabled)
        {
            Thread.Sleep(60);
        }
    }

    // 80% 1-page (8 KiB = 127 records), 20% 16-page (128 KiB = 2,032 records); average = 4.0 pages (~32 KiB/entry).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PagesForKey(int key) => (key % 5) == 0 ? 16 : 1;

    private static WorkerReport ExecuteGrowChurnShrinkScenario(string mode, int memoryMaxMib)
    {
        long containerBytes = (long)memoryMaxMib * 1024L * 1024L;
        long TargetLivePayloadBytes = containerBytes * 5L / 8L;
        long PostShrinkPayloadBytes = containerBytes / 16L;
        const int ChurnRequests = 20_000;
        const int PostShrinkRequests = 5_000;

        long cgroupMax = ReadCurrentCgroupMemoryMax();
        double* latenciesUs = (double*)NativeMemory.Alloc((nuint)ChurnRequests * sizeof(double));
        try
        {
            using Process proc = Process.GetCurrentProcess();
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            TimeSpan pauseBefore = GC.GetTotalPauseDuration();
            TimeSpan cpuBefore = proc.TotalProcessorTime;
            long wallStart = Stopwatch.GetTimestamp();

            long growRss = 0;
            long growCg = 0;
            long churnPeakRss = 0;
            long churnPeakCg = 0;
            long shrinkImmRss = 0;
            long shrinkImmCg = 0;
            long shrinkSteadyRss = 0;
            long shrinkSteadyCg = 0;
            int oomExceptions = 0;
            long checksum = 0;

            if (mode.StartsWith("Nam", StringComparison.Ordinal))
            {
                bool trimGlibc = string.Equals(mode, "NamBudgetImmediateRelease", StringComparison.Ordinal);
                const long HeadroomBytes = 4L * 1024 * 1024;

                NativeMemoryBudget budget = NativeMemoryBudget.FromContainerLimit(fraction: 0.80);
                using NativePool<CachePage8KData> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
                using NativeMap<int, NativeRef<CachePage8K>> cache = new(budget, capacity: 65_536);

                int headKey = 1;
                int nextKey = 1;
                long livePayloadBytes = 0;

                // Phase 1: Grow to 640 MiB live payload (bounded by budgetCap).
                while (livePayloadBytes < TargetLivePayloadBytes)
                {
                    int key = nextKey++;
                    int pages = PagesForKey(key);
                    long entryBytes = pages * 8192L;
                    while (budget.CaptureStatistics().CommittedBytes + (pages * 10_240L) + HeadroomBytes > budget.CapacityBytes && headKey < key)
                    {
                        if (cache.Remove(headKey, out NativeRef<CachePage8K> victim))
                        {
                            livePayloadBytes -= FreeChain(pool, victim) * 8192L;
                        }

                        headKey++;
                    }

                    NativeRef<CachePage8K> chain = AllocateChainAdmitted(pool, cache, ref headKey, key, ref livePayloadBytes, pages);
                    cache[key] = chain;
                    livePayloadBytes += entryBytes;
                }

                growRss = ReadProcessRssBytes();
                growCg = ReadCurrentCgroupMemoryCurrent();
                churnPeakRss = growRss;
                churnPeakCg = growCg;

                // Phase 2: 20,000 timed requests at 640 MiB high-watermark (read 4 entries + 16 KiB scratch + 50% write/evict).
                for (int r = 0; r < ChurnRequests; r++)
                {
                    long reqStart = Stopwatch.GetTimestamp();

                    using (Pooled<CacheRecord64> scratch = NativePool<CacheRecord64>.RentSharedUninitialized(256))
                    {
                        Span<CacheRecord64> s = scratch.AsSpan();
                        s[0].Key = r;
                        s[255].Checksum = r ^ 0x5A5AL;
                        checksum += s[255].Checksum;
                    }

                    int spanKeys = Math.Max(1, nextKey - headKey);
                    for (int q = 0; q < 4; q++)
                    {
                        int probeKey = headKey + (int)(((long)(r * 4 + q) * 7919L) % spanKeys);
                        if (cache.TryGetValue(probeKey, out NativeRef<CachePage8K> foundRef))
                        {
                            long sample = 0;
                            pool.Get(foundRef).Access((nint)(&sample), static (scoped ref CachePage8KData data, nint outPtr) =>
                            {
                                *(long*)outPtr = data.Records[0].Checksum + data.Sequence;
                            });
                            checksum += sample;
                        }
                    }

                    if ((r & 1) == 0)
                    {
                        // Evict oldest to keep livePayloadBytes <= TargetLivePayloadBytes and within budget.
                        int key = nextKey++;
                        int pages = PagesForKey(key);
                        long entryBytes = pages * 8192L;
                        while ((livePayloadBytes + entryBytes > TargetLivePayloadBytes
                                || budget.CaptureStatistics().CommittedBytes + (pages * 10_240L) + HeadroomBytes > budget.CapacityBytes)
                            && headKey < key)
                        {
                            if (cache.Remove(headKey, out NativeRef<CachePage8K> victim))
                            {
                                livePayloadBytes -= FreeChain(pool, victim) * 8192L;
                            }

                            headKey++;
                        }

                        cache[key] = AllocateChainAdmitted(pool, cache, ref headKey, key, ref livePayloadBytes, pages);
                        livePayloadBytes += entryBytes;
                    }

                    latenciesUs[r] = Stopwatch.GetElapsedTime(reqStart).TotalMicroseconds;
                    if ((r & 1023) == 0)
                    {
                        churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                        churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());
                    }
                }

                churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());

                // Phase 3: Shrink 90% down to 64 MiB live payload + release idle native chunks.
                while (livePayloadBytes > PostShrinkPayloadBytes && headKey < nextKey)
                {
                    if (cache.Remove(headKey, out NativeRef<CachePage8K> victim))
                    {
                        livePayloadBytes -= FreeChain(pool, victim) * 8192L;
                    }

                    headKey++;
                }

                _ = pool.TrimRetainedMemory();
                if (trimGlibc && OperatingSystem.IsLinux())
                {
                    _ = LinuxMallocTrim(0);
                }

                shrinkImmRss = ReadProcessRssBytes();
                shrinkImmCg = ReadCurrentCgroupMemoryCurrent();

                // 5,000 light post-shrink read requests (no artificial GC.Collect!).
                int remSpan = Math.Max(1, nextKey - headKey);
                for (int r = 0; r < PostShrinkRequests; r++)
                {
                    using (Pooled<CacheRecord64> scratch = NativePool<CacheRecord64>.RentSharedUninitialized(16))
                    {
                        Span<CacheRecord64> s = scratch.AsSpan();
                        s[0].Key = r;
                        checksum += s[0].Key;
                    }

                    int probeKey = headKey + ((r * 104729) % remSpan);
                    if (cache.TryGetValue(probeKey, out NativeRef<CachePage8K> foundRef))
                    {
                        checksum += pool.Get(foundRef).Sequence;
                    }
                }

                shrinkSteadyRss = ReadProcessRssBytes();
                shrinkSteadyCg = ReadCurrentCgroupMemoryCurrent();

                // Cleanly release remaining 64 MiB live cache entries before pool disposal.
                foreach (KeyValuePair<int, NativeRef<CachePage8K>> kv in cache)
                {
                    _ = FreeChain(pool, kv.Value);
                }

                cache.Clear();
            }
            else if (string.Equals(mode, "ManagedPagedHardLimit75", StringComparison.Ordinal))
            {
                Dictionary<int, ManagedPagedNode> cache = new(32_768);
                int headKey = 1;
                int nextKey = 1;
                long livePayloadBytes = 0;

                while (livePayloadBytes < TargetLivePayloadBytes)
                {
                    int key = nextKey++;
                    int pages = PagesForKey(key);
                    try
                    {
                        cache[key] = AllocateManagedChain(key, pages);
                        livePayloadBytes += pages * 8192L;
                    }
                    catch (OutOfMemoryException)
                    {
                        oomExceptions++;
                        for (int ev = 0; ev < 32 && headKey < key; ev++)
                        {
                            if (cache.Remove(headKey, out ManagedPagedNode? victim))
                            {
                                livePayloadBytes -= CountManagedChain(victim) * 8192L;
                            }

                            headKey++;
                        }
                    }
                }

                growRss = ReadProcessRssBytes();
                growCg = ReadCurrentCgroupMemoryCurrent();
                churnPeakRss = growRss;
                churnPeakCg = growCg;

                for (int r = 0; r < ChurnRequests; r++)
                {
                    long reqStart = Stopwatch.GetTimestamp();

                    CacheRecord64[] scratch = new CacheRecord64[256];
                    scratch[0].Key = r;
                    scratch[255].Checksum = r ^ 0x5A5AL;
                    checksum += scratch[255].Checksum;

                    int spanKeys = Math.Max(1, nextKey - headKey);
                    for (int q = 0; q < 4; q++)
                    {
                        int probeKey = headKey + (int)(((long)(r * 4 + q) * 7919L) % spanKeys);
                        if (cache.TryGetValue(probeKey, out ManagedPagedNode? found))
                        {
                            checksum += found.Records[0].Checksum + found.Sequence;
                        }
                    }

                    if ((r & 1) == 0)
                    {
                        int key = nextKey++;
                        int pages = PagesForKey(key);
                        long entryBytes = pages * 8192L;
                        while (livePayloadBytes + entryBytes > TargetLivePayloadBytes && headKey < key)
                        {
                            if (cache.Remove(headKey, out ManagedPagedNode? victim))
                            {
                                livePayloadBytes -= CountManagedChain(victim) * 8192L;
                            }

                            headKey++;
                        }

                        try
                        {
                            cache[key] = AllocateManagedChain(key, pages);
                            livePayloadBytes += entryBytes;
                        }
                        catch (OutOfMemoryException)
                        {
                            oomExceptions++;
                            for (int ev = 0; ev < 32 && headKey < key; ev++)
                            {
                                if (cache.Remove(headKey, out ManagedPagedNode? victim))
                                {
                                    livePayloadBytes -= CountManagedChain(victim) * 8192L;
                                }

                                headKey++;
                            }
                        }
                    }

                    latenciesUs[r] = Stopwatch.GetElapsedTime(reqStart).TotalMicroseconds;
                    if ((r & 1023) == 0)
                    {
                        churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                        churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());
                    }
                }

                churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());

                while (livePayloadBytes > PostShrinkPayloadBytes && headKey < nextKey)
                {
                    if (cache.Remove(headKey, out ManagedPagedNode? victim))
                    {
                        livePayloadBytes -= CountManagedChain(victim) * 8192L;
                    }

                    headKey++;
                }

                shrinkImmRss = ReadProcessRssBytes();
                shrinkImmCg = ReadCurrentCgroupMemoryCurrent();

                int remSpan = Math.Max(1, nextKey - headKey);
                for (int r = 0; r < PostShrinkRequests; r++)
                {
                    CacheRecord64[] scratch = new CacheRecord64[16];
                    scratch[0].Key = r;
                    checksum += scratch[0].Key;

                    int probeKey = headKey + ((r * 104729) % remSpan);
                    if (cache.TryGetValue(probeKey, out ManagedPagedNode? found))
                    {
                        checksum += found.Sequence;
                    }
                }

                shrinkSteadyRss = ReadProcessRssBytes();
                shrinkSteadyCg = ReadCurrentCgroupMemoryCurrent();
            }
            else
            {
                // ManagedVariableArrays (CacheRecord64[127] = ~8 KiB SOH and CacheRecord64[2032] = ~128 KiB LOH).
                Dictionary<int, CacheRecord64[]> cache = new(32_768);
                int headKey = 1;
                int nextKey = 1;
                long livePayloadBytes = 0;

                while (livePayloadBytes < TargetLivePayloadBytes)
                {
                    int key = nextKey++;
                    int pages = PagesForKey(key);
                    int len = pages * 127;
                    try
                    {
                        CacheRecord64[] arr = AllocateManagedFlatArray(key, len);
                        cache[key] = arr;
                        livePayloadBytes += pages * 8192L;
                    }
                    catch (OutOfMemoryException)
                    {
                        oomExceptions++;
                        for (int ev = 0; ev < 32 && headKey < key; ev++)
                        {
                            if (cache.Remove(headKey, out CacheRecord64[]? victim))
                            {
                                livePayloadBytes -= (victim.Length / 127) * 8192L;
                            }

                            headKey++;
                        }
                    }
                }

                growRss = ReadProcessRssBytes();
                growCg = ReadCurrentCgroupMemoryCurrent();
                churnPeakRss = growRss;
                churnPeakCg = growCg;

                for (int r = 0; r < ChurnRequests; r++)
                {
                    long reqStart = Stopwatch.GetTimestamp();

                    CacheRecord64[] scratch = new CacheRecord64[256];
                    scratch[0].Key = r;
                    scratch[255].Checksum = r ^ 0x5A5AL;
                    checksum += scratch[255].Checksum;

                    int spanKeys = Math.Max(1, nextKey - headKey);
                    for (int q = 0; q < 4; q++)
                    {
                        int probeKey = headKey + (int)(((long)(r * 4 + q) * 7919L) % spanKeys);
                        if (cache.TryGetValue(probeKey, out CacheRecord64[]? found))
                        {
                            checksum += found[0].Checksum + found[0].Key;
                        }
                    }

                    if ((r & 1) == 0)
                    {
                        int key = nextKey++;
                        int pages = PagesForKey(key);
                        long entryBytes = pages * 8192L;
                        while (livePayloadBytes + entryBytes > TargetLivePayloadBytes && headKey < key)
                        {
                            if (cache.Remove(headKey, out CacheRecord64[]? victim))
                            {
                                livePayloadBytes -= (victim.Length / 127) * 8192L;
                            }

                            headKey++;
                        }

                        try
                        {
                            int len = pages * 127;
                            CacheRecord64[] arr = AllocateManagedFlatArray(key, len);
                            cache[key] = arr;
                            livePayloadBytes += entryBytes;
                        }
                        catch (OutOfMemoryException)
                        {
                            oomExceptions++;
                            for (int ev = 0; ev < 32 && headKey < key; ev++)
                            {
                                if (cache.Remove(headKey, out CacheRecord64[]? victim))
                                {
                                    livePayloadBytes -= (victim.Length / 127) * 8192L;
                                }

                                headKey++;
                            }
                        }
                    }

                    latenciesUs[r] = Stopwatch.GetElapsedTime(reqStart).TotalMicroseconds;
                    if ((r & 1023) == 0)
                    {
                        churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                        churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());
                    }
                }

                churnPeakRss = Math.Max(churnPeakRss, ReadProcessRssBytes());
                churnPeakCg = Math.Max(churnPeakCg, ReadCurrentCgroupMemoryCurrent());

                while (livePayloadBytes > PostShrinkPayloadBytes && headKey < nextKey)
                {
                    if (cache.Remove(headKey, out CacheRecord64[]? victim))
                    {
                        livePayloadBytes -= (victim.Length / 127) * 8192L;
                    }

                    headKey++;
                }

                shrinkImmRss = ReadProcessRssBytes();
                shrinkImmCg = ReadCurrentCgroupMemoryCurrent();

                int remSpan = Math.Max(1, nextKey - headKey);
                for (int r = 0; r < PostShrinkRequests; r++)
                {
                    CacheRecord64[] scratch = new CacheRecord64[16];
                    scratch[0].Key = r;
                    checksum += scratch[0].Key;

                    int probeKey = headKey + ((r * 104729) % remSpan);
                    if (cache.TryGetValue(probeKey, out CacheRecord64[]? found))
                    {
                        checksum += found[0].Key;
                    }
                }

                shrinkSteadyRss = ReadProcessRssBytes();
                shrinkSteadyCg = ReadCurrentCgroupMemoryCurrent();
            }

            double totalWallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
            double totalCpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            double gcPauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;

            Span<double> sorted = new(latenciesUs, ChurnRequests);
            sorted.Sort();

            return new WorkerReport(
                Scenario: "GrowChurnShrink",
                Mode: mode,
                Survived: true,
                ExitCode: 0,
                OomKilled: false,
                OutOfMemoryExceptions: oomExceptions,
                CgroupMemoryMaxBytes: cgroupMax,
                GrowRssBytes: growRss,
                GrowCgroupBytes: growCg,
                ChurnPeakRssBytes: churnPeakRss,
                ChurnPeakCgroupBytes: churnPeakCg,
                PostShrinkImmediateRssBytes: shrinkImmRss,
                PostShrinkImmediateCgroupBytes: shrinkImmCg,
                PostShrinkSteadyRssBytes: shrinkSteadyRss,
                PostShrinkSteadyCgroupBytes: shrinkSteadyCg,
                TotalCpuMs: totalCpuMs,
                TotalWallMs: totalWallMs,
                P50Us: Percentile(sorted, 0.50),
                P95Us: Percentile(sorted, 0.95),
                P99Us: Percentile(sorted, 0.99),
                P999Us: Percentile(sorted, 0.999),
                MaxUs: sorted[sorted.Length - 1],
                GcPauseMs: gcPauseMs,
                Gen0: GC.CollectionCount(0) - g0Before,
                Gen1: GC.CollectionCount(1) - g1Before,
                Gen2: GC.CollectionCount(2) - g2Before,
                Checksum: checksum,
                LoadAfter: ReadLoadAvg());
        }
        finally
        {
            NativeMemory.Free(latenciesUs);
        }
    }

    // Burst scenario: incoming load pushes cache target up to 960 MiB inside a 1,024 MiB cgroup!
    // Tests OOM-kill survival vs Managed without manual byte cap (relying on GC limit vs NAM FromContainerLimit budget).
    private static WorkerReport ExecuteBurstScenario(string mode, int memoryMaxMib)
    {
        int BurstEntries = Math.Max(1_000, 30_000 * memoryMaxMib / 1024);
        long cgroupMax = ReadCurrentCgroupMemoryMax();
        double* latenciesUs = (double*)NativeMemory.Alloc((nuint)BurstEntries * sizeof(double));
        try
        {
            using Process proc = Process.GetCurrentProcess();
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            TimeSpan pauseBefore = GC.GetTotalPauseDuration();
            TimeSpan cpuBefore = proc.TotalProcessorTime;
            long wallStart = Stopwatch.GetTimestamp();

            long peakRss = 0;
            long peakCg = 0;
            int oomExceptions = 0;
            long checksum = 0;

            if (mode.StartsWith("Nam", StringComparison.Ordinal))
            {
                NativeMemoryBudget budget = NativeMemoryBudget.FromContainerLimit(fraction: 0.80);
                using NativePool<CachePage8KData> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
                using NativeMap<int, NativeRef<CachePage8K>> cache = new(budget, capacity: 65_536);
                int headKey = 1;
                long dummyLive = 0;

                for (int key = 1; key <= BurstEntries; key++)
                {
                    long reqStart = Stopwatch.GetTimestamp();
                    int pages = PagesForKey(key);

                    // Once chunks fill the 80% container budget, AllocateChainAdmitted evicts oldest entries into the pool's O(1) free list.
                    cache[key] = AllocateChainAdmitted(pool, cache, ref headKey, key, ref dummyLive, pages);
                    checksum += key;
                    latenciesUs[key - 1] = Stopwatch.GetElapsedTime(reqStart).TotalMicroseconds;

                    if ((key & 1023) == 0)
                    {
                        peakRss = Math.Max(peakRss, ReadProcessRssBytes());
                        peakCg = Math.Max(peakCg, ReadCurrentCgroupMemoryCurrent());
                    }
                }

                // End of burst: drop cache and release to OS.
                for (int k = headKey; k <= BurstEntries; k++)
                {
                    if (cache.Remove(k, out NativeRef<CachePage8K> v))
                    {
                        _ = FreeChain(pool, v);
                    }
                }

                _ = pool.TrimRetainedMemory();
                if (OperatingSystem.IsLinux())
                {
                    _ = LinuxMallocTrim(0);
                }
            }
            else
            {
                // Managed cache relying on GC / GCHeapHardLimit inside the 1,024 MiB cgroup.
                Dictionary<int, CacheRecord64[]> cache = new(32_768);
                int headKey = 1;

                for (int key = 1; key <= BurstEntries; key++)
                {
                    long reqStart = Stopwatch.GetTimestamp();
                    int pages = PagesForKey(key);
                    int len = pages * 127;

                    try
                    {
                        CacheRecord64[] arr = AllocateManagedFlatArray(key, len);
                        cache[key] = arr;
                        checksum += key;
                    }
                    catch (OutOfMemoryException)
                    {
                        oomExceptions++;
                        // Evict 256 oldest entries on OOM to attempt recovery if GCHeapHardLimit caught it before kernel SIGKILL.
                        for (int ev = 0; ev < 256 && headKey < key; ev++)
                        {
                            _ = cache.Remove(headKey);
                            headKey++;
                        }
                    }

                    latenciesUs[key - 1] = Stopwatch.GetElapsedTime(reqStart).TotalMicroseconds;
                    if ((key & 1023) == 0)
                    {
                        peakRss = Math.Max(peakRss, ReadProcessRssBytes());
                        peakCg = Math.Max(peakCg, ReadCurrentCgroupMemoryCurrent());
                    }
                }

                cache.Clear();
            }

            long postRss = ReadProcessRssBytes();
            long postCg = ReadCurrentCgroupMemoryCurrent();
            double totalWallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
            double totalCpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            double gcPauseMs = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
            Span<double> sorted = new(latenciesUs, BurstEntries);
            sorted.Sort();

            return new WorkerReport(
                Scenario: "BurstOverLimit",
                Mode: mode,
                Survived: true,
                ExitCode: 0,
                OomKilled: false,
                OutOfMemoryExceptions: oomExceptions,
                CgroupMemoryMaxBytes: cgroupMax,
                GrowRssBytes: peakRss,
                GrowCgroupBytes: peakCg,
                ChurnPeakRssBytes: peakRss,
                ChurnPeakCgroupBytes: peakCg,
                PostShrinkImmediateRssBytes: postRss,
                PostShrinkImmediateCgroupBytes: postCg,
                PostShrinkSteadyRssBytes: postRss,
                PostShrinkSteadyCgroupBytes: postCg,
                TotalCpuMs: totalCpuMs,
                TotalWallMs: totalWallMs,
                P50Us: Percentile(sorted, 0.50),
                P95Us: Percentile(sorted, 0.95),
                P99Us: Percentile(sorted, 0.99),
                P999Us: Percentile(sorted, 0.999),
                MaxUs: sorted[sorted.Length - 1],
                GcPauseMs: gcPauseMs,
                Gen0: GC.CollectionCount(0) - g0Before,
                Gen1: GC.CollectionCount(1) - g1Before,
                Gen2: GC.CollectionCount(2) - g2Before,
                Checksum: checksum,
                LoadAfter: ReadLoadAvg());
        }
        finally
        {
            NativeMemory.Free(latenciesUs);
        }
    }

    private static NativeRef<CachePage8K> AllocateChainAdmitted(
        NativePool<CachePage8KData> pool,
        NativeMap<int, NativeRef<CachePage8K>> cache,
        ref int headKey,
        int currentKey,
        ref long livePayloadBytes,
        int pages)
    {
        while (true)
        {
            try
            {
                return AllocateChain(pool, currentKey, pages);
            }
            catch (NativeMemoryBudgetExceededException)
            {
                // Budget admission refused cleanly before touching OS memory: evict oldest entries into the pool's O(1) free list.
                int evicted = 0;
                while (evicted < 16 && headKey < currentKey)
                {
                    if (cache.Remove(headKey, out NativeRef<CachePage8K> victim))
                    {
                        livePayloadBytes -= FreeChain(pool, victim) * 8192L;
                        evicted++;
                    }

                    headKey++;
                }

                if (evicted == 0)
                {
                    throw;
                }
            }
        }
    }

    private static NativeRef<CachePage8K> AllocateChain(NativePool<CachePage8KData> pool, int key, int pages)
    {
        NativeRef<CachePage8K> head = NativeRef<CachePage8K>.Null;
        try
        {
            for (int p = 0; p < pages; p++)
            {
                NativeRef<CachePage8K> node = pool.New();
                CachePage8KView v = pool.Get(node);
                v.Next = head;
                v.Access(key, static (scoped ref CachePage8KData data, int k) =>
                {
                    data.Key = k;
                    data.RecordCount = 127;
                    data.Sequence = k;
                    data.Records[0] = new CacheRecord64 { Key = k, Checksum = k * 31L };
                    data.Records[64] = new CacheRecord64 { Key = k, Checksum = k * 23L };
                    data.Records[126] = new CacheRecord64 { Key = k, Checksum = k * 17L };
                });
                head = node;
            }

            return head;
        }
        catch
        {
            if (!head.IsNull)
            {
                _ = FreeChain(pool, head);
            }

            throw;
        }
    }

    private static int FreeChain(NativePool<CachePage8KData> pool, NativeRef<CachePage8K> head)
    {
        int freed = 0;
        NativeRef<CachePage8K> cur = head;
        while (!cur.IsNull)
        {
            NativeRef<CachePage8K> next = pool.Get(cur).Next;
            pool.Free(cur);
            cur = next;
            freed++;
        }

        return freed;
    }

    private static ManagedPagedNode AllocateManagedChain(int key, int pages)
    {
        ManagedPagedNode? head = null;
        for (int p = 0; p < pages; p++)
        {
            ManagedPagedNode node = new()
            {
                Key = key,
                RecordCount = 127,
                Sequence = key,
                Next = head,
            };
            node.Records[0] = new CacheRecord64 { Key = key, Checksum = k31(key) };
            node.Records[64] = new CacheRecord64 { Key = key, Checksum = key * 23L };
            node.Records[126] = new CacheRecord64 { Key = key, Checksum = key * 17L };
            head = node;
        }

        return head!;

        static long k31(int k) => k * 31L;
    }

    private static CacheRecord64[] AllocateManagedFlatArray(int key, int len)
    {
        CacheRecord64[] arr = new CacheRecord64[len];
        // Fault every 4 KiB OS page (64 x 64-byte records = 4,096 B) so resident memory reflects real populated structs.
        for (int i = 0; i < len; i += 64)
        {
            arr[i] = new CacheRecord64 { Key = key, Checksum = key * 23L };
        }

        arr[0] = new CacheRecord64 { Key = key, Checksum = key * 31L };
        arr[len - 1] = new CacheRecord64 { Key = key, Checksum = key * 17L };
        return arr;
    }

    private static int CountManagedChain(ManagedPagedNode? head)
    {
        int count = 0;
        for (ManagedPagedNode? cur = head; cur is not null; cur = cur.Next)
        {
            count++;
        }

        return count;
    }

    internal static int Run(string[] args)
    {
        int rounds = 5;
        int memoryMaxMib = 1024;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--rounds", StringComparison.Ordinal))
            {
                rounds = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--memory-max-mib", StringComparison.Ordinal))
            {
                memoryMaxMib = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        string dllPath = typeof(ContainerCacheBenchmark).Assembly.Location;
        Console.WriteLine($"# Container Working-Set Benchmark Gate (MemoryMax={memoryMaxMib}MiB, MemorySwapMax=0, Rounds={rounds}, Jit={JitTierRecord.SettingTag})");
        Console.WriteLine($"# TimestampUtc={DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"# InitialLoadAvg={ReadLoadAvg()}");
        Console.WriteLine();

        (string Scenario, string[] Modes)[] suite =
        [
            ("GrowChurnShrink", [
                "NamBudgetImmediateRelease",
                "NamBudgetPoolTrimOnly",
                "ManagedVarHardLimit75",
                "ManagedVarHardLimit85",
                "ManagedPagedHardLimit75",
            ]),
            ("BurstOverLimit", [
                "NamBudgetImmediateRelease",
                "ManagedDefaultServerGc",
                "ManagedVarHardLimit85",
                "ManagedVarHardLimit75",
            ]),
        ];

        foreach ((string scenario, string[] modes) in suite)
        {
            Console.WriteLine($"================================================================================");
            Console.WriteLine($"## Scenario: {scenario} (each worker isolated in systemd-run MemoryMax={memoryMaxMib}M MemorySwapMax=0)");
            Console.WriteLine($"================================================================================");

            Dictionary<string, List<WorkerReport>> results = [];
            foreach (string m in modes)
            {
                results[m] = [];
            }

            for (int r = 0; r < rounds; r++)
            {
                for (int mi = 0; mi < modes.Length; mi++)
                {
                    string mode = modes[(mi + r) % modes.Length];
                    WorkerReport rep = SpawnCgroupWorker(dllPath, scenario, mode, memoryMaxMib);
                    results[mode].Add(rep);
                    Console.WriteLine(
                        $"  [Round {r + 1}/{rounds}] {mode,-26}"
                        + $" | Survived={(rep.Survived ? "YES" : $"NO(exit={rep.ExitCode},OOMKill={rep.OomKilled})")}"
                        + $" | OOMEx={rep.OutOfMemoryExceptions,3}"
                        + $" | PeakRSS={ToMiB(rep.ChurnPeakRssBytes),6:F1}M (cg={ToMiB(rep.ChurnPeakCgroupBytes),6:F1}M)"
                        + $" | ShrinkRSS={ToMiB(rep.PostShrinkImmediateRssBytes),5:F1}M->{ToMiB(rep.PostShrinkSteadyRssBytes),5:F1}M"
                        + $" | p50={rep.P50Us,6:F1}us p99={rep.P99Us,8:F1}us max={rep.MaxUs,9:F1}us"
                        + $" | Pause={rep.GcPauseMs,7:F2}ms (G2={rep.Gen2,2}) | CPU={rep.TotalCpuMs,7:F1}ms | Jit={JitTierRecord.SettingTag} | load={rep.LoadAfter}");
                }
            }

            Console.WriteLine($"  --- Summary ({scenario}) ---");
            foreach (string mode in modes)
            {
                List<WorkerReport> list = results[mode];
                int survivedCount = list.Count(x => x.Survived);
                int oomKillCount = list.Count(x => x.OomKilled);
                int totalOomEx = list.Sum(x => x.OutOfMemoryExceptions);
                List<WorkerReport> alive = list.Where(x => x.Survived).ToList();
                if (alive.Count == 0)
                {
                    Console.WriteLine($"  * {mode,-26}: Survived=0/{rounds} | OOMKilled={oomKillCount}/{rounds}");
                    continue;
                }

                Console.WriteLine(
                    $"  * {mode,-26}: Survived={survivedCount}/{rounds} (OOMKill={oomKillCount}, OOMEx={totalOomEx})"
                    + $" | MedPeakRSS={Median(alive.Select(x => ToMiB(x.ChurnPeakRssBytes))),6:F1}MiB"
                    + $" | MedShrinkRSS={Median(alive.Select(x => ToMiB(x.PostShrinkSteadyRssBytes))),6:F1}MiB"
                    + $" | MedP99={Median(alive.Select(x => x.P99Us)),8:F1}us (P999={Median(alive.Select(x => x.P999Us)),9:F1}us)"
                    + $" | MedPause={Median(alive.Select(x => x.GcPauseMs)),7:F2}ms"
                    + $" | MedCPU={Median(alive.Select(x => x.TotalCpuMs)),7:F1}ms");
            }

            Console.WriteLine();
        }

        return 0;
    }

    private static WorkerReport SpawnCgroupWorker(string dllPath, string scenario, string mode, int memoryMaxMib)
    {
        long containerBytes = (long)memoryMaxMib * 1024L * 1024L;
        ProcessStartInfo psi = new("systemd-run")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("--user");
        psi.ArgumentList.Add("--scope");
        psi.ArgumentList.Add("--quiet");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add($"MemoryMax={memoryMaxMib}M");
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add("MemorySwapMax=0");
        psi.ArgumentList.Add("dotnet");
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--container-cache-worker");
        psi.ArgumentList.Add("--scenario");
        psi.ArgumentList.Add(scenario);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add("--memory-max-mib");
        psi.ArgumentList.Add(memoryMaxMib.ToString(CultureInfo.InvariantCulture));

        psi.Environment["DOTNET_gcServer"] = "1";
        JitTierRecord.PropagateToChild(psi, $"{scenario}-{mode}-{memoryMaxMib}M");

        if (mode.EndsWith("HardLimit75", StringComparison.Ordinal))
        {
            psi.Environment["DOTNET_GCHeapHardLimit"] = ((containerBytes * 75L) / 100L).ToString("X", CultureInfo.InvariantCulture);
        }
        else if (mode.EndsWith("HardLimit85", StringComparison.Ordinal))
        {
            psi.Environment["DOTNET_GCHeapHardLimit"] = ((containerBytes * 85L) / 100L).ToString("X", CultureInfo.InvariantCulture);
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start systemd-run worker.");
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();

        if (p.ExitCode != 0)
        {
            string firstErr = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
            if (!string.IsNullOrEmpty(firstErr))
            {
                Console.WriteLine($"    [Worker {scenario}/{mode} exit={p.ExitCode}]: {firstErr}");
            }

            bool oomKilled = p.ExitCode is 137 or 9
                || stderr.Contains("Killed", StringComparison.OrdinalIgnoreCase)
                || stderr.Contains("oom-kill", StringComparison.OrdinalIgnoreCase);
            return new WorkerReport(
                Scenario: scenario,
                Mode: mode,
                Survived: false,
                ExitCode: p.ExitCode,
                OomKilled: oomKilled,
                OutOfMemoryExceptions: stderr.Contains("OutOfMemoryException", StringComparison.Ordinal) ? 1 : 0,
                CgroupMemoryMaxBytes: containerBytes,
                GrowRssBytes: 0,
                GrowCgroupBytes: 0,
                ChurnPeakRssBytes: containerBytes,
                ChurnPeakCgroupBytes: containerBytes,
                PostShrinkImmediateRssBytes: 0,
                PostShrinkImmediateCgroupBytes: 0,
                PostShrinkSteadyRssBytes: 0,
                PostShrinkSteadyCgroupBytes: 0,
                TotalCpuMs: 0,
                TotalWallMs: 0,
                P50Us: 0,
                P95Us: 0,
                P99Us: 0,
                P999Us: 0,
                MaxUs: 0,
                GcPauseMs: 0,
                Gen0: 0,
                Gen1: 0,
                Gen2: 0,
                Checksum: 0,
                LoadAfter: ReadLoadAvg());
        }

        string? jsonLine = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        if (jsonLine is null)
        {
            throw new InvalidOperationException($"Worker {scenario}/{mode} exited 0 with no JSON: {stdout}\n{stderr}");
        }

        return JsonSerializer.Deserialize<WorkerReport>(jsonLine)
            ?? throw new InvalidOperationException($"Failed to parse worker JSON: {jsonLine}");
    }

    private static double ToMiB(long bytes) => bytes / (1024.0 * 1024.0);

    private static double Percentile(ReadOnlySpan<double> sorted, double p)
    {
        if (sorted.IsEmpty)
        {
            return 0;
        }

        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] arr = values.ToArray();
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return (arr.Length & 1) == 1 ? arr[mid] : 0.5 * (arr[mid - 1] + arr[mid]);
    }

    private static long ReadProcessRssBytes()
    {
        try
        {
            if (File.Exists("/proc/self/statm"))
            {
                string[] parts = File.ReadAllText("/proc/self/statm").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out long pages))
                {
                    return pages * Environment.SystemPageSize;
                }
            }
        }
        catch (IOException)
        {
        }

        using Process p = Process.GetCurrentProcess();
        return p.WorkingSet64;
    }

    private static string? GetCurrentCgroupV2Directory()
    {
        try
        {
            if (!File.Exists("/proc/self/cgroup"))
            {
                return null;
            }

            foreach (string line in File.ReadAllLines("/proc/self/cgroup"))
            {
                if (line.StartsWith("0::", StringComparison.Ordinal))
                {
                    string rel = line.Substring(3).Trim().TrimStart('/');
                    string dir = string.IsNullOrEmpty(rel) ? "/sys/fs/cgroup" : Path.Combine("/sys/fs/cgroup", rel);
                    if (Directory.Exists(dir))
                    {
                        return dir;
                    }
                }
            }
        }
        catch (IOException)
        {
        }

        return Directory.Exists("/sys/fs/cgroup") ? "/sys/fs/cgroup" : null;
    }

    private static long ReadCurrentCgroupMemoryMax()
    {
        string? dir = GetCurrentCgroupV2Directory();
        if (dir is null)
        {
            return -1;
        }

        long minLimit = long.MaxValue;
        string? cur = dir;
        while (!string.IsNullOrEmpty(cur) && cur.StartsWith("/sys/fs/cgroup", StringComparison.Ordinal))
        {
            string maxFile = Path.Combine(cur, "memory.max");
            if (File.Exists(maxFile))
            {
                string raw = File.ReadAllText(maxFile).Trim();
                if (!string.Equals(raw, "max", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(raw, CultureInfo.InvariantCulture, out long val)
                    && val > 0
                    && val < minLimit)
                {
                    minLimit = val;
                }
            }

            if (string.Equals(cur, "/sys/fs/cgroup", StringComparison.Ordinal))
            {
                break;
            }

            cur = Path.GetDirectoryName(cur);
        }

        return minLimit == long.MaxValue ? -1 : minLimit;
    }

    private static long ReadCurrentCgroupMemoryCurrent()
    {
        string? dir = GetCurrentCgroupV2Directory();
        if (dir is null)
        {
            return 0;
        }

        string curFile = Path.Combine(dir, "memory.current");
        if (File.Exists(curFile)
            && long.TryParse(File.ReadAllText(curFile).Trim(), CultureInfo.InvariantCulture, out long val))
        {
            return val;
        }

        return 0;
    }

    private static string ReadLoadAvg()
    {
        try
        {
            return File.Exists("/proc/loadavg")
                ? string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3))
                : "n/a";
        }
        catch (IOException)
        {
            return "n/a";
        }
    }
}
