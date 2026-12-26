using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class NativeBuilderWriteRegression
{
    // UGG override: UGG7001
    // Why: A predeclared acceptance limit of this comparison, which a run must not be able to move.
    internal const double RequiredSpeedup = 1.20d;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    private const int WordsPerRecord = 2;
    private static readonly JsonSerializerOptions CompactJson =
        CreateJsonOptions(writeIndented: false);
    private static readonly JsonSerializerOptions IndentedJson =
        CreateJsonOptions(writeIndented: true);

    internal static NativeBuilderWriteOptions DefaultOptions => new(
        RecordsPerBuilder: 100_000,
        WorkerCount: 24,
        SampleCount: 6);

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        NativeBuilderWriteOptions options = ParseOptions(args);
        if (string.Equals(args[0], "--native-builder-write-worker", StringComparison.Ordinal))
        {
            NativeBuilderWriteImplementation implementation = Enum.Parse<
                NativeBuilderWriteImplementation>(
                ReadRequiredOption(args, "--implementation"),
                ignoreCase: true);
            NativeBuilderWriteWorkerEvidence evidence = RunWorker(
                implementation,
                options);
            Console.WriteLine(JsonSerializer.Serialize(
                evidence,
                CompactJson));
            return evidence.ExactParity
                && evidence.CancellationCleanupPassed
                && evidence.ExactlyOnceCleanupPassed
                && HasExpectedNativeOperations(evidence)
                && evidence.TieredCompilationDisabled
                && evidence.TieredPgoDisabled
                    ? 0
                    : 3;
        }

        NativeBuilderWriteReport report = await RunPairedAsync(options).ConfigureAwait(false);
        string json = JsonSerializer.Serialize(report, IndentedJson);
        string? outputPath = ReadOptionalOption(args, "--output");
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
        return HasOption(args, "--enforce") && !report.GatePassed
            ? 4
            : report.ExactParity && report.BalancedOrder
                ? 0
                : 3;
    }

    internal static async Task<NativeBuilderWriteReport> RunPairedAsync(
        NativeBuilderWriteOptions options)
    {
        ValidateOptions(options);
        NativeBuilderWritePairEvidence[] pairs =
            new NativeBuilderWritePairEvidence[options.SampleCount];
        Stopwatch totalClock = Stopwatch.StartNew();
        for (int sampleIndex = 0;
            sampleIndex < options.SampleCount;
            sampleIndex++)
        {
            NativeBuilderWriteImplementation first =
                GetFirstImplementation(sampleIndex);
            NativeBuilderWriteWorkerEvidence firstEvidence =
                await RunIsolatedWorkerAsync(first, options).ConfigureAwait(false);
            NativeBuilderWriteImplementation second = first
                == NativeBuilderWriteImplementation.RepeatedAppend
                    ? NativeBuilderWriteImplementation.BoundedWrite
                    : NativeBuilderWriteImplementation.RepeatedAppend;
            NativeBuilderWriteWorkerEvidence secondEvidence =
                await RunIsolatedWorkerAsync(second, options).ConfigureAwait(false);
            NativeBuilderWriteWorkerEvidence append = first
                == NativeBuilderWriteImplementation.RepeatedAppend
                    ? firstEvidence
                    : secondEvidence;
            NativeBuilderWriteWorkerEvidence direct = first
                == NativeBuilderWriteImplementation.BoundedWrite
                    ? firstEvidence
                    : secondEvidence;
            ValidatePair(append, direct);
            pairs[sampleIndex] = new NativeBuilderWritePairEvidence(
                sampleIndex,
                first,
                append,
                direct,
                append.ElapsedMilliseconds
                    / direct.ElapsedMilliseconds);
        }

        totalClock.Stop();
        NativeBuilderWriteBinaryIdentity runtimeIdentity =
            CreateBinaryIdentity(typeof(NativeBuilder<>).Assembly);
        NativeBuilderWriteBinaryIdentity benchmarkIdentity =
            CreateBinaryIdentity(
                typeof(NativeBuilderWriteRegression).Assembly);
        // UGG override: UGG7001
        // Why: A full Git commit id has forty characters.
        bool binaryIdentity = string.Equals(runtimeIdentity.SourceCommit
, benchmarkIdentity.SourceCommit, StringComparison.Ordinal) && runtimeIdentity.SourceCommit.Length == 40;
        double[] speedups = pairs
            .Select(static pair => pair.AppendToWriteSpeedup)
            .ToArray();
        double mean = speedups.Average();
        double aggregate = pairs.Sum(static pair =>
                pair.RepeatedAppend.ElapsedMilliseconds)
            / pairs.Sum(static pair =>
                pair.BoundedWrite.ElapsedMilliseconds);
        double lower =
            PairedBenchmarkStatistics.ConfidenceLower95(speedups);
        bool parity = pairs.All(static pair =>
            pair.RepeatedAppend.ExactParity
            && pair.BoundedWrite.ExactParity
            && string.Equals(pair.RepeatedAppend.OutputSha256
, pair.BoundedWrite.OutputSha256, StringComparison.Ordinal) && pair.RepeatedAppend.Checksum
                == pair.BoundedWrite.Checksum);
        bool balanced = pairs.Count(static pair =>
                pair.FirstImplementation
                    == NativeBuilderWriteImplementation.RepeatedAppend)
            == options.SampleCount / 2
            && pairs.Count(static pair =>
                pair.FirstImplementation
                    == NativeBuilderWriteImplementation.BoundedWrite)
                == options.SampleCount / 2;
        bool runtimeConfiguration = pairs.All(static pair =>
            pair.RepeatedAppend.TieredCompilationDisabled
            && pair.RepeatedAppend.TieredPgoDisabled
            && pair.BoundedWrite.TieredCompilationDisabled
            && pair.BoundedWrite.TieredPgoDisabled);
        bool boundedNativeAllocations = pairs.All(static pair =>
            HasExpectedNativeOperations(pair.RepeatedAppend)
            && HasExpectedNativeOperations(pair.BoundedWrite));
        bool cleanup = pairs.All(static pair =>
            pair.RepeatedAppend.CancellationCleanupPassed
            && pair.RepeatedAppend.ExactlyOnceCleanupPassed
            && pair.BoundedWrite.CancellationCleanupPassed
            && pair.BoundedWrite.ExactlyOnceCleanupPassed);
        // UGG override: UGG7001
        // Why: The acceptance gate needs at least two million records across all workers, so a smaller run cannot pass. The acceptance gate only counts a run with exactly twenty-four workers, so any other worker count cannot pass.
        bool productionShape = options.WorkerCount == 24
            && checked((long)options.WorkerCount
                * options.RecordsPerBuilder) >= 2_000_000;
        bool gatePassed = EvaluateGate(
            parity,
            balanced,
            runtimeConfiguration,
            boundedNativeAllocations,
            cleanup,
            productionShape,
            binaryIdentity,
            mean,
            aggregate,
            lower);
        return new NativeBuilderWriteReport(
            runtimeIdentity.SourceCommit,
            runtimeIdentity,
            benchmarkIdentity,
            options,
            pairs,
            pairs.Average(static pair =>
                pair.RepeatedAppend.ElapsedMilliseconds),
            pairs.Average(static pair =>
                pair.BoundedWrite.ElapsedMilliseconds),
            mean,
            aggregate,
            lower,
            pairs.Average(static pair =>
                pair.RepeatedAppend.RecordsPerSecond),
            pairs.Average(static pair =>
                pair.BoundedWrite.RecordsPerSecond),
            pairs.Average(static pair =>
                (double)pair.RepeatedAppend.ManagedAllocatedBytes),
            pairs.Average(static pair =>
                (double)pair.BoundedWrite.ManagedAllocatedBytes),
            pairs.Max(static pair =>
                pair.RepeatedAppend.PeakWorkingSetBytes),
            pairs.Max(static pair =>
                pair.BoundedWrite.PeakWorkingSetBytes),
            parity,
            balanced,
            runtimeConfiguration,
            boundedNativeAllocations,
            cleanup,
            productionShape,
            binaryIdentity,
            gatePassed,
            totalClock.Elapsed.TotalMilliseconds,
            DateTimeOffset.UtcNow);
    }

    internal static NativeBuilderWriteWorkerEvidence RunWorker(
        NativeBuilderWriteImplementation implementation,
        NativeBuilderWriteOptions options)
    {
        ValidateOptions(options);
        NativeMemoryTestHooks.Reset();
        Stopwatch setupClock = Stopwatch.StartNew();
        BuilderWriteExecution execution = new(options);
        setupClock.Stop();

        Stopwatch verificationClock = Stopwatch.StartNew();
        string expectedHash = ComputeExpectedHash(options);
        string outputHash = execution.ComputeExactHash(
            implementation);
        long expectedChecksum = ComputeExpectedChecksum(options);
        verificationClock.Stop();
        bool exactParity = string.Equals(outputHash, expectedHash, StringComparison.Ordinal);

        Stopwatch warmupClock = Stopwatch.StartNew();
        long warmupChecksum = execution.RunBatch(implementation);
        warmupClock.Stop();
        exactParity &= warmupChecksum == expectedChecksum;
        bool cancellationCleanup = BuilderWriteExecution.ProbeCancellation();
        bool exactlyOnceCleanup = BuilderWriteExecution.ProbeExactlyOnceCleanup();

        long allocationsBefore = execution.NativeAllocationCount;
        long freesBefore = execution.NativeFreeCount;
        long retainedBefore = execution.RetainedBytes;
        (int keptCountBefore, long keptBytesBefore) =
            NativeKeptEvidence.InCurrentEpoch<uint>();
        long allocatedBefore = GC.GetTotalAllocatedBytes(
            precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        long workingSetBefore = process.WorkingSet64;
        Stopwatch measuredClock = Stopwatch.StartNew();
        long measuredChecksum = execution.RunBatch(implementation);
        measuredClock.Stop();
        long allocated = GC.GetTotalAllocatedBytes(
            precise: true) - allocatedBefore;
        process.Refresh();
        long workingSetAfter = process.WorkingSet64;
        long peakWorkingSet = process.PeakWorkingSet64;
        long allocationsAfter = execution.NativeAllocationCount;
        long freesAfter = execution.NativeFreeCount;
        long retainedAfter = execution.RetainedBytes;
        (int keptCountAfter, long keptBytesAfter) =
            NativeKeptEvidence.InCurrentEpoch<uint>();
        exactParity &= measuredChecksum == expectedChecksum;
        long records = checked(
            (long)options.WorkerCount
            * options.RecordsPerBuilder);
        long callCount = implementation
            == NativeBuilderWriteImplementation.RepeatedAppend
                ? records
                : options.WorkerCount;
        double elapsedMilliseconds =
            measuredClock.Elapsed.TotalMilliseconds;
        return new NativeBuilderWriteWorkerEvidence(
            implementation,
            options.WorkerCount,
            options.RecordsPerBuilder,
            records,
            checked(records * WordsPerRecord),
            callCount,
            setupClock.Elapsed.TotalMilliseconds,
            verificationClock.Elapsed.TotalMilliseconds,
            warmupClock.Elapsed.TotalMilliseconds,
            elapsedMilliseconds,
            records / (elapsedMilliseconds / 1000d),
            allocated,
            GC.CollectionCount(0) - gen0Before,
            GC.CollectionCount(1) - gen1Before,
            GC.CollectionCount(2) - gen2Before,
            workingSetBefore,
            workingSetAfter,
            peakWorkingSet,
            GC.GetGCMemoryInfo().HeapSizeBytes,
            allocationsAfter - allocationsBefore,
            freesAfter - freesBefore,
            retainedBefore,
            retainedAfter,
            keptCountBefore,
            keptCountAfter,
            keptBytesBefore,
            keptBytesAfter,
            outputHash,
            measuredChecksum,
            exactParity,
            cancellationCleanup,
            exactlyOnceCleanup,
            string.Equals(
                Environment.GetEnvironmentVariable(
                    "DOTNET_TieredCompilation"),
                "0",
                StringComparison.Ordinal),
            string.Equals(
                Environment.GetEnvironmentVariable(
                    "DOTNET_TieredPGO"),
                "0",
                StringComparison.Ordinal));
    }

    internal static NativeBuilderWriteImplementation GetFirstImplementation(
        int sampleIndex) =>
        (sampleIndex & 1) == 0
            ? NativeBuilderWriteImplementation.RepeatedAppend
            : NativeBuilderWriteImplementation.BoundedWrite;

    // UGG override: UGG7001
    // Why: One means equal speed, so the lower confidence bound must show that bounded writing is faster than repeated appending.
    internal static bool EvaluateGate(
        bool exactParity,
        bool balancedOrder,
        bool runtimeConfiguration,
        bool boundedNativeAllocations,
        bool cleanup,
        bool productionShape,
        bool binaryIdentity,
        double meanSpeedup,
        double aggregateSpeedup,
        double confidenceLower95) =>
        exactParity
        && balancedOrder
        && runtimeConfiguration
        && boundedNativeAllocations
        && cleanup
        && productionShape
        && binaryIdentity
        && meanSpeedup >= RequiredSpeedup
        && aggregateSpeedup >= RequiredSpeedup
        && confidenceLower95 > 1d;

    // A builder takes a block NAM kept for reuse when one fits, which records
    // no allocation, and its disposed transfer keeps the block again. So each
    // builder allocates at most one block, every block allocated is freed or
    // kept, and kept storage is all that stays retained.
    internal static bool HasExpectedNativeOperations(
        NativeBuilderWriteWorkerEvidence evidence) =>
        evidence.NativeAllocationCountDelta <= evidence.WorkerCount
        && evidence.NativeAllocationCountDelta - evidence.NativeFreeCountDelta
            == evidence.NativeKeptCountAfter - evidence.NativeKeptCountBefore
        && evidence.NativeRetainedBytesBefore == evidence.NativeKeptBytesBefore
        && evidence.NativeRetainedBytesAfter == evidence.NativeKeptBytesAfter;

    private static async Task<NativeBuilderWriteWorkerEvidence>
        RunIsolatedWorkerAsync(
            NativeBuilderWriteImplementation implementation,
            NativeBuilderWriteOptions options)
    {
        string processPath =
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
            ?? "dotnet";
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = processPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.StartInfo.ArgumentList.Add(
            typeof(NativeBuilderWriteRegression).Assembly.Location);
        process.StartInfo.ArgumentList.Add(
            "--native-builder-write-worker");
        process.StartInfo.ArgumentList.Add("--implementation");
        process.StartInfo.ArgumentList.Add(
            implementation.ToString());
        AddOption(
            process.StartInfo,
            "--records-per-builder",
            options.RecordsPerBuilder);
        AddOption(
            process.StartInfo,
            "--workers",
            options.WorkerCount);
        AddOption(
            process.StartInfo,
            "--samples",
            options.SampleCount);
        process.StartInfo.Environment["DOTNET_TieredCompilation"] = "0";
        process.StartInfo.Environment["DOTNET_TieredPGO"] = "0";
        if (!process.Start())
        {
            throw new InvalidOperationException(
                "The builder write benchmark worker did not start.");
        }

        Task<string> outputTask =
            process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask =
            process.StandardError.ReadToEndAsync();
        Task exitTask = process.WaitForExitAsync();
        // UGG override: UGG7001
        // Why: A limit on waiting for another process; a run that reaches it is reported as failed.
        if (await Task.WhenAny(
                exitTask,
                Task.Delay(WorkerDeadline.Hang)).ConfigureAwait(false) != exitTask)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"The builder write benchmark worker exceeded {WorkerDeadline.Hang.TotalMinutes} minutes.");
        }

        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The builder write benchmark worker failed with exit code {process.ExitCode}: {error}");
        }

        string json = output.Split(
                ["\r\n", "\n"],
                StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?? throw new InvalidDataException(
                "The builder write benchmark worker produced no evidence.");
        return JsonSerializer.Deserialize<
                NativeBuilderWriteWorkerEvidence>(json, CompactJson)
            ?? throw new InvalidDataException(
                "The builder write benchmark evidence is invalid.");
    }

    private static void ValidatePair(
        NativeBuilderWriteWorkerEvidence append,
        NativeBuilderWriteWorkerEvidence direct)
    {
        if (!append.ExactParity
            || !direct.ExactParity
            || !string.Equals(append.OutputSha256, direct.OutputSha256, StringComparison.Ordinal) || append.Checksum != direct.Checksum
            || append.RecordCount != direct.RecordCount
            || append.WordCount != direct.WordCount)
        {
            throw new InvalidDataException(
                "The paired builder write outputs are not equal.");
        }

        if (!append.TieredCompilationDisabled
            || !append.TieredPgoDisabled
            || !direct.TieredCompilationDisabled
            || !direct.TieredPgoDisabled)
        {
            throw new InvalidOperationException(
                "The builder write runtime settings are invalid.");
        }
    }

    private static string ComputeExpectedHash(
        NativeBuilderWriteOptions options)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(
            HashAlgorithmName.SHA256);
        uint[] values = new uint[checked(
            options.RecordsPerBuilder * WordsPerRecord)];
        for (int workerIndex = 0;
            workerIndex < options.WorkerCount;
            workerIndex++)
        {
            FillValues(values, workerIndex);
            hash.AppendData(MemoryMarshal.AsBytes(values.AsSpan()));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static long ComputeExpectedChecksum(
        NativeBuilderWriteOptions options)
    {
        uint[] values = new uint[checked(
            options.RecordsPerBuilder * WordsPerRecord)];
        long checksum = 0;
        for (int workerIndex = 0;
            workerIndex < options.WorkerCount;
            workerIndex++)
        {
            FillValues(values, workerIndex);
            checksum = CombineChecksum(
                checksum,
                ComputeChecksum(values));
        }

        return checksum;
    }

    private static void FillValues(
        Span<uint> values,
        int workerIndex)
    {
        int recordCount = values.Length / WordsPerRecord;
        for (int recordIndex = 0;
            recordIndex < recordCount;
            recordIndex++)
        {
            WriteRecord(
                values,
                recordIndex,
                recordIndex,
                workerIndex);
        }
    }

    private static void WriteRecord(
        Span<uint> values,
        int destinationRecordIndex,
        int recordIndex,
        int workerIndex)
    {
        uint first = unchecked(
            (uint)recordIndex * 747_796_405U
            + (uint)workerIndex * 2_891_336_453U
            + 0x9E37_79B9U);
        int offset = destinationRecordIndex * WordsPerRecord;
        values[offset] = first;
        values[offset + 1] = unchecked(
            (first << 13)
            | (first >> 19)) ^ 0x85EB_CA6BU;
    }

    private static long ComputeChecksum(ReadOnlySpan<uint> values)
    {
        ulong checksum = 14_695_981_039_346_656_037UL;
        foreach (ref readonly uint value in values)
        {
            checksum = unchecked(
                (checksum ^ value)
                * 1_099_511_628_211UL);
        }

        return unchecked((long)checksum);
    }

    private static long CombineChecksum(
        long current,
        long next) =>
        unchecked(current * 31 + next);

    private static NativeBuilderWriteOptions ParseOptions(
        string[] args)
    {
        NativeBuilderWriteOptions options = DefaultOptions;
        return options with
        {
            RecordsPerBuilder = ReadIntOption(
                args,
                "--records-per-builder",
                options.RecordsPerBuilder),
            WorkerCount = ReadIntOption(
                args,
                "--workers",
                options.WorkerCount),
            SampleCount = ReadIntOption(
                args,
                "--samples",
                options.SampleCount)
        };
    }

    private static void ValidateOptions(
        NativeBuilderWriteOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.RecordsPerBuilder, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.WorkerCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.SampleCount, nameof(options));
        if ((options.SampleCount & 1) != 0)
        {
            throw new ArgumentException(
                "The sample count must be positive and even.",
                nameof(options));
        }

        _ = checked(
            options.RecordsPerBuilder * WordsPerRecord);
    }

    private static int ReadIntOption(
        string[] args,
        string name,
        int fallback)
    {
        string? value = ReadOptionalOption(args, name);
        return value is null
            ? fallback
            : int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static string ReadRequiredOption(
        string[] args,
        string name) =>
        ReadOptionalOption(args, name)
        ?? throw new ArgumentException(
            $"The required option {name} is missing.", nameof(args));

    private static string? ReadOptionalOption(
        string[] args,
        string name)
    {
        for (int index = 0;
            index < args.Length - 1;
            index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static bool HasOption(
        string[] args,
        string name) =>
        args.Contains(name, StringComparer.Ordinal);

    private static void AddOption(
        ProcessStartInfo startInfo,
        string name,
        int value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(
            value.ToString(CultureInfo.InvariantCulture));
    }

    private static JsonSerializerOptions CreateJsonOptions(
        bool writeIndented)
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = writeIndented
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static NativeBuilderWriteBinaryIdentity CreateBinaryIdentity(
        Assembly assembly)
    {
        string path = assembly.Location;
        string informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
            ?? string.Empty;
        int separator = informationalVersion.LastIndexOf('+');
        string sourceCommit = separator >= 0
            ? informationalVersion[(separator + 1)..]
            : string.Empty;
        using FileStream stream = File.OpenRead(path);
        using SHA256 hash = SHA256.Create();
        return new NativeBuilderWriteBinaryIdentity(
            assembly.GetName().Name ?? string.Empty,
            informationalVersion,
            sourceCommit,
            Convert.ToHexString(hash.ComputeHash(stream)));
    }

    private sealed class BuilderWriteExecution
    {
        private readonly BuilderWriteWorker[] _workers;
        private readonly long[] _checksums;
        private readonly ParallelOptions _parallelOptions;

        internal BuilderWriteExecution(
            NativeBuilderWriteOptions options)
        {
            _workers = Enumerable.Range(0, options.WorkerCount)
                .Select(index => new BuilderWriteWorker(
                    index,
                    options.RecordsPerBuilder))
                .ToArray();
            _checksums = new long[options.WorkerCount];
            _parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = options.WorkerCount
            };
        }

        // These session-shaped metrics intentionally expose one consistent probe facade.
#pragma warning disable CA1822
        internal long NativeAllocationCount =>
            NativeMemoryTestHooks.Snapshot().AllocationCount;

        internal long NativeFreeCount =>
            NativeMemoryTestHooks.Snapshot().FreeCount;

        internal long RetainedBytes =>
            NativeMemoryTestHooks.Snapshot().OutstandingNativeBytes;
#pragma warning restore CA1822

        internal string ComputeExactHash(
            NativeBuilderWriteImplementation implementation)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(
                HashAlgorithmName.SHA256);
            foreach (BuilderWriteWorker worker in _workers)
            {
                uint[] values = worker.BuildCopy(implementation);
                hash.AppendData(MemoryMarshal.AsBytes(values.AsSpan()));
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }

        internal long RunBatch(
            NativeBuilderWriteImplementation implementation)
        {
            Parallel.For(
                0,
                _workers.Length,
                _parallelOptions,
                index =>
                {
                    _checksums[index] =
                        _workers[index].Run(implementation);
                });
            long checksum = 0;
            foreach (long value in _checksums)
            {
                checksum = CombineChecksum(checksum, value);
            }

            return checksum;
        }

        internal static bool ProbeCancellation() =>
            BuilderWriteWorker.ProbeCancellation();

        internal static bool ProbeExactlyOnceCleanup() =>
            BuilderWriteWorker.ProbeExactlyOnceCleanup();

    }

    private sealed class BuilderWriteWorker
    {
        private readonly int _workerIndex;
        private readonly int _recordCount;
        private readonly int _wordCount;

        internal BuilderWriteWorker(
            int workerIndex,
            int recordCount)
        {
            _workerIndex = workerIndex;
            _recordCount = recordCount;
            _wordCount = checked(recordCount * WordsPerRecord);
        }

        internal uint[] BuildCopy(
            NativeBuilderWriteImplementation implementation)
        {
            NativeTransfer<uint> transfer = Build(implementation);
            try
            {
                return transfer.Read(
                    static view => view.AsSpan().ToArray());
            }
            finally
            {
                transfer.Dispose();
            }
        }

        internal long Run(
            NativeBuilderWriteImplementation implementation)
        {
            NativeTransfer<uint> transfer = Build(implementation);
            try
            {
                return transfer.Read(static view =>
                    ComputeChecksum(view.AsSpan()));
            }
            finally
            {
                transfer.Dispose();
            }
        }

        internal static bool ProbeCancellation()
        {
            using CancellationTokenSource cancellation = new();
            NativeBuilder<uint> builder = new(
                preLease: 2);
            bool canceled = false;
            try
            {
                builder.Borrow(
                    (scoped ref NativeBuilderBorrow<uint> borrow) =>
                    {
                        borrow.Write(
                            2,
                            static writer =>
                            {
                                writer.AsSpan()[0] = 1;
                                writer.Commit(1);
                            });
                        cancellation.Cancel();
                    },
                    cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            finally
            {
                builder.Dispose();
            }

            return canceled
                && NativeKeptEvidence.IsBalanced<uint>(
                    NativeMemoryTestHooks.Snapshot());
        }

        internal static bool ProbeExactlyOnceCleanup()
        {
            using NativeBuilder<uint> builder =
                new(preLease: 2);
            builder.Borrow(
                static (scoped ref NativeBuilderBorrow<uint> borrow) =>
                {
                    borrow.Write(
                        2,
                        static writer =>
                        {
                            writer.AsSpan().Fill(1);
                            writer.Commit(2);
                        });
                });
            NativeTransfer<uint> transfer = builder.Complete();
            transfer.Dispose();
            bool secondDisposeFailed = false;
            try
            {
                transfer.Dispose();
            }
            catch (ObjectDisposedException)
            {
                secondDisposeFailed = true;
            }

            return secondDisposeFailed
                && NativeKeptEvidence.IsBalanced<uint>(
                    NativeMemoryTestHooks.Snapshot());
        }

        private NativeTransfer<uint> Build(
            NativeBuilderWriteImplementation implementation)
        {
            using NativeBuilder<uint> builder =
                new(preLease: _wordCount);
            if (implementation
                == NativeBuilderWriteImplementation.RepeatedAppend)
            {
                Span<uint> record = stackalloc uint[WordsPerRecord];
                for (int recordIndex = 0;
                    recordIndex < _recordCount;
                    recordIndex++)
                {
                    WriteRecord(
                        record,
                        destinationRecordIndex: 0,
                        recordIndex,
                        _workerIndex);
                    builder.Append(record);
                }
            }
            else
            {
                builder.Borrow(EmitThroughNestedHelpers);
            }

            return builder.Complete();
        }

        private void EmitThroughNestedHelpers(
            scoped ref NativeBuilderBorrow<uint> borrow) =>
            EmitThroughNestedBorrow(
                ref borrow,
                _wordCount,
                _workerIndex);

        private static void EmitThroughNestedBorrow(
            scoped ref NativeBuilderBorrow<uint> borrow,
            int wordCount,
            int workerIndex)
        {
            borrow.Write(
                wordCount,
                writer => WritePackedWords(
                    ref writer,
                    workerIndex));
        }

        private static void WritePackedWords(
            scoped ref NativeBuilderWriter<uint> writer,
            int workerIndex)
        {
            Span<uint> values = writer.AsSpan();
            FillValues(values, workerIndex);
            writer.Commit(values.Length);
        }
    }
}

internal enum NativeBuilderWriteImplementation
{
    RepeatedAppend,
    BoundedWrite
}

internal sealed record NativeBuilderWriteOptions(
    int RecordsPerBuilder,
    int WorkerCount,
    int SampleCount);

internal sealed record NativeBuilderWriteWorkerEvidence(
    NativeBuilderWriteImplementation Implementation,
    int WorkerCount,
    int RecordsPerBuilder,
    long RecordCount,
    long WordCount,
    long BuilderOperationCallCount,
    double SetupMilliseconds,
    double VerificationMilliseconds,
    double WarmupMilliseconds,
    double ElapsedMilliseconds,
    double RecordsPerSecond,
    long ManagedAllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterBytes,
    long PeakWorkingSetBytes,
    long ManagedHeapBytes,
    long NativeAllocationCountDelta,
    long NativeFreeCountDelta,
    long NativeRetainedBytesBefore,
    long NativeRetainedBytesAfter,
    int NativeKeptCountBefore,
    int NativeKeptCountAfter,
    long NativeKeptBytesBefore,
    long NativeKeptBytesAfter,
    string OutputSha256,
    long Checksum,
    bool ExactParity,
    bool CancellationCleanupPassed,
    bool ExactlyOnceCleanupPassed,
    bool TieredCompilationDisabled,
    bool TieredPgoDisabled);

internal sealed record NativeBuilderWritePairEvidence(
    int SampleIndex,
    NativeBuilderWriteImplementation FirstImplementation,
    NativeBuilderWriteWorkerEvidence RepeatedAppend,
    NativeBuilderWriteWorkerEvidence BoundedWrite,
    double AppendToWriteSpeedup);

internal sealed record NativeBuilderWriteBinaryIdentity(
    string AssemblyName,
    string InformationalVersion,
    string SourceCommit,
    string Sha256);

internal sealed record NativeBuilderWriteReport(
    string SourceCommit,
    NativeBuilderWriteBinaryIdentity RuntimeBinary,
    NativeBuilderWriteBinaryIdentity BenchmarkBinary,
    NativeBuilderWriteOptions Options,
    IReadOnlyList<NativeBuilderWritePairEvidence> Pairs,
    double RepeatedAppendMeanMilliseconds,
    double BoundedWriteMeanMilliseconds,
    double MeanSpeedup,
    double AggregateSpeedup,
    double ConfidenceLower95,
    double RepeatedAppendMeanRecordsPerSecond,
    double BoundedWriteMeanRecordsPerSecond,
    double RepeatedAppendMeanManagedAllocatedBytes,
    double BoundedWriteMeanManagedAllocatedBytes,
    long RepeatedAppendMaximumPeakWorkingSetBytes,
    long BoundedWriteMaximumPeakWorkingSetBytes,
    bool ExactParity,
    bool BalancedOrder,
    bool RuntimeConfigurationPassed,
    bool BoundedNativeAllocationsPassed,
    bool CleanupPassed,
    bool ProductionShapePassed,
    bool BinaryIdentityPassed,
    bool GatePassed,
    double TotalElapsedMilliseconds,
    DateTimeOffset CompletedAtUtc);
