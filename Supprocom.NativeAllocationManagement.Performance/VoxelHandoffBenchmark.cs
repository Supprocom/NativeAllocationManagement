using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class VoxelHandoffBenchmark
{
    private const int DefaultWordCount = 262_144;
    private const int DefaultIterations = 256;
    private const int DefaultWarmupIterations = 32;
    private const int DefaultSampleCount = 10;
    private const int DefaultSeed = 0x51A7;
    private static readonly JsonSerializerOptions CompactJsonOptions = CreateJsonOptions(
        writeIndented: false);
    private static readonly JsonSerializerOptions IndentedJsonOptions = CreateJsonOptions(
        writeIndented: true);
    private static long _sink;

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        if (string.Equals(args[0], "--voxel-handoff-worker", StringComparison.Ordinal))
        {
            VoxelHandoffImplementation implementation = Enum.Parse<VoxelHandoffImplementation>(
                ReadRequiredOption(args, "--implementation"),
                ignoreCase: true);
            VoxelHandoffBenchmarkOptions options = ParseOptions(args);
            VoxelHandoffWorkerEvidence evidence = await RunWorkerAsync(
                implementation,
                options).ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(
                evidence,
                CompactJsonOptions));
            return evidence.ExactParity ? 0 : 3;
        }

        VoxelHandoffBenchmarkOptions benchmarkOptions = ParseOptions(args);
        string? outputPath = ReadOptionalOption(args, "--output");
        VoxelHandoffBenchmarkReport report = await RunPairedAsync(
            benchmarkOptions).ConfigureAwait(false);
        string json = JsonSerializer.Serialize(
            report,
            IndentedJsonOptions);
        if (outputPath is not null)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.WriteAllTextAsync(fullPath, json).ConfigureAwait(false);
        }

        Console.WriteLine(json);
        return report.ExactParity && report.BalancedOrder ? 0 : 3;
    }

    internal static async Task<VoxelHandoffBenchmarkReport> RunPairedAsync(
        VoxelHandoffBenchmarkOptions options)
    {
        ValidateOptions(options);
        Stopwatch totalClock = Stopwatch.StartNew();
        VoxelHandoffPairEvidence[] pairs = new VoxelHandoffPairEvidence[
            options.SampleCount];
        for (int sampleIndex = 0; sampleIndex < options.SampleCount; sampleIndex++)
        {
            VoxelHandoffImplementation first = GetFirstImplementation(
                sampleIndex);
            VoxelHandoffWorkerEvidence firstEvidence = await RunIsolatedWorkerAsync(
                first,
                options).ConfigureAwait(false);
            VoxelHandoffImplementation second = first == VoxelHandoffImplementation.Managed
                ? VoxelHandoffImplementation.Native
                : VoxelHandoffImplementation.Managed;
            VoxelHandoffWorkerEvidence secondEvidence = await RunIsolatedWorkerAsync(
                second,
                options).ConfigureAwait(false);
            VoxelHandoffWorkerEvidence managed = first == VoxelHandoffImplementation.Managed
                ? firstEvidence
                : secondEvidence;
            VoxelHandoffWorkerEvidence native = first == VoxelHandoffImplementation.Native
                ? firstEvidence
                : secondEvidence;
            ValidatePair(managed, native, options);
            pairs[sampleIndex] = new VoxelHandoffPairEvidence(
                sampleIndex,
                first,
                managed,
                native,
                managed.ElapsedMilliseconds / native.ElapsedMilliseconds);
        }

        totalClock.Stop();
        double managedMean = pairs.Average(pair => pair.Managed.ElapsedMilliseconds);
        double nativeMean = pairs.Average(pair => pair.Native.ElapsedMilliseconds);
        double[] speedups = pairs.Select(pair => pair.ManagedToNativeSpeedup).ToArray();
        double speedupMean = speedups.Average();
        double confidenceLower =
            PairedBenchmarkStatistics.ConfidenceLower95(speedups);
        long logicalBytes = pairs[0].Managed.LogicalBytes;
        bool parity = pairs.All(pair => pair.Managed.ExactParity
            && pair.Native.ExactParity
            && string.Equals(pair.Managed.ExactOutputSha256, pair.Native.ExactOutputSha256, StringComparison.Ordinal) && pair.Managed.Checksum == pair.Native.Checksum);
        bool balancedOrder = pairs.Count(pair => pair.FirstImplementation == VoxelHandoffImplementation.Managed)
            == options.SampleCount / 2
            && pairs.Count(pair => pair.FirstImplementation == VoxelHandoffImplementation.Native)
                == options.SampleCount / 2;
        // UGG override: UGG7001
        // Why: A speedup of one means equal time, so acceptance needs both the mean speedup and its lower 95% confidence bound above one.
        return new VoxelHandoffBenchmarkReport(
            options,
            pairs,
            managedMean,
            nativeMean,
            speedupMean,
            confidenceLower,
            PairedBenchmarkStatistics.LogicalGigabytesPerSecond(
                logicalBytes,
                managedMean),
            PairedBenchmarkStatistics.LogicalGigabytesPerSecond(
                logicalBytes,
                nativeMean),
            parity,
            balancedOrder,
            speedupMean > 1d && confidenceLower > 1d,
            totalClock.Elapsed.TotalMilliseconds,
            DateTimeOffset.UtcNow);
    }

    internal static async Task<VoxelHandoffWorkerEvidence> RunWorkerAsync(
        VoxelHandoffImplementation implementation,
        VoxelHandoffBenchmarkOptions options)
    {
        ValidateOptions(options);
        Stopwatch setupClock = Stopwatch.StartNew();
        List<uint> source = CreateVoxelWords(
            options.WordCount,
            options.Seed);
        byte[] exactOutput = CreateManagedUpload(source);
        string exactHash = Convert.ToHexString(
            SHA256.HashData(exactOutput));
        long perItemChecksum = ConsumeUpload(exactOutput);
        bool exactParity;
        using NativeConcurrentPool<uint>? pool =
            implementation == VoxelHandoffImplementation.Native
                ? new NativeConcurrentPool<uint>(
                    options.WordCount,
                    NativeMemoryReturn.Free)
                : null;
        TransferInitializer? initializer = null;
        if (implementation == VoxelHandoffImplementation.Native)
        {
            initializer = new TransferInitializer(source);
            // UGG override: UGG4003
            // Why: This branch runs only for the native implementation, for which the pool was created above.
            using NativeTransfer<uint> verification = pool!.RentTransferable(
                options.WordCount,
                initializer.Action);
            exactParity = verification.Read(view =>
                MemoryMarshal.AsBytes(view.AsSpan()).SequenceEqual(exactOutput));
        }
        else
        {
            exactParity = CreateManagedUpload(source).AsSpan().SequenceEqual(exactOutput);
        }

        if (pool is not null)
        {
            // UGG override: UGG4003
            // Why: The pool exists only for the native implementation, and the branch above then created the initializer.
            PrepareNativeHandoffStorage(pool, options.WordCount, initializer!.Action);
        }

        setupClock.Stop();
        Stopwatch warmupClock = Stopwatch.StartNew();
        // UGG override: UGG4003
        // Why: Of the two named implementations only the native one reaches this branch, and it created the pool above. Of the two named implementations only the native one reaches this branch, and it created the initializer above.
        BatchResult warmup = implementation == VoxelHandoffImplementation.Managed
            ? await RunManagedBatchAsync(source, options.WarmupIterations).ConfigureAwait(false)
            : await RunNativeBatchAsync(
                pool!,
                initializer!,
                options.WordCount,
                options.WarmupIterations).ConfigureAwait(false);
        warmupClock.Stop();
        long expectedWarmupChecksum = unchecked(
            perItemChecksum * options.WarmupIterations);
        if (warmup.Checksum != expectedWarmupChecksum)
        {
            throw new InvalidDataException(
                "The handoff warmup changed the output checksum.");
        }

        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        using Process process = Process.GetCurrentProcess();
        long workingSetBefore = process.WorkingSet64;
        NativeOwnerStatistics statisticsBefore = pool?.GetStatistics() ?? default;
        // UGG override: UGG4003
        // Why: Of the two named implementations only the native one reaches this branch, and it created the pool above. Of the two named implementations only the native one reaches this branch, and it created the initializer above.
        BatchResult measured = implementation == VoxelHandoffImplementation.Managed
            ? await RunManagedBatchAsync(source, options.Iterations).ConfigureAwait(false)
            : await RunNativeBatchAsync(
                pool!,
                initializer!,
                options.WordCount,
                options.Iterations).ConfigureAwait(false);
        process.Refresh();
        long workingSetAfter = process.WorkingSet64;
        long managedAllocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        long expectedChecksum = unchecked(perItemChecksum * options.Iterations);
        if (measured.Checksum != expectedChecksum)
        {
            throw new InvalidDataException(
                "The measured handoff changed the output checksum.");
        }

        NativeOwnerStatistics statistics = pool?.GetStatistics() ?? default;
        long logicalBytes = checked(
            (long)options.WordCount
            * sizeof(uint)
            * options.Iterations);
        Volatile.Write(ref _sink, measured.Checksum);
        return new VoxelHandoffWorkerEvidence(
            implementation,
            options.WordCount,
            options.Iterations,
            options.WarmupIterations,
            options.Seed,
            logicalBytes,
            setupClock.Elapsed.TotalMilliseconds,
            warmupClock.Elapsed.TotalMilliseconds,
            measured.ElapsedMilliseconds,
            managedAllocated,
            GC.CollectionCount(0) - gen0Before,
            GC.CollectionCount(1) - gen1Before,
            GC.CollectionCount(2) - gen2Before,
            workingSetBefore,
            workingSetAfter,
            statistics.RetainedBytes,
            statistics.FreshSegmentAllocationCount,
            statistics.FreshSegmentAllocationCount
                - statisticsBefore.FreshSegmentAllocationCount,
            measured.Checksum,
            exactHash,
            GetInformationalVersion(typeof(NativeConcurrentPool<>).Assembly),
            GetInformationalVersion(typeof(VoxelHandoffBenchmark).Assembly),
            Environment.GetEnvironmentVariable("DOTNET_TieredCompilation")
                ?? "unset",
            Environment.GetEnvironmentVariable("DOTNET_TieredPGO")
                ?? "unset",
            Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC,
            exactParity);
    }

    internal static List<uint> CreateVoxelWords(
        int wordCount,
        int seed)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(wordCount);
        List<uint> words = new(wordCount);
        for (int index = 0; index < wordCount; index++)
        {
            // UGG override: UGG7001
            // Why: The cell index wraps around at the number of cells in one chunk, so the coordinates computed from it stay inside the chunk.
            int cellIndex = (index / 8) % VoxelMath.CellsPerChunk;
            int x = cellIndex % VoxelMath.ChunkDimension;
            int y = (cellIndex / VoxelMath.ChunkDimension) % VoxelMath.ChunkDimension;
            int z = cellIndex / (VoxelMath.ChunkDimension * VoxelMath.ChunkDimension);
            int blockId = VoxelMath.BlockIdForCell(
                seed,
                index / (VoxelMath.CellsPerChunk * 8),
                x,
                y,
                z);
            // UGG override: UGG7001
            // Why: The word's position in each group of eight decides its content; position 1 holds a vertex y coordinate. The word's position in each group of eight decides its content; position 2 holds a vertex z coordinate. The word's position in each group of eight decides its content; position 3 holds the block ID. The word's position in each group of eight decides its content; position 4 holds a triangle index value. The word's position in each group of eight decides its content; position 5 holds the cell index. The word's position in each group of eight decides its content; position 6 holds the word's own index. A cube cell has six faces, and this remainder picks one of them. A face is drawn as two triangles with six indices, and this remainder picks one of them.
            int value = (index & 7) switch
            {
                0 => VoxelMath.VertexValue(cellIndex, index % 6, index & 3, 0, blockId),
                1 => VoxelMath.VertexValue(cellIndex, index % 6, index & 3, 1, blockId),
                2 => VoxelMath.VertexValue(cellIndex, index % 6, index & 3, 2, blockId),
                3 => blockId,
                4 => VoxelMath.IndexValue(cellIndex * 4, index % 6),
                5 => cellIndex,
                6 => index,
                _ => seed ^ index
            };
            words.Add(unchecked((uint)value));
        }

        return words;
    }

    internal static VoxelHandoffImplementation GetFirstImplementation(
        int sampleIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleIndex);
        return (sampleIndex & 1) == 0
            ? VoxelHandoffImplementation.Managed
            : VoxelHandoffImplementation.Native;
    }

    internal static byte[] CreateManagedUpload(List<uint> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        uint[] materialized = source.ToArray();
        byte[] upload = new byte[checked(materialized.Length * sizeof(uint))];
        Buffer.BlockCopy(
            materialized,
            0,
            upload,
            0,
            upload.Length);
        return upload;
    }

    internal static bool VerifyNativeUpload(
        List<uint> source,
        byte[] expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        using NativeConcurrentPool<uint> pool = new(
            source.Count,
            NativeMemoryReturn.Free);
        TransferInitializer initializer = new(source);
        NativeTransfer<uint> transfer = pool.RentTransferable(
            source.Count,
            initializer.Action);
        bool equal = transfer.Read(view =>
            MemoryMarshal.AsBytes(view.AsSpan()).SequenceEqual(expected));
        transfer.Dispose();
        return equal;
    }

    private static async Task<BatchResult> RunManagedBatchAsync(
        List<uint> source,
        int iterations)
    {
        // UGG override: UGG7001
        // Why: The channel holds one waiting upload, so the producer waits for the consumer instead of piling up arrays.
        Channel<byte[]> channel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = true
            });
        TaskCompletionSource ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long> consumer = Task.Run(async () =>
        {
            long checksum = 0;
            ready.SetResult();
            await foreach (byte[] upload in channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                checksum = unchecked(checksum + ConsumeUpload(upload));
            }

            return checksum;
        });
        await ready.Task.ConfigureAwait(false);
        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            for (int iteration = 0; iteration < iterations; iteration++)
            {
                await channel.Writer.WriteAsync(
                    CreateManagedUpload(source)).ConfigureAwait(false);
            }
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        long result = await consumer.ConfigureAwait(false);
        clock.Stop();
        return new BatchResult(
            result,
            clock.Elapsed.TotalMilliseconds);
    }

    internal static void PrepareNativeHandoffStorage(
        NativeConcurrentPool<uint> pool,
        int wordCount,
        NativeLeaseInitializer<uint> initializer)
    {
        ArgumentNullException.ThrowIfNull(pool);
        // Capacity one does not mean one live payload: the consumer, queue, and
        // producer can each own a transfer. Hold the complete bound together.
        using NativeTransfer<uint> consumed = pool.RentTransferable(wordCount, initializer);
        using NativeTransfer<uint> queued = pool.RentTransferable(wordCount, initializer);
        using NativeTransfer<uint> produced = pool.RentTransferable(wordCount, initializer);
    }

    private static async Task<BatchResult> RunNativeBatchAsync(
        NativeConcurrentPool<uint> pool,
        TransferInitializer initializer,
        int wordCount,
        int iterations)
    {
        // UGG override: UGG7001
        // Why: The channel holds one waiting transfer, so the producer waits for the consumer instead of piling up rented blocks.
        Channel<NativeTransfer<uint>> channel =
            Channel.CreateBounded<NativeTransfer<uint>>(
                new BoundedChannelOptions(1)
                {
                    SingleReader = true,
                    SingleWriter = true
                });
        TaskCompletionSource ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        NativeConsumer nativeConsumer = new();
        Task<long> consumer = Task.Run(async () =>
        {
            ready.SetResult();
            await foreach (NativeTransfer<uint> transfer in channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    transfer.Access(nativeConsumer.Action);
                }
                finally
                {
                    transfer.Dispose();
                }
            }

            return nativeConsumer.Checksum;
        });
        await ready.Task.ConfigureAwait(false);
        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            for (int iteration = 0; iteration < iterations; iteration++)
            {
                NativeTransfer<uint>? source = pool.RentTransferable(
                    wordCount,
                    initializer.Action);
                await channel.Writer.WriteAsync(
                    NativeTransfer<uint>.Move(ref source)).ConfigureAwait(false);
            }
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        long result = await consumer.ConfigureAwait(false);
        clock.Stop();
        return new BatchResult(
            result,
            clock.Elapsed.TotalMilliseconds);
    }

    private static long ConsumeUpload(ReadOnlySpan<byte> upload)
    {
        // UGG override: UGG7001
        // Why: An upload below 32 bytes, the size of four 8-byte words, is mixed byte by byte instead of being sampled.
        if (upload.Length < 32)
        {
            long small = upload.Length;
            foreach (ref readonly byte value in upload)
            {
                small = unchecked((small * 397) ^ value);
            }

            return small;
        }

        // The second word starts a word before the middle: at 32 bytes the four reads are the four words.
        int middle = ((upload.Length / 2) - 8) & ~7;
        // UGG override: UGG4002, UGG7001
        // Why: The checksum combines the upload eight bytes at a time, each group read as one little-endian 64-bit word. The slice is eight bytes long, the size of the 64-bit word read from it.
        return unchecked((long)(
            BinaryPrimitives.ReadUInt64LittleEndian(upload)
            ^ BinaryPrimitives.ReadUInt64LittleEndian(upload.Slice(middle, 8))
            ^ BinaryPrimitives.ReadUInt64LittleEndian(upload[^16..])
            ^ BinaryPrimitives.ReadUInt64LittleEndian(upload[^8..])
            ^ (ulong)upload.Length));
    }

    private static async Task<VoxelHandoffWorkerEvidence> RunIsolatedWorkerAsync(
        VoxelHandoffImplementation implementation,
        VoxelHandoffBenchmarkOptions options)
    {
        string processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException(
                "The performance process path is not available.");
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = processPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (string.Equals(
            Path.GetFileNameWithoutExtension(processPath),
            "dotnet",
            StringComparison.OrdinalIgnoreCase))
        {
            process.StartInfo.ArgumentList.Add(
                typeof(VoxelHandoffBenchmark).Assembly.Location);
        }

        AddWorkerArguments(
            process.StartInfo.ArgumentList,
            implementation,
            options);
        process.StartInfo.Environment["DOTNET_TieredCompilation"] = "0";
        process.StartInfo.Environment["DOTNET_TieredPGO"] = "0";
        if (!process.Start())
        {
            throw new InvalidOperationException(
                "The Voxel handoff worker did not start.");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        Task exitTask = process.WaitForExitAsync();
        // UGG override: UGG7001
        // Why: A limit on waiting for another process; a run that reaches it is reported as failed.
        if (await Task.WhenAny(
            exitTask,
            Task.Delay(WorkerDeadline.Hang)).ConfigureAwait(false) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"The {implementation} Voxel handoff worker exceeded {WorkerDeadline.Hang.TotalMinutes} minutes.");
        }

        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The {implementation} Voxel handoff worker failed with exit code {process.ExitCode}: {error}");
        }

        return JsonSerializer.Deserialize<VoxelHandoffWorkerEvidence>(
            output.Trim(),
            CompactJsonOptions)
            ?? throw new InvalidDataException(
                "The Voxel handoff worker did not return evidence.");
    }

    private static void AddWorkerArguments(
        Collection<string> arguments,
        VoxelHandoffImplementation implementation,
        VoxelHandoffBenchmarkOptions options)
    {
        arguments.Add("--voxel-handoff-worker");
        arguments.Add("--implementation");
        arguments.Add(implementation.ToString());
        arguments.Add("--words");
        arguments.Add(options.WordCount.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--iterations");
        arguments.Add(options.Iterations.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--warmup");
        arguments.Add(options.WarmupIterations.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--samples");
        arguments.Add(options.SampleCount.ToString(CultureInfo.InvariantCulture));
        arguments.Add("--seed");
        arguments.Add(options.Seed.ToString(CultureInfo.InvariantCulture));
    }

    private static void ValidatePair(
        VoxelHandoffWorkerEvidence managed,
        VoxelHandoffWorkerEvidence native,
        VoxelHandoffBenchmarkOptions options)
    {
        if (managed.Implementation != VoxelHandoffImplementation.Managed
            || native.Implementation != VoxelHandoffImplementation.Native
            || managed.WordCount != options.WordCount
            || native.WordCount != options.WordCount
            || managed.Iterations != options.Iterations
            || native.Iterations != options.Iterations
            || !managed.ExactParity
            || !native.ExactParity
            || !string.Equals(managed.ExactOutputSha256, native.ExactOutputSha256, StringComparison.Ordinal) || managed.Checksum != native.Checksum)
        {
            throw new InvalidDataException(
                "The paired Voxel handoff evidence is not equivalent.");
        }
    }

    private static VoxelHandoffBenchmarkOptions ParseOptions(string[] args)
    {
        VoxelHandoffBenchmarkOptions options = new(
            ReadInt32Option(args, "--words", DefaultWordCount),
            ReadInt32Option(args, "--iterations", DefaultIterations),
            ReadInt32Option(args, "--warmup", DefaultWarmupIterations),
            ReadInt32Option(args, "--samples", DefaultSampleCount),
            ReadInt32Option(args, "--seed", DefaultSeed));
        ValidateOptions(options);
        return options;
    }

    private static void ValidateOptions(VoxelHandoffBenchmarkOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.WordCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Iterations, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.WarmupIterations, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.SampleCount, nameof(options));
        if ((options.SampleCount & 1) != 0)
        {
            throw new ArgumentException(
                "The Voxel handoff sample count must be even.",
                nameof(options));
        }
    }

    private static int ReadInt32Option(
        string[] args,
        string name,
        int defaultValue)
    {
        string? value = ReadOptionalOption(args, name);
        return value is null
            ? defaultValue
            : int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static string ReadRequiredOption(
        string[] args,
        string name) =>
        ReadOptionalOption(args, name)
        ?? throw new ArgumentException(
            $"The required option '{name}' is missing.",
            nameof(args));

    private static string? ReadOptionalOption(
        string[] args,
        string name)
    {
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static string GetInformationalVersion(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? assembly.GetName().Version?.ToString()
        ?? "unknown";

    private static JsonSerializerOptions CreateJsonOptions(
        bool writeIndented)
    {
        JsonSerializerOptions options = new()
        {
            WriteIndented = writeIndented
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private sealed class TransferInitializer
    {
        private readonly List<uint> _source;

        internal TransferInitializer(List<uint> source)
        {
            _source = source;
            Action = Initialize;
        }

        internal NativeLeaseInitializer<uint> Action { get; }

        private void Initialize(scoped NativeLeaseWriter<uint> writer)
        {
            writer.Write(CollectionsMarshal.AsSpan(_source));
        }
    }

    private sealed class NativeConsumer
    {
        internal NativeConsumer()
        {
            Action = Consume;
        }

        internal NativeLeaseAction<uint> Action { get; }

        internal long Checksum { get; private set; }

        private void Consume(scoped NativeLeaseView<uint> view)
        {
            Checksum = unchecked(
                Checksum
                + ConsumeUpload(
                    MemoryMarshal.AsBytes(view.AsSpan())));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BatchResult(
        long Checksum,
        double ElapsedMilliseconds);
}
