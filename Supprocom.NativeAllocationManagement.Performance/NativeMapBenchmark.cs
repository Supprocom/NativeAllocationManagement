#pragma warning disable CA1051, CA1303, CA1812, CA5394, HLQ005, HLQ012, HLQ013
using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static unsafe class NativeMapBenchmark
{
    private const int TextKeyWidth = 16; // Exact 16-byte UTF-8 symbol: "SYM-00000000USDT"

    internal sealed record WorkerReport(
        string Scenario,
        string Mode,
        bool ServerGc,
        int EntryCount,
        int BatchCount,
        double InsertWallMs,
        double InsertCpuMs,
        double LookupWallMs,
        double LookupCpuMs,
        double LookupByIdCpuMs,
        double RemoveWallMs,
        double RemoveCpuMs,
        double TotalCpuMs,
        long LookupChecksum,
        long FinalChecksum,
        long GcHeapBytes,
        long NativeBytes,
        long WorkingSetBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        double GcPauseMs,
        string LoadBefore,
        string LoadAfter);

    internal static int RunWorker(string[] args)
    {
        string scenario = "Long10K";
        string mode = "NativeMap";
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
        }

        // Warmup Tier-1 JIT before timed measurement.
        WarmupScenario(scenario, mode);

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        WorkerReport report = ExecuteScenario(scenario, mode);
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }

    private static void WarmupScenario(string scenario, string mode)
    {
        if (scenario.StartsWith("Long", StringComparison.Ordinal))
        {
            for (int i = 0; i < 3; i++)
            {
                _ = RunLongScenario("Warmup", mode, count: 2_048, reps: 4);
            }
        }
        else if (scenario.StartsWith("Text", StringComparison.Ordinal))
        {
            for (int i = 0; i < 3; i++)
            {
                _ = RunTextScenario("Warmup", mode, count: 2_048, reps: 4);
            }
        }
        else
        {
            for (int i = 0; i < 2; i++)
            {
                _ = RunScratchScenario("Warmup", mode, batches: 32, entriesPerBatch: 512);
            }
        }
    }

    private static WorkerReport ExecuteScenario(string scenario, string mode) => scenario switch
    {
        "Long10K" => RunLongScenario(scenario, mode, count: 10_000, reps: 200),
        "Long250K" => RunLongScenario(scenario, mode, count: 250_000, reps: 8),
        "Long10M" => RunLongScenario(scenario, mode, count: 10_000_000, reps: 1),
        "Text10K" => RunTextScenario(scenario, mode, count: 10_000, reps: 100),
        "Text250K" => RunTextScenario(scenario, mode, count: 250_000, reps: 4),
        "Text10M" => RunTextScenario(scenario, mode, count: 10_000_000, reps: 1),
        "Scratch" => RunScratchScenario(scenario, mode, batches: 4_000, entriesPerBatch: 1_024),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown scenario."),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long MakeLongKey(int i) =>
        unchecked((long)((ulong)(uint)i * 0x9E37_79B9_7F4A_7C15UL) ^ 0x517C_C1B7_2722_0A95L);

    private static WorkerReport RunLongScenario(string scenario, string mode, int count, int reps)
    {
        long* keys = (long*)NativeMemory.Alloc((nuint)count * sizeof(long));
        long* probeKeys = (long*)NativeMemory.Alloc((nuint)count * sizeof(long));
        try
        {
            for (int i = 0; i < count; i++)
            {
                keys[i] = MakeLongKey(i);
            }

            // Scrambled lookup permutation so lookups are not sequential in insertion order.
            for (int i = 0; i < count; i++)
            {
                int perm = (int)(((long)i * 7919L + 104729L) % count);
                probeKeys[i] = keys[perm];
            }

            using Process proc = Process.GetCurrentProcess();
            string loadBefore = ReadLoadAvg();
            long baseNative = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            TimeSpan pauseBefore = GC.GetTotalPauseDuration();

            double insertWallMs = 0;
            double insertCpuMs = 0;
            double lookupWallMs = 0;
            double lookupCpuMs = 0;
            double removeWallMs = 0;
            double removeCpuMs = 0;
            long lookupChecksum = 0;
            long finalChecksum = 0;
            long peakGcBytes = 0;
            long peakNativeBytes = 0;

            if (string.Equals(mode, "NativeMap", StringComparison.Ordinal))
            {
                for (int r = 0; r < reps; r++)
                {
                    using NativeMap<long, long> map = new(capacity: count);

                    TimeSpan c0 = proc.TotalProcessorTime;
                    long w0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        map[keys[i]] = (i * 3L) + 1L;
                    }

                    insertWallMs += Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                    insertCpuMs += (proc.TotalProcessorTime - c0).TotalMilliseconds;

                    if (r == reps - 1)
                    {
                        peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);
                        peakNativeBytes = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNative);
                    }

                    TimeSpan c1 = proc.TotalProcessorTime;
                    long w1 = Stopwatch.GetTimestamp();
                    long lSum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (map.TryGetValue(probeKeys[i], out long v))
                        {
                            lSum += v;
                        }
                    }

                    lookupWallMs += Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                    lookupCpuMs += (proc.TotalProcessorTime - c1).TotalMilliseconds;
                    lookupChecksum = lSum;

                    TimeSpan c2 = proc.TotalProcessorTime;
                    long w2 = Stopwatch.GetTimestamp();
                    long rSum = 0;
                    for (int i = 0; i < count; i += 2)
                    {
                        if (map.Remove(keys[i], out long removed))
                        {
                            rSum += removed;
                        }
                    }

                    for (int i = 1; i < count; i += 2)
                    {
                        if (map.TryGetValue(keys[i], out long kept))
                        {
                            rSum ^= kept;
                        }
                    }

                    removeWallMs += Stopwatch.GetElapsedTime(w2).TotalMilliseconds;
                    removeCpuMs += (proc.TotalProcessorTime - c2).TotalMilliseconds;
                    finalChecksum = rSum + map.Count;
                }
            }
            else if (string.Equals(mode, "Dictionary", StringComparison.Ordinal))
            {
                for (int r = 0; r < reps; r++)
                {
                    Dictionary<long, long> dict = new(capacity: count);

                    TimeSpan c0 = proc.TotalProcessorTime;
                    long w0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        dict[keys[i]] = (i * 3L) + 1L;
                    }

                    insertWallMs += Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                    insertCpuMs += (proc.TotalProcessorTime - c0).TotalMilliseconds;

                    if (r == reps - 1)
                    {
                        peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);
                    }

                    TimeSpan c1 = proc.TotalProcessorTime;
                    long w1 = Stopwatch.GetTimestamp();
                    long lSum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (dict.TryGetValue(probeKeys[i], out long v))
                        {
                            lSum += v;
                        }
                    }

                    lookupWallMs += Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                    lookupCpuMs += (proc.TotalProcessorTime - c1).TotalMilliseconds;
                    lookupChecksum = lSum;

                    TimeSpan c2 = proc.TotalProcessorTime;
                    long w2 = Stopwatch.GetTimestamp();
                    long rSum = 0;
                    for (int i = 0; i < count; i += 2)
                    {
                        if (dict.Remove(keys[i], out long removed))
                        {
                            rSum += removed;
                        }
                    }

                    for (int i = 1; i < count; i += 2)
                    {
                        if (dict.TryGetValue(keys[i], out long kept))
                        {
                            rSum ^= kept;
                        }
                    }

                    removeWallMs += Stopwatch.GetElapsedTime(w2).TotalMilliseconds;
                    removeCpuMs += (proc.TotalProcessorTime - c2).TotalMilliseconds;
                    finalChecksum = rSum + dict.Count;
                }
            }
            else if (string.Equals(mode, "FrozenDictionary", StringComparison.Ordinal))
            {
                // Build FrozenDictionary once for 10M (or once before reps for 10K lookup comparison), timing build as Insert and lookup across reps.
                TimeSpan c0 = proc.TotalProcessorTime;
                long w0 = Stopwatch.GetTimestamp();
                Dictionary<long, long> seed = new(capacity: count);
                for (int i = 0; i < count; i++)
                {
                    seed[keys[i]] = (i * 3L) + 1L;
                }

                FrozenDictionary<long, long> frozen = seed.ToFrozenDictionary();
                seed = null!;
                insertWallMs = Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                insertCpuMs = (proc.TotalProcessorTime - c0).TotalMilliseconds;
                peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);

                TimeSpan c1 = proc.TotalProcessorTime;
                long w1 = Stopwatch.GetTimestamp();
                long lSum = 0;
                for (int r = 0; r < reps; r++)
                {
                    lSum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        if (frozen.TryGetValue(probeKeys[i], out long v))
                        {
                            lSum += v;
                        }
                    }
                }

                lookupWallMs = Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                lookupCpuMs = (proc.TotalProcessorTime - c1).TotalMilliseconds;
                lookupChecksum = lSum;
                finalChecksum = frozen.Count;
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown mode.");
            }

            TimeSpan pauseDelta = GC.GetTotalPauseDuration() - pauseBefore;
            proc.Refresh();
            return new WorkerReport(
                Scenario: scenario,
                Mode: mode,
                ServerGc: GCSettings.IsServerGC,
                EntryCount: count,
                BatchCount: reps,
                InsertWallMs: insertWallMs,
                InsertCpuMs: insertCpuMs,
                LookupWallMs: lookupWallMs,
                LookupCpuMs: lookupCpuMs,
                LookupByIdCpuMs: 0,
                RemoveWallMs: removeWallMs,
                RemoveCpuMs: removeCpuMs,
                TotalCpuMs: insertCpuMs + lookupCpuMs + removeCpuMs,
                LookupChecksum: lookupChecksum,
                FinalChecksum: finalChecksum,
                GcHeapBytes: peakGcBytes,
                NativeBytes: peakNativeBytes,
                WorkingSetBytes: proc.WorkingSet64,
                Gen0: GC.CollectionCount(0) - g0Before,
                Gen1: GC.CollectionCount(1) - g1Before,
                Gen2: GC.CollectionCount(2) - g2Before,
                GcPauseMs: pauseDelta.TotalMilliseconds,
                LoadBefore: loadBefore,
                LoadAfter: ReadLoadAvg());
        }
        finally
        {
            NativeMemory.Free(probeKeys);
            NativeMemory.Free(keys);
        }
    }

    private static void WriteTextKey(byte* dst, int index)
    {
        // Exact 16-byte ASCII/UTF-8 symbol: "SYM-" + 8 hex digits + "USDT"
        dst[0] = (byte)'S';
        dst[1] = (byte)'Y';
        dst[2] = (byte)'M';
        dst[3] = (byte)'-';
        uint mixed = (uint)index * 2654435761u;
        ReadOnlySpan<byte> hex = "0123456789ABCDEF"u8;
        for (int shift = 28, pos = 4; shift >= 0; shift -= 4, pos++)
        {
            dst[pos] = hex[(int)((mixed >> shift) & 0xFu)];
        }

        dst[12] = (byte)'U';
        dst[13] = (byte)'S';
        dst[14] = (byte)'D';
        dst[15] = (byte)'T';
    }

    private static WorkerReport RunTextScenario(string scenario, string mode, int count, int reps)
    {
        byte* rawKeys = (byte*)NativeMemory.Alloc((nuint)((long)count * TextKeyWidth));
        int* probeIndices = (int*)NativeMemory.Alloc((nuint)count * sizeof(int));
        try
        {
            for (int i = 0; i < count; i++)
            {
                WriteTextKey(rawKeys + ((long)i * TextKeyWidth), i);
            }

            for (int i = 0; i < count; i++)
            {
                probeIndices[i] = (int)(((long)i * 7919L + 104729L) % count);
            }

            using Process proc = Process.GetCurrentProcess();
            string loadBefore = ReadLoadAvg();
            long baseNative = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            int g0Before = GC.CollectionCount(0);
            int g1Before = GC.CollectionCount(1);
            int g2Before = GC.CollectionCount(2);
            TimeSpan pauseBefore = GC.GetTotalPauseDuration();

            double insertWallMs = 0;
            double insertCpuMs = 0;
            double lookupWallMs = 0;
            double lookupCpuMs = 0;
            double lookupByIdCpuMs = 0;
            double removeWallMs = 0;
            double removeCpuMs = 0;
            long lookupChecksum = 0;
            long finalChecksum = 0;
            long peakGcBytes = 0;
            long peakNativeBytes = 0;

            if (string.Equals(mode, "NativeMapUtf8", StringComparison.Ordinal))
            {
                NativeUtf8Id* internedIds = (NativeUtf8Id*)NativeMemory.Alloc((nuint)count * (nuint)sizeof(NativeUtf8Id));
                try
                {
                    for (int r = 0; r < reps; r++)
                    {
                        using NativeUtf8Table symbols = new(initialCapacity: count);
                        using NativeMap<NativeUtf8Id, int> map = new(symbols, capacity: count);

                        TimeSpan c0 = proc.TotalProcessorTime;
                        long w0 = Stopwatch.GetTimestamp();
                        for (int i = 0; i < count; i++)
                        {
                            ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                            NativeUtf8Id id = symbols.Add(utf8);
                            internedIds[i] = id;
                            map[id] = (i * 3) + 1;
                        }

                        insertWallMs += Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                        insertCpuMs += (proc.TotalProcessorTime - c0).TotalMilliseconds;

                        if (r == reps - 1)
                        {
                            peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);
                            peakNativeBytes = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNative);
                        }

                        // 1. Lookup by raw ReadOnlySpan<byte> (zero string allocation).
                        TimeSpan c1 = proc.TotalProcessorTime;
                        long w1 = Stopwatch.GetTimestamp();
                        long lSum = 0;
                        for (int i = 0; i < count; i++)
                        {
                            int idx = probeIndices[i];
                            ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)idx * TextKeyWidth), TextKeyWidth);
                            if (map.TryGetValue(utf8, out int v))
                            {
                                lSum += v;
                            }
                        }

                        lookupWallMs += Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                        lookupCpuMs += (proc.TotalProcessorTime - c1).TotalMilliseconds;
                        lookupChecksum = lSum;

                        // 2. Lookup by NativeUtf8Id directly (zero byte hashing / interning lookup).
                        TimeSpan cId = proc.TotalProcessorTime;
                        long idSum = 0;
                        for (int i = 0; i < count; i++)
                        {
                            int idx = probeIndices[i];
                            if (map.TryGetValue(internedIds[idx], out int v))
                            {
                                idSum += v;
                            }
                        }

                        lookupByIdCpuMs += (proc.TotalProcessorTime - cId).TotalMilliseconds;
                        if (idSum != lSum)
                        {
                            throw new InvalidOperationException("NativeUtf8Id lookup checksum mismatch.");
                        }

                        // 3. Remove 50% by raw ReadOnlySpan<byte> + verify remaining 50%.
                        TimeSpan c2 = proc.TotalProcessorTime;
                        long w2 = Stopwatch.GetTimestamp();
                        long rSum = 0;
                        for (int i = 0; i < count; i += 2)
                        {
                            ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                            if (map.Remove(utf8))
                            {
                                rSum += (i * 3) + 1;
                            }
                        }

                        for (int i = 1; i < count; i += 2)
                        {
                            ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                            if (map.TryGetValue(utf8, out int kept))
                            {
                                rSum ^= kept;
                            }
                        }

                        removeWallMs += Stopwatch.GetElapsedTime(w2).TotalMilliseconds;
                        removeCpuMs += (proc.TotalProcessorTime - c2).TotalMilliseconds;
                        finalChecksum = rSum + map.Count;
                    }
                }
                finally
                {
                    NativeMemory.Free(internedIds);
                }
            }
            else if (string.Equals(mode, "DictionaryUtf8Alt", StringComparison.Ordinal))
            {
                Span<char> charBuf = stackalloc char[TextKeyWidth];
                for (int r = 0; r < reps; r++)
                {
                    Dictionary<string, int> dict = new(capacity: count, StringComparer.Ordinal);
                    Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> alt = dict.GetAlternateLookup<ReadOnlySpan<char>>();

                    TimeSpan c0 = proc.TotalProcessorTime;
                    long w0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                        int charsWritten = Encoding.UTF8.GetChars(utf8, charBuf);
                        alt[charBuf.Slice(0, charsWritten)] = (i * 3) + 1;
                    }

                    insertWallMs += Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                    insertCpuMs += (proc.TotalProcessorTime - c0).TotalMilliseconds;

                    if (r == reps - 1)
                    {
                        peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);
                    }

                    TimeSpan c1 = proc.TotalProcessorTime;
                    long w1 = Stopwatch.GetTimestamp();
                    long lSum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int idx = probeIndices[i];
                        ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)idx * TextKeyWidth), TextKeyWidth);
                        int charsWritten = Encoding.UTF8.GetChars(utf8, charBuf);
                        if (alt.TryGetValue(charBuf.Slice(0, charsWritten), out int v))
                        {
                            lSum += v;
                        }
                    }

                    lookupWallMs += Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                    lookupCpuMs += (proc.TotalProcessorTime - c1).TotalMilliseconds;
                    lookupChecksum = lSum;

                    TimeSpan c2 = proc.TotalProcessorTime;
                    long w2 = Stopwatch.GetTimestamp();
                    long rSum = 0;
                    for (int i = 0; i < count; i += 2)
                    {
                        ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                        int charsWritten = Encoding.UTF8.GetChars(utf8, charBuf);
                        if (alt.Remove(charBuf.Slice(0, charsWritten)))
                        {
                            rSum += (i * 3) + 1;
                        }
                    }

                    for (int i = 1; i < count; i += 2)
                    {
                        ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                        int charsWritten = Encoding.UTF8.GetChars(utf8, charBuf);
                        if (alt.TryGetValue(charBuf.Slice(0, charsWritten), out int kept))
                        {
                            rSum ^= kept;
                        }
                    }

                    removeWallMs += Stopwatch.GetElapsedTime(w2).TotalMilliseconds;
                    removeCpuMs += (proc.TotalProcessorTime - c2).TotalMilliseconds;
                    finalChecksum = rSum + dict.Count;
                }
            }
            else if (string.Equals(mode, "FrozenDictionaryText", StringComparison.Ordinal))
            {
                Span<char> charBuf = stackalloc char[TextKeyWidth];
                TimeSpan c0 = proc.TotalProcessorTime;
                long w0 = Stopwatch.GetTimestamp();
                Dictionary<string, int> seed = new(capacity: count, StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)i * TextKeyWidth), TextKeyWidth);
                    seed[Encoding.UTF8.GetString(utf8)] = (i * 3) + 1;
                }

                FrozenDictionary<string, int> frozen = seed.ToFrozenDictionary(StringComparer.Ordinal);
                seed = null!;
                insertWallMs = Stopwatch.GetElapsedTime(w0).TotalMilliseconds;
                insertCpuMs = (proc.TotalProcessorTime - c0).TotalMilliseconds;
                peakGcBytes = GC.GetTotalMemory(forceFullCollection: false);

                FrozenDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> frozenAlt = frozen.GetAlternateLookup<ReadOnlySpan<char>>();
                TimeSpan c1 = proc.TotalProcessorTime;
                long w1 = Stopwatch.GetTimestamp();
                long lSum = 0;
                for (int r = 0; r < reps; r++)
                {
                    lSum = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int idx = probeIndices[i];
                        ReadOnlySpan<byte> utf8 = new(rawKeys + ((long)idx * TextKeyWidth), TextKeyWidth);
                        int charsWritten = Encoding.UTF8.GetChars(utf8, charBuf);
                        if (frozenAlt.TryGetValue(charBuf.Slice(0, charsWritten), out int v))
                        {
                            lSum += v;
                        }
                    }
                }

                lookupWallMs = Stopwatch.GetElapsedTime(w1).TotalMilliseconds;
                lookupCpuMs = (proc.TotalProcessorTime - c1).TotalMilliseconds;
                lookupChecksum = lSum;
                finalChecksum = frozen.Count;
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown mode.");
            }

            TimeSpan pauseDelta = GC.GetTotalPauseDuration() - pauseBefore;
            proc.Refresh();
            return new WorkerReport(
                Scenario: scenario,
                Mode: mode,
                ServerGc: GCSettings.IsServerGC,
                EntryCount: count,
                BatchCount: reps,
                InsertWallMs: insertWallMs,
                InsertCpuMs: insertCpuMs,
                LookupWallMs: lookupWallMs,
                LookupCpuMs: lookupCpuMs,
                LookupByIdCpuMs: lookupByIdCpuMs,
                RemoveWallMs: removeWallMs,
                RemoveCpuMs: removeCpuMs,
                TotalCpuMs: insertCpuMs + lookupCpuMs + removeCpuMs,
                LookupChecksum: lookupChecksum,
                FinalChecksum: finalChecksum,
                GcHeapBytes: peakGcBytes,
                NativeBytes: peakNativeBytes,
                WorkingSetBytes: proc.WorkingSet64,
                Gen0: GC.CollectionCount(0) - g0Before,
                Gen1: GC.CollectionCount(1) - g1Before,
                Gen2: GC.CollectionCount(2) - g2Before,
                GcPauseMs: pauseDelta.TotalMilliseconds,
                LoadBefore: loadBefore,
                LoadAfter: ReadLoadAvg());
        }
        finally
        {
            NativeMemory.Free(probeIndices);
            NativeMemory.Free(rawKeys);
        }
    }

    private static WorkerReport RunScratchScenario(string scenario, string mode, int batches, int entriesPerBatch)
    {
        using Process proc = Process.GetCurrentProcess();
        string loadBefore = ReadLoadAvg();
        long baseNative = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();

        TimeSpan cpuBefore = proc.TotalProcessorTime;
        long wallStart = Stopwatch.GetTimestamp();
        long checksum = 0;
        long peakNativeBytes = 0;

        if (string.Equals(mode, "NativeMapArenaReset", StringComparison.Ordinal))
        {
            using NativeArena arena = new(preAllocateBytes: 256 * 1024);
            for (int b = 0; b < batches; b++)
            {
                using (NativeMap<long, long> map = new(arena, capacity: entriesPerBatch))
                {
                    long batchSalt = (long)b * 131_071L;
                    for (int i = 0; i < entriesPerBatch; i++)
                    {
                        long k = MakeLongKey(i) ^ batchSalt;
                        ref long slot = ref map.GetValueRefOrAddDefault(k, out _);
                        slot += i + 1;
                    }

                    for (int i = 0; i < entriesPerBatch; i++)
                    {
                        long k = MakeLongKey((i * 7) & (entriesPerBatch - 1)) ^ batchSalt;
                        if (map.TryGetValue(k, out long v))
                        {
                            checksum += v;
                        }
                    }

                    if (b == 0)
                    {
                        peakNativeBytes = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNative);
                    }
                }

                arena.Reset();
            }
        }
        else if (string.Equals(mode, "NativeMapClearReuse", StringComparison.Ordinal))
        {
            using NativeMap<long, long> map = new(capacity: entriesPerBatch);
            for (int b = 0; b < batches; b++)
            {
                long batchSalt = (long)b * 131_071L;
                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey(i) ^ batchSalt;
                    ref long slot = ref map.GetValueRefOrAddDefault(k, out _);
                    slot += i + 1;
                }

                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey((i * 7) & (entriesPerBatch - 1)) ^ batchSalt;
                    if (map.TryGetValue(k, out long v))
                    {
                        checksum += v;
                    }
                }

                if (b == 0)
                {
                    peakNativeBytes = Math.Max(0, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes - baseNative);
                }

                map.Clear();
            }
        }
        else if (string.Equals(mode, "DictionaryClearReuse", StringComparison.Ordinal))
        {
            Dictionary<long, long> dict = new(capacity: entriesPerBatch);
            for (int b = 0; b < batches; b++)
            {
                long batchSalt = (long)b * 131_071L;
                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey(i) ^ batchSalt;
                    ref long slot = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, k, out _);
                    slot += i + 1;
                }

                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey((i * 7) & (entriesPerBatch - 1)) ^ batchSalt;
                    if (dict.TryGetValue(k, out long v))
                    {
                        checksum += v;
                    }
                }

                dict.Clear();
            }
        }
        else if (string.Equals(mode, "DictionaryNewPerBatch", StringComparison.Ordinal))
        {
            for (int b = 0; b < batches; b++)
            {
                Dictionary<long, long> dict = new(capacity: entriesPerBatch);
                long batchSalt = (long)b * 131_071L;
                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey(i) ^ batchSalt;
                    ref long slot = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, k, out _);
                    slot += i + 1;
                }

                for (int i = 0; i < entriesPerBatch; i++)
                {
                    long k = MakeLongKey((i * 7) & (entriesPerBatch - 1)) ^ batchSalt;
                    if (dict.TryGetValue(k, out long v))
                    {
                        checksum += v;
                    }
                }
            }
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown scratch mode.");
        }

        double totalWallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
        double totalCpuMs = (proc.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        long gcHeapBytes = GC.GetTotalMemory(forceFullCollection: false);
        TimeSpan pauseDelta = GC.GetTotalPauseDuration() - pauseBefore;
        proc.Refresh();

        return new WorkerReport(
            Scenario: scenario,
            Mode: mode,
            ServerGc: GCSettings.IsServerGC,
            EntryCount: entriesPerBatch,
            BatchCount: batches,
            InsertWallMs: totalWallMs,
            InsertCpuMs: totalCpuMs,
            LookupWallMs: 0,
            LookupCpuMs: 0,
            LookupByIdCpuMs: 0,
            RemoveWallMs: 0,
            RemoveCpuMs: 0,
            TotalCpuMs: totalCpuMs,
            LookupChecksum: checksum,
            FinalChecksum: checksum,
            GcHeapBytes: gcHeapBytes,
            NativeBytes: peakNativeBytes,
            WorkingSetBytes: proc.WorkingSet64,
            Gen0: GC.CollectionCount(0) - g0Before,
            Gen1: GC.CollectionCount(1) - g1Before,
            Gen2: GC.CollectionCount(2) - g2Before,
            GcPauseMs: pauseDelta.TotalMilliseconds,
            LoadBefore: loadBefore,
            LoadAfter: ReadLoadAvg());
    }

    internal static int Run(string[] args)
    {
        int rounds = 5;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--rounds", StringComparison.Ordinal))
            {
                rounds = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        string dllPath = typeof(NativeMapBenchmark).Assembly.Location;
        Console.WriteLine($"# NativeMap<TKey, TValue> Benchmark Gate (Rounds={rounds})");
        Console.WriteLine($"# TimestampUtc={DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"# InitialLoadAvg={ReadLoadAvg()}");
        Console.WriteLine();

        (string Scenario, string[] Modes)[] suite =
        [
            ("Long10K", ["NativeMap", "Dictionary", "FrozenDictionary"]),
            ("Long250K", ["NativeMap", "Dictionary", "FrozenDictionary"]),
            ("Long10M", ["NativeMap", "Dictionary", "FrozenDictionary"]),
            ("Text10K", ["NativeMapUtf8", "DictionaryUtf8Alt", "FrozenDictionaryText"]),
            ("Text250K", ["NativeMapUtf8", "DictionaryUtf8Alt", "FrozenDictionaryText"]),
            ("Text10M", ["NativeMapUtf8", "DictionaryUtf8Alt", "FrozenDictionaryText"]),
            ("Scratch", ["NativeMapArenaReset", "NativeMapClearReuse", "DictionaryClearReuse", "DictionaryNewPerBatch"]),
        ];

        foreach (bool serverGc in new[] { false, true })
        {
            string gcLabel = serverGc ? "ServerGC" : "WorkstationGC";
            Console.WriteLine($"================================================================================");
            Console.WriteLine($"## GC Mode: {gcLabel} (DOTNET_gcServer={(serverGc ? "1" : "0")})");
            Console.WriteLine($"================================================================================");

            foreach ((string scenario, string[] modes) in suite)
            {
                Console.WriteLine($"### Scenario: {scenario}");
                Dictionary<string, List<WorkerReport>> results = [];
                foreach (string m in modes)
                {
                    results[m] = [];
                }

                for (int r = 0; r < rounds; r++)
                {
                    // Rotate starting order on odd/even rounds to cancel drift.
                    for (int mi = 0; mi < modes.Length; mi++)
                    {
                        string mode = modes[(mi + r) % modes.Length];
                        WorkerReport rep = SpawnWorker(dllPath, scenario, mode, serverGc);
                        results[mode].Add(rep);
                        Console.WriteLine(
                            $"  [Round {r + 1}/{rounds}] {mode,-22} | InsCPU={rep.InsertCpuMs,8:F2}ms | LkpCPU={rep.LookupCpuMs,8:F2}ms"
                            + (rep.LookupByIdCpuMs > 0 ? $" (ById={rep.LookupByIdCpuMs,7:F2}ms)" : string.Empty)
                            + $" | RemCPU={rep.RemoveCpuMs,8:F2}ms | TotCPU={rep.TotalCpuMs,8:F2}ms"
                            + $" | GCHeap={rep.GcHeapBytes / (1024.0 * 1024.0),7:F1}MiB | Native={rep.NativeBytes / (1024.0 * 1024.0),7:F1}MiB"
                            + $" | Pause={rep.GcPauseMs,6:F2}ms (G0={rep.Gen0},G1={rep.Gen1},G2={rep.Gen2}) | load={rep.LoadAfter}");
                    }
                }

                // Verify lookup checksum parity across all modes in this scenario.
                long expectedLookup = results[modes[0]][0].LookupChecksum;
                foreach (string mode in modes)
                {
                    foreach (WorkerReport rep in results[mode])
                    {
                        if (rep.LookupChecksum != expectedLookup)
                        {
                            throw new InvalidOperationException(
                                $"LookupChecksum mismatch in {scenario}/{mode}: expected {expectedLookup}, got {rep.LookupChecksum}.");
                        }
                    }
                }

                // Verify post-remove checksum parity between mutable map modes (modes[0] vs modes[1]) on non-scratch scenarios.
                if (!string.Equals(scenario, "Scratch", StringComparison.Ordinal))
                {
                    long expectedFinal = results[modes[0]][0].FinalChecksum;
                    foreach (WorkerReport rep in results[modes[1]])
                    {
                        if (rep.FinalChecksum != expectedFinal)
                        {
                            throw new InvalidOperationException(
                                $"FinalChecksum mismatch in {scenario}/{modes[1]}: expected {expectedFinal}, got {rep.FinalChecksum}.");
                        }
                    }
                }

                PrintSummary(scenario, modes, results, rounds);
                Console.WriteLine();
            }
        }

        return 0;
    }

    private static void PrintSummary(
        string scenario,
        string[] modes,
        Dictionary<string, List<WorkerReport>> results,
        int rounds)
    {
        Console.WriteLine($"  --- Summary ({scenario}) ---");
        foreach (string mode in modes)
        {
            List<WorkerReport> list = results[mode];
            double medIns = Median(list.Select(x => x.InsertCpuMs));
            double minIns = list.Min(x => x.InsertCpuMs);
            double medLkp = Median(list.Select(x => x.LookupCpuMs));
            double minLkp = list.Min(x => x.LookupCpuMs);
            double medById = Median(list.Select(x => x.LookupByIdCpuMs));
            double medRem = Median(list.Select(x => x.RemoveCpuMs));
            double medTot = Median(list.Select(x => x.TotalCpuMs));
            double minTot = list.Min(x => x.TotalCpuMs);
            double medHeapMiB = Median(list.Select(x => x.GcHeapBytes / (1024.0 * 1024.0)));
            double medNatMiB = Median(list.Select(x => x.NativeBytes / (1024.0 * 1024.0)));
            double medPause = Median(list.Select(x => x.GcPauseMs));

            Console.WriteLine(
                $"  * {mode,-22}: MedInsCPU={medIns,8:F2}ms (min {minIns,7:F2}) | MedLkpCPU={medLkp,8:F2}ms (min {minLkp,7:F2})"
                + (medById > 0 ? $" | MedByIdCPU={medById,7:F2}ms" : string.Empty)
                + $" | MedRemCPU={medRem,8:F2}ms | MedTotCPU={medTot,8:F2}ms (min {minTot,7:F2})"
                + $" | MedGCHeap={medHeapMiB,7:F1}MiB | MedNative={medNatMiB,7:F1}MiB | MedPause={medPause,6:F2}ms");
        }

        if (string.Equals(scenario, "Scratch", StringComparison.Ordinal))
        {
            List<WorkerReport> arenaList = results["NativeMapArenaReset"];
            List<WorkerReport> clearList = results["NativeMapClearReuse"];
            List<WorkerReport> dictClearList = results["DictionaryClearReuse"];
            List<WorkerReport> dictNewList = results["DictionaryNewPerBatch"];

            double[] arenaVsDictClear = new double[rounds];
            double[] clearVsDictClear = new double[rounds];
            double[] arenaVsDictNew = new double[rounds];
            for (int r = 0; r < rounds; r++)
            {
                arenaVsDictClear[r] = arenaList[r].TotalCpuMs / dictClearList[r].TotalCpuMs;
                clearVsDictClear[r] = clearList[r].TotalCpuMs / dictClearList[r].TotalCpuMs;
                arenaVsDictNew[r] = arenaList[r].TotalCpuMs / dictNewList[r].TotalCpuMs;
            }

            Console.WriteLine(
                $"  * Per-pair CPU ratios: ArenaReset/DictClear med={Median(arenaVsDictClear):F4}x (min={arenaVsDictClear.Min():F4}x)"
                + $" | MapClear/DictClear med={Median(clearVsDictClear):F4}x (min={clearVsDictClear.Min():F4}x)"
                + $" | ArenaReset/DictNew med={Median(arenaVsDictNew):F4}x (min={arenaVsDictNew.Min():F4}x)");
        }
        else
        {
            List<WorkerReport> namList = results[modes[0]];
            List<WorkerReport> dictList = results[modes[1]];
            List<WorkerReport> frozenList = results[modes[2]];

            double[] lkpVsDict = new double[rounds];
            double[] lkpVsFrozen = new double[rounds];
            double[] totVsDict = new double[rounds];
            for (int r = 0; r < rounds; r++)
            {
                lkpVsDict[r] = namList[r].LookupCpuMs / dictList[r].LookupCpuMs;
                lkpVsFrozen[r] = namList[r].LookupCpuMs / frozenList[r].LookupCpuMs;
                totVsDict[r] = namList[r].TotalCpuMs / dictList[r].TotalCpuMs;
            }

            Console.WriteLine(
                $"  * Per-pair CPU ratios: Lookup NAM/Dict med={Median(lkpVsDict):F4}x (min={lkpVsDict.Min():F4}x)"
                + $" | Lookup NAM/Frozen med={Median(lkpVsFrozen):F4}x (min={lkpVsFrozen.Min():F4}x)"
                + $" | Total NAM/Dict med={Median(totVsDict):F4}x (min={totVsDict.Min():F4}x)");
        }
    }

    private static WorkerReport SpawnWorker(string dllPath, string scenario, string mode, bool serverGc)
    {
        ProcessStartInfo psi = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--native-map-worker");
        psi.ArgumentList.Add("--scenario");
        psi.ArgumentList.Add(scenario);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(mode);
        psi.Environment["DOTNET_gcServer"] = serverGc ? "1" : "0";
        psi.Environment["DOTNET_TieredPGO"] = "1";

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker.");
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"Worker {scenario}/{mode} failed (exit {p.ExitCode}): {stderr}\n{stdout}");
        }

        string? jsonLine = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('{'));
        if (jsonLine is null)
        {
            throw new InvalidOperationException($"Worker {scenario}/{mode} produced no JSON output: {stdout}");
        }

        return JsonSerializer.Deserialize<WorkerReport>(jsonLine)
            ?? throw new InvalidOperationException($"Failed to deserialize worker output: {jsonLine}");
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] arr = values.ToArray();
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return (arr.Length & 1) == 1 ? arr[mid] : 0.5 * (arr[mid - 1] + arr[mid]);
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
