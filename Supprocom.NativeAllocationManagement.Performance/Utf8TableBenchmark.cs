#pragma warning disable CA1051, CA1303, CA1812, HLQ005, HLQ012, HLQ013
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static unsafe class Utf8TableBenchmark
{
    private const int DistinctSymbols = 4_096;
    private const int DistinctVenues = 64;
    private const int DistinctTags = 524_288;
    private const int RowByteWidth = 64; // Exact 64 bytes/row -> 16,777,216 rows = 1,073,741,824 bytes (1.00 GiB).

    internal sealed record WorkerReport(
        string Mode,
        bool ServerGc,
        long CsvBytes,
        int RowCount,
        int DistinctInterned,
        double ParseWallMs,
        double ParseCpuMs,
        long Checksum,
        long GcHeapBytes,
        long NativeOutstandingBytes,
        long WorkingSetBytes,
        int Gen0,
        int Gen1,
        int Gen2,
        double GcPauseMs,
        string LoadBefore,
        string LoadAfter);

    [StructLayout(LayoutKind.Sequential)]
    private struct ManagedRow
    {
        public int SymbolId;
        public int VenueId;
        public int TagId;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRow
    {
        public NativeUtf8Id SymbolId;
        public NativeUtf8Id VenueId;
        public NativeUtf8Id TagId;
        public long Value;
    }

    internal static int RunWorker(string[] args)
    {
        string mode = "NativeUtf8Table";
        long csvBytes = 1L << 30;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--mode", StringComparison.Ordinal))
            {
                mode = args[i + 1];
            }
            else if (string.Equals(args[i], "--csv-bytes", StringComparison.Ordinal))
            {
                csvBytes = long.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        int rowCount = checked((int)(csvBytes / RowByteWidth));
        long actualBytes = (long)rowCount * RowByteWidth;

        // Warmup on 4,096 rows so Tier-1 FullOpts JIT compiles all parse & intern methods before timing.
        byte* warmupBuf = (byte*)NativeMemory.Alloc((nuint)(4_096 * RowByteWidth));
        try
        {
            GenerateCsvBuffer(warmupBuf, 4_096);
            for (int w = 0; w < 4; w++)
            {
                _ = ExecuteMode(mode, warmupBuf, 4_096, warmupOnly: true);
            }
        }
        finally
        {
            NativeMemory.Free(warmupBuf);
        }

        byte* csvBuf = (byte*)NativeMemory.Alloc(checked((nuint)actualBytes));
        try
        {
            GenerateCsvBuffer(csvBuf, rowCount);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            WorkerReport report = ExecuteMode(mode, csvBuf, rowCount, warmupOnly: false);
            Console.WriteLine(JsonSerializer.Serialize(report));
            return 0;
        }
        finally
        {
            NativeMemory.Free(csvBuf);
        }
    }

    // Generates exact 64-byte CSV rows:
    // "1733670000123,SYM0000USDT,VENUE-SPOT-00,CLIENT-REF-000000,12345\n"
    //  13 + 1 + 11 + 1 + 13 + 1 + 17 + 1 + 5 + 1 = 64 bytes!
    private static void GenerateCsvBuffer(byte* dst, int rowCount)
    {
        for (int i = 0; i < rowCount; i++)
        {
            byte* row = dst + (long)i * RowByteWidth;
            // 13-byte timestamp: "173367" + 7 digits
            row[0] = (byte)'1';
            row[1] = (byte)'7';
            row[2] = (byte)'3';
            row[3] = (byte)'3';
            row[4] = (byte)'6';
            row[5] = (byte)'7';
            WriteFixedDigits(row + 6, 7, i % 10_000_000);
            row[13] = (byte)',';

            // 11-byte symbol: "SYM" + 4 digits + "USDT"
            int sym = (int)(((uint)i * 2654435761u) & (DistinctSymbols - 1));
            row[14] = (byte)'S';
            row[15] = (byte)'Y';
            row[16] = (byte)'M';
            WriteFixedDigits(row + 17, 4, sym);
            row[21] = (byte)'U';
            row[22] = (byte)'S';
            row[23] = (byte)'D';
            row[24] = (byte)'T';
            row[25] = (byte)',';

            // 13-byte venue: "VENUE-SPOT-" + 2 digits
            int venue = (int)(((uint)i * 2246822519u) & (DistinctVenues - 1));
            "VENUE-SPOT-"u8.CopyTo(new Span<byte>(row + 26, 11));
            WriteFixedDigits(row + 37, 2, venue);
            row[39] = (byte)',';

            // 17-byte tag: "CLIENT-REF-" + 6 digits (0 .. 524,287)
            int tag = (int)(((uint)i * 3266489917u) & (DistinctTags - 1));
            "CLIENT-REF-"u8.CopyTo(new Span<byte>(row + 40, 11));
            WriteFixedDigits(row + 51, 6, tag);
            row[57] = (byte)',';

            // 5-byte numeric value: 10000 .. 99999
            int val = 10_000 + (i % 90_000);
            WriteFixedDigits(row + 58, 5, val);
            row[63] = (byte)'\n';
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteFixedDigits(byte* dst, int width, int value)
    {
        for (int d = width - 1; d >= 0; d--)
        {
            int q = value / 10;
            dst[d] = (byte)('0' + (value - q * 10));
            value = q;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (Dictionary<string, int> Dict, List<string> Strings, ManagedRow[] Rows) ParseManagedSpanLookup(byte* csvBuf, int rowCount)
    {
        Dictionary<string, int> dict = new(StringComparer.Ordinal);
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup = dict.GetAlternateLookup<ReadOnlySpan<char>>();
        List<string> strings = [];
        ManagedRow[] rows = new ManagedRow[rowCount];
        Span<char> charScratch = stackalloc char[64];

        byte* p = csvBuf;
        byte* end = csvBuf + (long)rowCount * RowByteWidth;
        int rowIdx = 0;
        while (p < end)
        {
            byte* lineEnd = p;
            while (*lineEnd != (byte)'\n')
            {
                lineEnd++;
            }

            // Skip timestamp column to first comma
            byte* c1 = p;
            while (*c1 != (byte)',')
            {
                c1++;
            }

            byte* c2 = c1 + 1;
            while (*c2 != (byte)',')
            {
                c2++;
            }

            byte* c3 = c2 + 1;
            while (*c3 != (byte)',')
            {
                c3++;
            }

            byte* c4 = c3 + 1;
            while (*c4 != (byte)',')
            {
                c4++;
            }

            int symId = InternManagedSpan(lookup, strings, new ReadOnlySpan<byte>(c1 + 1, (int)(c2 - (c1 + 1))), charScratch);
            int venueId = InternManagedSpan(lookup, strings, new ReadOnlySpan<byte>(c2 + 1, (int)(c3 - (c2 + 1))), charScratch);
            int tagId = InternManagedSpan(lookup, strings, new ReadOnlySpan<byte>(c3 + 1, (int)(c4 - (c3 + 1))), charScratch);
            int val = ParsePositiveInt(new ReadOnlySpan<byte>(c4 + 1, (int)(lineEnd - (c4 + 1))));

            rows[rowIdx++] = new ManagedRow
            {
                SymbolId = symId,
                VenueId = venueId,
                TagId = tagId,
                Value = val,
            };

            p = lineEnd + 1;
        }

        return (dict, strings, rows);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int InternManagedSpan(
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup,
        List<string> strings,
        ReadOnlySpan<byte> utf8,
        Span<char> scratch)
    {
        int chars = Encoding.UTF8.GetChars(utf8, scratch);
        ReadOnlySpan<char> span = scratch.Slice(0, chars);
        if (lookup.TryGetValue(span, out int existing))
        {
            return existing;
        }

        int nextId = strings.Count;
        string created = new(span);
        strings.Add(created);
        lookup[span] = nextId;
        return nextId;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long ComputeManagedChecksum(List<string> strings, ManagedRow[] rows)
    {
        long acc = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            ref readonly ManagedRow r = ref rows[i];
            string s = strings[r.SymbolId];
            string v = strings[r.VenueId];
            string t = strings[r.TagId];
            acc += r.Value + s.Length * 3 + s[3] + v[v.Length - 1] + t[t.Length - 1];
        }

        return acc;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ParseNativeUtf8(NativeUtf8Table table, Span<NativeRow> rows, byte* csvBuf, int rowCount)
    {
        byte* p = csvBuf;
        byte* end = csvBuf + (long)rowCount * RowByteWidth;
        int rowIdx = 0;
        while (p < end)
        {
            byte* lineEnd = p;
            while (*lineEnd != (byte)'\n')
            {
                lineEnd++;
            }

            byte* c1 = p;
            while (*c1 != (byte)',')
            {
                c1++;
            }

            byte* c2 = c1 + 1;
            while (*c2 != (byte)',')
            {
                c2++;
            }

            byte* c3 = c2 + 1;
            while (*c3 != (byte)',')
            {
                c3++;
            }

            byte* c4 = c3 + 1;
            while (*c4 != (byte)',')
            {
                c4++;
            }

            NativeUtf8Id symId = table.Add(new ReadOnlySpan<byte>(c1 + 1, (int)(c2 - (c1 + 1))));
            NativeUtf8Id venueId = table.Add(new ReadOnlySpan<byte>(c2 + 1, (int)(c3 - (c2 + 1))));
            NativeUtf8Id tagId = table.Add(new ReadOnlySpan<byte>(c3 + 1, (int)(c4 - (c3 + 1))));
            int val = ParsePositiveInt(new ReadOnlySpan<byte>(c4 + 1, (int)(lineEnd - (c4 + 1))));

            rows[rowIdx++] = new NativeRow
            {
                SymbolId = symId,
                VenueId = venueId,
                TagId = tagId,
                Value = val,
            };

            p = lineEnd + 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long ComputeNativeChecksum(NativeUtf8Table table, ReadOnlySpan<NativeRow> rows)
    {
        long acc = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            ref readonly NativeRow r = ref rows[i];
            ReadOnlySpan<byte> s = table[r.SymbolId];
            ReadOnlySpan<byte> v = table[r.VenueId];
            ReadOnlySpan<byte> t = table[r.TagId];
            acc += r.Value + s.Length * 3 + s[3] + v[v.Length - 1] + t[t.Length - 1];
        }

        return acc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParsePositiveInt(ReadOnlySpan<byte> utf8)
    {
        int acc = 0;
        for (int i = 0; i < utf8.Length; i++)
        {
            acc = acc * 10 + (utf8[i] - '0');
        }

        return acc;
    }

    private static WorkerReport ExecuteMode(string mode, byte* csvBuf, int rowCount, bool warmupOnly)
    {
        using Process proc = Process.GetCurrentProcess();
        string loadBefore = ReadLoadAvg();
        long csvBytes = (long)rowCount * RowByteWidth;
        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        TimeSpan pauseBefore = GC.GetTotalPauseDuration();

        if (string.Equals(mode, "ManagedDictSpanLookup", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            (Dictionary<string, int> dict, List<string> strings, ManagedRow[] rows) = ParseManagedSpanLookup(csvBuf, rowCount);
            long checksum = ComputeManagedChecksum(strings, rows);
            double wallMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;
            int distinct = dict.Count;
            GC.KeepAlive(dict);
            GC.KeepAlive(strings);
            GC.KeepAlive(rows);
            return new WorkerReport(
                mode,
                GCSettings.IsServerGC,
                csvBytes,
                rowCount,
                distinct,
                wallMs,
                cpuMs,
                checksum,
                heapBytes,
                NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes,
                wsBytes,
                GC.CollectionCount(0) - g0Before,
                GC.CollectionCount(1) - g1Before,
                GC.CollectionCount(2) - g2Before,
                (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds,
                loadBefore,
                ReadLoadAvg());
        }

        if (string.Equals(mode, "NativeUtf8Table", StringComparison.Ordinal))
        {
            long t0 = Stopwatch.GetTimestamp();
            TimeSpan cpu0 = proc.TotalProcessorTime;
            using NativeUtf8Table table = new();
            using NativeRegion rowRegion = new(checked((nuint)rowCount * (nuint)sizeof(NativeRow)), NativeMemoryReturn.Free);
            Local<NativeRow> rows = rowRegion.LeaseUninitialized<NativeRow>(rowCount);
            Span<NativeRow> rowSpan = rows.AsSpan();
            ParseNativeUtf8(table, rowSpan, csvBuf, rowCount);
            long checksum = ComputeNativeChecksum(table, rowSpan);
            double wallMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            double cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            if (!warmupOnly)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            }

            long heapBytes = GC.GetTotalMemory(forceFullCollection: false);
            long nativeBytes = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
            proc.Refresh();
            long wsBytes = proc.WorkingSet64;
            int distinct = table.Count;
            return new WorkerReport(
                mode,
                GCSettings.IsServerGC,
                csvBytes,
                rowCount,
                distinct,
                wallMs,
                cpuMs,
                checksum,
                heapBytes,
                nativeBytes,
                wsBytes,
                GC.CollectionCount(0) - g0Before,
                GC.CollectionCount(1) - g1Before,
                GC.CollectionCount(2) - g2Before,
                (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds,
                loadBefore,
                ReadLoadAvg());
        }

        throw new ArgumentOutOfRangeException(nameof(mode), $"Unknown mode: {mode}");
    }

    internal static int Run(string[] args)
    {
        long csvBytes = 1L << 30;
        int pairs = 5;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--csv-bytes", StringComparison.Ordinal))
            {
                csvBytes = long.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
            else if (string.Equals(args[i], "--pairs", StringComparison.Ordinal))
            {
                pairs = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        string dllPath = typeof(Utf8TableBenchmark).Assembly.Location;
        string dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        string[] modes = ["ManagedDictSpanLookup", "NativeUtf8Table"];

        Console.WriteLine($"# [proposal 4] NativeUtf8Table 1 GiB CSV Parse & Deduplication Gate (csvBytes={csvBytes}, pairs={pairs})");
        Console.WriteLine($"# NativeUtf8IdSize={Unsafe.SizeOf<NativeUtf8Id>()}B NativeRowSize={Unsafe.SizeOf<NativeRow>()}B ManagedRowSize={Unsafe.SizeOf<ManagedRow>()}B");
        Console.WriteLine($"# UTC Start: {DateTimeOffset.UtcNow:O}");

        foreach (bool serverGc in new[] { false, true })
        {
            string gcName = serverGc ? "ServerGC" : "WorkstationGC";
            Console.WriteLine($"\n## GC Mode: {gcName} (DOTNET_gcServer={(serverGc ? "1" : "0")})");
            Dictionary<string, List<WorkerReport>> results = modes.ToDictionary(static m => m, static _ => new List<WorkerReport>(), StringComparer.Ordinal);
            long? expectedChecksum = null;
            int? expectedDistinct = null;

            for (int pair = 0; pair < pairs; pair++)
            {
                string[] order = (pair & 1) == 0 ? modes : [modes[1], modes[0]];
                foreach (string mode in order)
                {
                    WorkerReport r = InvokeWorker(dotnetHost, dllPath, mode, csvBytes, serverGc);
                    if (r.ServerGc != serverGc)
                    {
                        throw new InvalidOperationException($"Expected ServerGC={serverGc}, got {r.ServerGc}");
                    }

                    expectedChecksum ??= r.Checksum;
                    expectedDistinct ??= r.DistinctInterned;
                    if (r.Checksum != expectedChecksum.Value || r.DistinctInterned != expectedDistinct.Value)
                    {
                        throw new InvalidDataException($"Mismatch in {mode}: checksum={r.Checksum} (expected {expectedChecksum}), distinct={r.DistinctInterned} (expected {expectedDistinct})");
                    }

                    results[mode].Add(r);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"pair={pair + 1} gc={gcName} mode={r.Mode,-22} cpu={r.ParseCpuMs,8:F2}ms wall={r.ParseWallMs,8:F2}ms distinct={r.DistinctInterned} gc_pause={r.GcPauseMs,7:F2}ms gen2={r.Gen2} heap={r.GcHeapBytes / (1024.0 * 1024.0),6:F1}MiB native={r.NativeOutstandingBytes / (1024.0 * 1024.0),6:F1}MiB rss={r.WorkingSetBytes / (1024.0 * 1024.0),6:F1}MiB load=\"{r.LoadBefore} -> {r.LoadAfter}\""));
                }
            }

            List<WorkerReport> managed = results["ManagedDictSpanLookup"];
            List<WorkerReport> native = results["NativeUtf8Table"];
            double medCpuRatio = Median(Enumerable.Range(0, pairs).Select(p => native[p].ParseCpuMs / managed[p].ParseCpuMs));
            double medWallRatio = Median(Enumerable.Range(0, pairs).Select(p => native[p].ParseWallMs / managed[p].ParseWallMs));

            Console.WriteLine($"\n### Summary ({gcName}, {pairs} rotated pairs, rows={native[0].RowCount}, distinct={expectedDistinct}, checksum={expectedChecksum})");
            foreach (string mode in modes)
            {
                List<WorkerReport> list = results[mode];
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"summary gc={gcName} mode={mode,-22} cpu_med={Median(list.Select(static x => x.ParseCpuMs)),8:F2}ms(min={list.Min(static x => x.ParseCpuMs),8:F2}) wall_med={Median(list.Select(static x => x.ParseWallMs)),8:F2}ms(min={list.Min(static x => x.ParseWallMs),8:F2}) gc_pause_med={Median(list.Select(static x => x.GcPauseMs)),7:F2}ms heap_med={Median(list.Select(static x => x.GcHeapBytes / (1024.0 * 1024.0))),6:F1}MiB native_med={Median(list.Select(static x => x.NativeOutstandingBytes / (1024.0 * 1024.0))),6:F1}MiB rss_med={Median(list.Select(static x => x.WorkingSetBytes / (1024.0 * 1024.0))),6:F1}MiB"));
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"ratio gc={gcName} native_vs_managed_cpu_med={medCpuRatio:F4} native_vs_managed_wall_med={medWallRatio:F4}"));
        }

        Console.WriteLine($"# UTC End: {DateTimeOffset.UtcNow:O}");
        return 0;
    }

    private static WorkerReport InvokeWorker(string dotnetHost, string dllPath, string mode, long csvBytes, bool serverGc)
    {
        ProcessStartInfo psi = new(dotnetHost)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--utf8-table-worker");
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add("--csv-bytes");
        psi.ArgumentList.Add(csvBytes.ToString(CultureInfo.InvariantCulture));
        psi.Environment["DOTNET_gcServer"] = serverGc ? "1" : "0";
        psi.Environment["NAM_DETAILED_COUNTERS"] = "0";

        using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker process.");
        string stdout = child.StandardOutput.ReadToEnd();
        string stderr = child.StandardError.ReadToEnd();
        child.WaitForExit();
        if (child.ExitCode != 0)
        {
            throw new InvalidOperationException($"Worker {mode} failed (exit {child.ExitCode}): {stderr}\n{stdout}");
        }

        string line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        return JsonSerializer.Deserialize<WorkerReport>(line)
            ?? throw new InvalidDataException($"Failed to parse worker output: {stdout}");
    }

    private static double Median(IEnumerable<double> source)
    {
        double[] sorted = source.OrderBy(static x => x).ToArray();
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static string ReadLoadAvg()
    {
        const string Path = "/proc/loadavg";
        return File.Exists(Path) ? File.ReadAllText(Path).Trim() : "n/a";
    }
}
