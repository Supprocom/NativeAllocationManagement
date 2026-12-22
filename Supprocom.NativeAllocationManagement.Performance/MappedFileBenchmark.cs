#pragma warning disable CA1303, CA5392, CA5394, HLQ004, HLQ012, HLQ013 // Measurement tool: literals, seeded random, plain loops.
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>
/// --mapped-files [--quick] [--dir PATH] [--size-mib N] [--reads N] [--reps N]
/// Sequential and random reads of 16-byte structs over one file, warm and cold page cache,
/// NAM views against MemoryMappedViewAccessor and RandomAccess in interleaved rounds.
/// </summary>
internal static partial class MappedFileBenchmark
{
    private const int TicksPerWindow = 4096;
    private const int TickBytes = 16;
    private const int PosixFadviseDontNeed = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Tick
    {
        public long Time;
        public double Price;
    }

    private sealed record Options(bool Quick, string Directory, long SizeBytes, int Reads, int WarmReps, int ColdReps);

    private sealed record Sample(double WallMilliseconds, double CpuMilliseconds, long ReadAllocatedBytes, long TotalAllocatedBytes, long Sum, long Ops, long Bytes);

    private sealed record Row(
        string Workload,
        string Cache,
        string Implementation,
        Sample[] Samples,
        double MedianWallMs,
        double MinWallMs,
        double MedianCpuMs,
        double MinCpuMs,
        double NanosPerOp,
        double CpuNanosPerOp,
        double MegabytesPerSecond,
        double ReadAllocatedBytesPerOp,
        double TotalAllocatedBytesPerOp,
        long Checksum);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int posix_fadvise(int fd, long offset, long length, int advice);

    internal static int Run(string[] args)
    {
        if (!TryParse(args, out Options? options, out string? error))
        {
            Console.Error.WriteLine(error);
            return 2;
        }

        Directory.CreateDirectory(options.Directory);
        string path = Path.Combine(options.Directory, "nam-mapped-bench-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            Console.WriteLine($"mapped-files: size {options.SizeBytes >> 20} MiB, dir {options.Directory}, quick {options.Quick}, reads {options.Reads}, load {ReadLoadAvg()}");
            WriteFile(path, options.SizeBytes);
            bool evictable = OperatingSystem.IsLinux() && !options.Directory.StartsWith("/dev/shm", StringComparison.Ordinal);
            long ticks = options.SizeBytes / TickBytes;
            long[] indices = new long[options.Reads];
            Random random = new(12345);
            for (int i = 0; i < indices.Length; i++)
            {
                indices[i] = random.NextInt64(ticks);
            }

            // Short JIT warmup over tiny prefix before rotated rounds so Tier-0 compilation does not skew round 0.
            long warmTicks = Math.Min(ticks, TicksPerWindow * 4L);
            long[] warmIndices = indices[..Math.Min(indices.Length, 1024)];
            for (int w = 0; w < 3; w++)
            {
                _ = NamSequential(path, warmTicks);
                _ = AccessorSequential(path, warmTicks);
                _ = RandomAccessSequential(path, warmTicks);
                _ = NamRandom(path, warmIndices);
                _ = AccessorRandom(path, warmIndices, useReadArray: false);
                _ = AccessorRandom(path, warmIndices, useReadArray: true);
                _ = RandomAccessRandom(path, warmIndices);
            }

            List<Row> rows = [];
            foreach (bool cold in new[] { false, true })
            {
                string cache = cold ? (evictable ? "cold" : "cold (not evicted)") : "warm";
                int reps = cold ? options.ColdReps : options.WarmReps;
                // Cold random reads touch one page each; fewer of them keep a cold pass short.
                long[] workIndices = cold && evictable ? indices[..Math.Max(1, indices.Length / 20)] : indices;
                (string Workload, string Implementation, Func<(long Sum, long Ops, long Bytes, long ReadAllocated)> Body)[] cases =
                [
                    ("sequential", "NAM view", () => NamSequential(path, ticks)),
                    ("sequential", "accessor.ReadArray", () => AccessorSequential(path, ticks)),
                    ("sequential", "RandomAccess+ArrayPool", () => RandomAccessSequential(path, ticks)),
                    ("random", "NAM view", () => NamRandom(path, workIndices)),
                    ("random", "accessor.Read<T>", () => AccessorRandom(path, workIndices, useReadArray: false)),
                    ("random", "accessor.ReadArray", () => AccessorRandom(path, workIndices, useReadArray: true)),
                    ("random", "RandomAccess", () => RandomAccessRandom(path, workIndices)),
                ];
                if (!cold)
                {
                    // Prime the page cache once so warm numbers do not include the first read.
                    _ = RandomAccessSequential(path, ticks);
                }

                Sample[][] samples = new Sample[cases.Length][];
                for (int c = 0; c < cases.Length; c++)
                {
                    samples[c] = new Sample[reps];
                }

                // Rotate implementations within each round (A B C ... round 0, A B C ... round 1) so shared host load affects pairs equally.
                for (int round = 0; round < reps; round++)
                {
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"round {cache} #{round + 1}/{reps}: load {ReadLoadAvg()}"));
                    for (int c = 0; c < cases.Length; c++)
                    {
                        samples[c][round] = MeasureOne(cold && evictable, path, cases[c].Body);
                    }
                }

                for (int c = 0; c < cases.Length; c++)
                {
                    rows.Add(Summarize(cases[c].Workload, cache, cases[c].Implementation, samples[c]));
                }
            }

            Print(rows);
            PrintPairRatios(rows);
            return Validate(rows) ? 0 : 3;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string ReadLoadAvg() =>
        File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "n/a";

    private static bool TryParse(string[] args, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Options? options, out string error)
    {
        bool quick = false;
        string? dir = null;
        long sizeMib = 0;
        int reads = 0;
        int reps = 0;
        error = string.Empty;
        options = null;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--quick":
                    quick = true;
                    break;
                case "--dir" when i + 1 < args.Length:
                    dir = args[++i];
                    break;
                case "--size-mib" when i + 1 < args.Length && long.TryParse(args[i + 1], CultureInfo.InvariantCulture, out sizeMib):
                    i++;
                    break;
                case "--reads" when i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out reads):
                    i++;
                    break;
                case "--reps" when i + 1 < args.Length && int.TryParse(args[i + 1], CultureInfo.InvariantCulture, out reps):
                    i++;
                    break;
                default:
                    error = "unknown or incomplete option: " + args[i];
                    return false;
            }
        }

        if (dir is null)
        {
            if (!quick)
            {
                error = "a full run needs --dir PATH on the disk under test (a 4 GiB file is written there); --quick needs nothing.";
                return false;
            }

            dir = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        }

        if (sizeMib == 0)
        {
            sizeMib = quick ? 32 : 4096;
        }
        else if (sizeMib <= 0 || (sizeMib << 20) % (TicksPerWindow * TickBytes) != 0)
        {
            error = "--size-mib must be a multiple of 1 MiB.";
            return false;
        }

        if (dir.StartsWith("/dev/shm", StringComparison.Ordinal) && sizeMib > 256)
        {
            error = "memory-backed /dev/shm is limited to 256 MiB here.";
            return false;
        }

        options = new Options(
            quick,
            dir,
            sizeMib << 20,
            reads != 0 ? reads : quick ? 50_000 : 2_000_000,
            reps != 0 ? reps : quick ? 3 : 5,
            quick ? 1 : (reps != 0 ? Math.Min(reps, 3) : 3));
        return true;
    }

    private static void WriteFile(string path, long sizeBytes)
    {
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        Tick[] chunk = new Tick[(1 << 20) / TickBytes];
        long written = 0;
        while (written < sizeBytes)
        {
            for (int i = 0; i < chunk.Length; i++)
            {
                long index = (written / TickBytes) + i;
                chunk[i] = new Tick { Time = index, Price = index * 0.25 };
            }

            stream.Write(MemoryMarshal.AsBytes(chunk.AsSpan()));
            written += chunk.Length * TickBytes;
        }

        stream.Flush(flushToDisk: true);
    }

    private static void Evict(string path)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
        _ = posix_fadvise((int)handle.DangerousGetHandle(), 0, 0, PosixFadviseDontNeed);
    }

    private static Sample MeasureOne(bool evict, string path, Func<(long Sum, long Ops, long Bytes, long ReadAllocated)> body)
    {
        if (evict)
        {
            Evict(path);
        }

        long allocationBefore = GC.GetAllocatedBytesForCurrentThread();
        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long start = Stopwatch.GetTimestamp();
        (long sum, long ops, long bytes, long readAllocated) = body();
        double wallMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        double cpuMs = (Environment.CpuUsage.TotalTime - cpuBefore).TotalMilliseconds;
        long totalAllocated = GC.GetAllocatedBytesForCurrentThread() - allocationBefore;
        return new Sample(wallMs, cpuMs, readAllocated, totalAllocated, sum, ops, bytes);
    }

    private static Row Summarize(string workload, string cache, string implementation, Sample[] samples)
    {
        double[] wall = samples.Select(static s => s.WallMilliseconds).Order().ToArray();
        double[] cpu = samples.Select(static s => s.CpuMilliseconds).Order().ToArray();
        double medianWall = wall[wall.Length / 2];
        double minWall = wall[0];
        double medianCpu = cpu[cpu.Length / 2];
        double minCpu = cpu[0];
        Sample last = samples[^1];
        return new Row(
            workload,
            cache,
            implementation,
            samples,
            medianWall,
            minWall,
            medianCpu,
            minCpu,
            medianWall * 1e6 / last.Ops,
            medianCpu * 1e6 / last.Ops,
            last.Bytes / 1048576.0 / (medianWall / 1000.0),
            (double)last.ReadAllocatedBytes / last.Ops,
            (double)last.TotalAllocatedBytes / last.Ops,
            last.Sum);
    }

    private static (long, long, long, long) NamSequential(string path, long ticks)
    {
        // Opening and closing the mapping is part of every measurement, as it is for the baselines.
        using NativeMappedFile file = NativeMappedFile.OpenRead(path);
        using MappedView<Tick> view = file.View<Tick>();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (long start = 0; start < ticks; start += TicksPerWindow)
        {
            foreach (Tick tick in view.AsReadOnlySpan(start, TicksPerWindow))
            {
                sum += tick.Time;
            }
        }

        long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sum, ticks, ticks * TickBytes, readAlloc);
    }

    private static (long, long, long, long) AccessorSequential(string path, long ticks)
    {
        using MemoryMappedFile map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using MemoryMappedViewAccessor accessor = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        Tick[] buffer = new Tick[TicksPerWindow];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (long start = 0; start < ticks; start += TicksPerWindow)
        {
            _ = accessor.ReadArray(start * TickBytes, buffer, 0, TicksPerWindow);
            foreach (Tick tick in buffer)
            {
                sum += tick.Time;
            }
        }

        long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sum, ticks, ticks * TickBytes, readAlloc);
    }

    private static (long, long, long, long) RandomAccessSequential(string path, long ticks)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(TicksPerWindow * TickBytes);
        try
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long sum = 0;
            for (long start = 0; start < ticks; start += TicksPerWindow)
            {
                Span<byte> window = buffer.AsSpan(0, TicksPerWindow * TickBytes);
                int read = RandomAccess.Read(handle, window, start * TickBytes);
                if (read != window.Length)
                {
                    throw new IOException("short read");
                }

                foreach (Tick tick in MemoryMarshal.Cast<byte, Tick>(window))
                {
                    sum += tick.Time;
                }
            }

            long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            return (sum, ticks, ticks * TickBytes, readAlloc);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static (long, long, long, long) NamRandom(string path, long[] indices)
    {
        using NativeMappedFile file = NativeMappedFile.OpenRead(path);
        using MappedView<Tick> view = file.View<Tick>();
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        foreach (long index in indices)
        {
            sum += view.Get(index).Time;
        }

        long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sum, indices.Length, indices.LongLength * TickBytes, readAlloc);
    }

    private static (long, long, long, long) AccessorRandom(string path, long[] indices, bool useReadArray)
    {
        using MemoryMappedFile map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using MemoryMappedViewAccessor accessor = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        Tick[] one = new Tick[1];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        foreach (long index in indices)
        {
            if (useReadArray)
            {
                _ = accessor.ReadArray(index * TickBytes, one, 0, 1);
                sum += one[0].Time;
            }
            else
            {
                accessor.Read(index * TickBytes, out Tick tick);
                sum += tick.Time;
            }
        }

        long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sum, indices.Length, indices.LongLength * TickBytes, readAlloc);
    }

    private static (long, long, long, long) RandomAccessRandom(string path, long[] indices)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> buffer = stackalloc byte[TickBytes];
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        foreach (long index in indices)
        {
            if (RandomAccess.Read(handle, buffer, index * TickBytes) != TickBytes)
            {
                throw new IOException("short read");
            }

            sum += MemoryMarshal.Read<Tick>(buffer).Time;
        }

        long readAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        return (sum, indices.Length, indices.LongLength * TickBytes, readAlloc);
    }

    private static void Print(List<Row> rows)
    {
        Console.WriteLine("| workload | cache | implementation | med wall ms | min wall ms | med cpu ms | min cpu ms | wall ns/op | cpu ns/op | MB/s | read alloc B/op | total alloc B/op |");
        Console.WriteLine("| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (Row row in rows)
        {
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {row.Workload} | {row.Cache} | {row.Implementation} | {row.MedianWallMs:F1} | {row.MinWallMs:F1} | {row.MedianCpuMs:F1} | {row.MinCpuMs:F1} | {row.NanosPerOp:F1} | {row.CpuNanosPerOp:F1} | {row.MegabytesPerSecond:F0} | {row.ReadAllocatedBytesPerOp:F3} | {row.TotalAllocatedBytesPerOp:F3} |"));
        }
    }

    private static void PrintPairRatios(List<Row> rows)
    {
        Console.WriteLine();
        Console.WriteLine("| workload | cache | baseline | med pair wall NAM/base | min wall NAM/base | med pair cpu NAM/base | min cpu NAM/base | pair wall ratios |");
        Console.WriteLine("| --- | --- | --- | ---: | ---: | ---: | ---: | --- |");
        foreach (IGrouping<(string Workload, string Cache), Row> group in rows.GroupBy(static r => (r.Workload, r.Cache)))
        {
            Row? nam = group.FirstOrDefault(static r => string.Equals(r.Implementation, "NAM view", StringComparison.Ordinal));
            if (nam is null)
            {
                continue;
            }

            foreach (Row baseline in group.Where(static r => !string.Equals(r.Implementation, "NAM view", StringComparison.Ordinal)))
            {
                int n = Math.Min(nam.Samples.Length, baseline.Samples.Length);
                double[] wallRatios = new double[n];
                double[] cpuRatios = new double[n];
                for (int i = 0; i < n; i++)
                {
                    wallRatios[i] = nam.Samples[i].WallMilliseconds / Math.Max(baseline.Samples[i].WallMilliseconds, 1e-6);
                    cpuRatios[i] = nam.Samples[i].CpuMilliseconds / Math.Max(baseline.Samples[i].CpuMilliseconds, 1e-6);
                }

                string wallList = string.Join(", ", wallRatios.Select(static r => r.ToString("F3", CultureInfo.InvariantCulture)));
                Array.Sort(wallRatios);
                Array.Sort(cpuRatios);
                double medWallRatio = wallRatios[n / 2];
                double medCpuRatio = cpuRatios[n / 2];
                double minWallRatio = nam.MinWallMs / Math.Max(baseline.MinWallMs, 1e-6);
                double minCpuRatio = nam.MinCpuMs / Math.Max(baseline.MinCpuMs, 1e-6);
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"| {group.Key.Workload} | {group.Key.Cache} | {baseline.Implementation} | {medWallRatio:F3} | {minWallRatio:F3} | {medCpuRatio:F3} | {minCpuRatio:F3} | {wallList} |"));
            }
        }
    }

    // Every implementation must read the same data; a mismatch means a wrong baseline or a wrong view.
    private static bool Validate(List<Row> rows)
    {
        bool ok = true;
        foreach (IGrouping<(string, string), Row> group in rows.GroupBy(row => (row.Workload, row.Cache)))
        {
            if (group.Select(row => row.Checksum).Distinct().Count() != 1)
            {
                Console.Error.WriteLine($"checksum mismatch in {group.Key.Item1}/{group.Key.Item2}");
                ok = false;
            }
        }

        return ok;
    }
}
