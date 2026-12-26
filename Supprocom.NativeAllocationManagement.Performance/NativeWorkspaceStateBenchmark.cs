using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class NativeWorkspaceStateBenchmark
{
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their map count.
    internal const int RequiredMapCount = 729;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    internal const int RequiredMapSize = 160;
    internal const int RequiredValueCount =
        RequiredMapSize * RequiredMapSize;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    internal const int RequiredWorkspaceLength =
        RequiredValueCount * 2;
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their worker count.
    internal const int RequiredWorkerCount = 24;
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their fixed seed for the input data.
    internal const long RequiredSeed = 123_456;
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their sample count.
    internal const int RequiredSampleCount = 6;
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their warm-up count.
    internal const int RequiredWarmupCount = 2;
    // UGG override: UGG7001
    // Why: The gate passes only a run with the default options, and this is their number of measurement passes.
    internal const int RequiredMeasurementPassCount = 12;
    // UGG override: UGG7001
    // Why: A predeclared acceptance limit of this comparison, which a run must not be able to move.
    internal const double RequiredConfidenceLower95 = 0.98d;

    // UGG override: UGG7001
    // Why: A published constant of the FNV-1a hash.
    private const ulong FnvOffset = 14_695_981_039_346_656_037UL;
    // UGG override: UGG7001
    // Why: A published constant of the FNV-1a hash.
    private const ulong FnvPrime = 1_099_511_628_211UL;
    private static readonly JsonSerializerOptions CompactJson = new();
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true
    };

    internal static NativeWorkspaceStateOptions DefaultOptions => new(
        MapCount: RequiredMapCount,
        MapSize: RequiredMapSize,
        WorkspaceLength: RequiredWorkspaceLength,
        WorkerCount: RequiredWorkerCount,
        SampleCount: RequiredSampleCount,
        WarmupCount: RequiredWarmupCount,
        MeasurementPassCount: RequiredMeasurementPassCount,
        Seed: RequiredSeed);

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        NativeWorkspaceStateOptions options = ParseOptions(args);
        if (string.Equals(args[0], "--native-workspace-state-worker", StringComparison.Ordinal))
        {
            NativeWorkspaceStateImplementation implementation = Enum.Parse<
                NativeWorkspaceStateImplementation>(
                ReadRequiredOption(args, "--implementation"),
                ignoreCase: true);
            NativeWorkspaceStateWorkerEvidence evidence = RunWorker(
                implementation,
                options);
            Console.WriteLine(JsonSerializer.Serialize(
                evidence,
                CompactJson));
            return evidence.Completed
                && evidence.CancellationCleanupPassed
                && evidence.ExactlyOnceCleanupPassed
                && evidence.TieredCompilationDisabled
                && evidence.TieredPgoDisabled
                    ? 0
                    : 3;
        }


        if (string.Equals(args[0], "--native-workspace-state-pair-worker", StringComparison.Ordinal))
        {
            int sampleIndex = ReadIntOption(
                args,
                "--sample-index",
                defaultValue: -1);
            NativeWorkspaceStateIsolatedPairEvidence pair =
                RunSharedPairWorker(sampleIndex, options);
            Console.WriteLine(JsonSerializer.Serialize(
                pair,
                CompactJson));
            return pair.Evidence.All(static result =>
                result.Completed
                && result.CancellationCleanupPassed
                && result.ExactlyOnceCleanupPassed
                && result.TieredCompilationDisabled
                && result.TieredPgoDisabled)
                    ? 0
                    : 3;
        }

        NativeWorkspaceStateReport report = await RunPairedAsync(options).ConfigureAwait(false);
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

    internal static async Task<NativeWorkspaceStateReport> RunPairedAsync(
        NativeWorkspaceStateOptions options)
    {
        ValidateOptions(options);
        NativeWorkspaceStatePairEvidence[] pairs =
            new NativeWorkspaceStatePairEvidence[options.SampleCount];
        Stopwatch totalClock = Stopwatch.StartNew();
        for (int sampleIndex = 0;
            sampleIndex < options.SampleCount;
            sampleIndex++)
        {
            NativeWorkspaceStateIsolatedPairEvidence isolated =
                await RunIsolatedPairAsync(sampleIndex, options).ConfigureAwait(false);
            NativeWorkspaceStateImplementation[] order =
                isolated.ImplementationOrder.ToArray();
            Dictionary<
                NativeWorkspaceStateImplementation,
                NativeWorkspaceStateWorkerEvidence> evidence = isolated
                    .Evidence
                    .ToDictionary(static result =>
                        result.Implementation);

            NativeWorkspaceStateWorkerEvidence managed = evidence[
                NativeWorkspaceStateImplementation.ManagedArray];
            NativeWorkspaceStateWorkerEvidence capturing = evidence[
                NativeWorkspaceStateImplementation.CapturingWorkspace];
            NativeWorkspaceStateWorkerEvidence explicitState = evidence[
                NativeWorkspaceStateImplementation.ExplicitStateWorkspace];
            ValidatePair(managed, capturing, explicitState);
            pairs[sampleIndex] = new NativeWorkspaceStatePairEvidence(
                sampleIndex,
                order,
                managed,
                capturing,
                explicitState,
                managed.ElapsedMilliseconds
                    / explicitState.ElapsedMilliseconds,
                capturing.ElapsedMilliseconds
                    / explicitState.ElapsedMilliseconds);
        }

        totalClock.Stop();
        NativeWorkspaceStateBinaryIdentity runtimeIdentity =
            CreateBinaryIdentity(typeof(NativeWorkspace<>).Assembly);
        NativeWorkspaceStateBinaryIdentity benchmarkIdentity =
            CreateBinaryIdentity(
                typeof(NativeWorkspaceStateBenchmark).Assembly);
        // UGG override: UGG7001
        // Why: A full Git commit id has forty characters.
        bool binaryIdentity = string.Equals(runtimeIdentity.SourceCommit
, benchmarkIdentity.SourceCommit, StringComparison.Ordinal) && runtimeIdentity.SourceCommit.Length == 40;
        double[] managedSpeedups = pairs
            .Select(static pair => pair.ManagedToExplicitStateSpeedup)
            .ToArray();
        double meanSpeedup = managedSpeedups.Average();
        double aggregateSpeedup = pairs.Sum(static pair =>
                pair.Managed.ElapsedMilliseconds)
            / pairs.Sum(static pair =>
                pair.ExplicitState.ElapsedMilliseconds);
        double confidenceLower95 =
            PairedBenchmarkStatistics.ConfidenceLower95(managedSpeedups);
        bool exactParity = pairs.All(static pair => string.Equals(pair.Managed.OutputSha256, pair.Capturing.OutputSha256, StringComparison.Ordinal) && string.Equals(pair.Managed.OutputSha256
, pair.ExplicitState.OutputSha256, StringComparison.Ordinal) && pair.Managed.WorkerChecksums.SequenceEqual(
                pair.Capturing.WorkerChecksums)
            && pair.Managed.WorkerChecksums.SequenceEqual(
                pair.ExplicitState.WorkerChecksums));
        bool balancedOrder = IsBalancedOrder(pairs);
        bool runtimeConfiguration = pairs.All(static pair =>
            pair.Managed.TieredCompilationDisabled
            && pair.Managed.TieredPgoDisabled
            && pair.Capturing.TieredCompilationDisabled
            && pair.Capturing.TieredPgoDisabled
            && pair.ExplicitState.TieredCompilationDisabled
            && pair.ExplicitState.TieredPgoDisabled);
        bool zeroFreshSegments = pairs.All(static pair =>
            pair.Capturing.NativeFreshSegmentAllocationDelta == 0
            && pair.ExplicitState.NativeFreshSegmentAllocationDelta == 0);
        bool cleanup = pairs.All(static pair =>
            pair.Capturing.CancellationCleanupPassed
            && pair.Capturing.ExactlyOnceCleanupPassed
            && pair.ExplicitState.CancellationCleanupPassed
            && pair.ExplicitState.ExactlyOnceCleanupPassed);
        double managedTotalAllocationMean = pairs.Average(static pair =>
            (double)pair.Managed.SetupManagedAllocatedBytes
                + pair.Managed.ManagedAllocatedBytes);
        double explicitStateTotalAllocationMean = pairs.Average(
            static pair =>
                (double)pair.ExplicitState.SetupManagedAllocatedBytes
                    + pair.ExplicitState.ManagedAllocatedBytes);
        bool allocationAdvantage = explicitStateTotalAllocationMean
            < managedTotalAllocationMean;
        bool productionShape = options == DefaultOptions;
        bool gatePassed = EvaluateGate(
            exactParity,
            balancedOrder,
            runtimeConfiguration,
            zeroFreshSegments,
            cleanup,
            allocationAdvantage,
            productionShape,
            binaryIdentity,
            meanSpeedup,
            aggregateSpeedup,
            confidenceLower95);
        return new NativeWorkspaceStateReport(
            runtimeIdentity.SourceCommit,
            runtimeIdentity,
            benchmarkIdentity,
            options,
            pairs,
            pairs.Average(static pair =>
                pair.Managed.ElapsedMilliseconds),
            pairs.Average(static pair =>
                pair.Capturing.ElapsedMilliseconds),
            pairs.Average(static pair =>
                pair.ExplicitState.ElapsedMilliseconds),
            meanSpeedup,
            aggregateSpeedup,
            confidenceLower95,
            pairs.Average(static pair =>
                pair.CapturingToExplicitStateSpeedup),
            managedTotalAllocationMean,
            pairs.Average(static pair =>
                (double)pair.Capturing.SetupManagedAllocatedBytes
                    + pair.Capturing.ManagedAllocatedBytes),
            explicitStateTotalAllocationMean,
            pairs.Max(static pair =>
                pair.Managed.PeakWorkingSetBytes),
            pairs.Max(static pair =>
                pair.Capturing.PeakWorkingSetBytes),
            pairs.Max(static pair =>
                pair.ExplicitState.PeakWorkingSetBytes),
            exactParity,
            balancedOrder,
            runtimeConfiguration,
            zeroFreshSegments,
            cleanup,
            allocationAdvantage,
            productionShape,
            binaryIdentity,
            gatePassed,
            totalClock.Elapsed.TotalMilliseconds,
            DateTimeOffset.UtcNow);
    }

    internal static NativeWorkspaceStateWorkerEvidence RunWorker(
        NativeWorkspaceStateImplementation implementation,
        NativeWorkspaceStateOptions options)
    {
        ValidateOptions(options);
        NativeMemoryStatistics nativeBaseline =
            NativeMemoryDiagnostics.Snapshot();
        Stopwatch setupClock = Stopwatch.StartNew();
        var execution = new WorkspaceExecution(options);
        setupClock.Stop();
        long setupManagedAllocatedBytes =
            execution.ReadSetupAllocatedBytes(implementation);
        double warmupMilliseconds = 0d;
        double elapsedMilliseconds = 0d;
        double[] measurementPassMilliseconds =
            new double[options.MeasurementPassCount];
        long managedAllocatedBytes = 0;
        int gen0Collections = 0;
        int gen1Collections = 0;
        int gen2Collections = 0;
        long workingSetBeforeBytes = 0;
        long workingSetAfterBytes = 0;
        long peakWorkingSetBytes = 0;
        long freshSegmentsBefore = 0;
        long freshSegmentsAfter = 0;
        ulong[] checksums = [];
        bool cancellationCleanupPassed = true;
        try
        {
            Stopwatch warmupClock = Stopwatch.StartNew();
            for (int warmupIndex = 0;
                warmupIndex < options.WarmupCount;
                warmupIndex++)
            {
                execution.RunBatch(implementation);
            }

            warmupClock.Stop();
            warmupMilliseconds = warmupClock.Elapsed.TotalMilliseconds;
            freshSegmentsBefore = execution.ReadFreshSegmentCount();
            Process process = Process.GetCurrentProcess();
            process.Refresh();
            workingSetBeforeBytes = process.WorkingSet64;
            long allocationBefore =
                GC.GetTotalAllocatedBytes(precise: true);
            int gen0Before = GC.CollectionCount(0);
            int gen1Before = GC.CollectionCount(1);
            int gen2Before = GC.CollectionCount(2);
            foreach (ref double measurement in measurementPassMilliseconds.AsSpan())
            {
                measurement = execution.RunBatch(implementation);
            }

            elapsedMilliseconds =
                measurementPassMilliseconds.Average();
            managedAllocatedBytes =
                GC.GetTotalAllocatedBytes(precise: true)
                    - allocationBefore;
            gen0Collections = GC.CollectionCount(0) - gen0Before;
            gen1Collections = GC.CollectionCount(1) - gen1Before;
            gen2Collections = GC.CollectionCount(2) - gen2Before;
            checksums = execution.ReadChecksums();
            process.Refresh();
            workingSetAfterBytes = process.WorkingSet64;
            peakWorkingSetBytes = process.PeakWorkingSet64;
            freshSegmentsAfter = execution.ReadFreshSegmentCount();
            cancellationCleanupPassed =
                execution.VerifyCancellationCleanup();
        }
        finally
        {
            execution.Dispose();
        }

        NativeMemoryStatistics nativeFinal =
            NativeMemoryDiagnostics.Snapshot();
        bool exactlyOnceCleanupPassed = execution.VerifyBackingReleased();
        return new NativeWorkspaceStateWorkerEvidence(
            implementation,
            options.WorkerCount,
            options.MapCount,
            options.MapSize,
            execution.ReadWorkerThreadIds(),
            setupClock.Elapsed.TotalMilliseconds,
            warmupMilliseconds,
            elapsedMilliseconds,
            measurementPassMilliseconds,
            checked((double)options.MapCount
                / (elapsedMilliseconds / 1_000d)),
            setupManagedAllocatedBytes,
            managedAllocatedBytes,
            gen0Collections,
            gen1Collections,
            gen2Collections,
            workingSetBeforeBytes,
            workingSetAfterBytes,
            peakWorkingSetBytes,
            freshSegmentsAfter - freshSegmentsBefore,
            ComputeOutputSha256(checksums),
            checksums,
            cancellationCleanupPassed,
            exactlyOnceCleanupPassed,
            string.Equals(
                Environment.GetEnvironmentVariable(
                    "DOTNET_TieredCompilation"),
                "0",
                StringComparison.Ordinal),
            string.Equals(
                Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
                "0",
                StringComparison.Ordinal),
            Completed: true)
        {
            ProcessNativeBytesBefore = nativeBaseline.OutstandingNativeBytes,
            ProcessNativeBytesAfter = nativeFinal.OutstandingNativeBytes
        };
    }

    internal static NativeWorkspaceStateIsolatedPairEvidence
        RunSharedPairWorker(
            int sampleIndex,
            NativeWorkspaceStateOptions options,
            Action? beforeCleanup = null)
    {
        ValidateOptions(options);
        ArgumentOutOfRangeException.ThrowIfNegative(sampleIndex);
        NativeWorkspaceStateImplementation[] order =
            GetImplementationOrder(sampleIndex);
        NativeMemoryStatistics nativeBaseline =
            NativeMemoryDiagnostics.Snapshot();
        Stopwatch setupClock = Stopwatch.StartNew();
        var execution = new WorkspaceExecution(options);
        setupClock.Stop();
        var warmupMilliseconds = order.ToDictionary(
            static implementation => implementation,
            static _ => 0d);
        var measurementMilliseconds = order.ToDictionary(
            static implementation => implementation,
            _ => new double[options.MeasurementPassCount]);
        var managedAllocatedBytes = order.ToDictionary(
            static implementation => implementation,
            static _ => 0L);
        var gen0Collections = order.ToDictionary(
            static implementation => implementation,
            static _ => 0);
        var gen1Collections = order.ToDictionary(
            static implementation => implementation,
            static _ => 0);
        var gen2Collections = order.ToDictionary(
            static implementation => implementation,
            static _ => 0);
        var checksums = order.ToDictionary(
            static implementation => implementation,
            static _ => Array.Empty<ulong>());
        var setupAllocatedBytes = order.ToDictionary(
            static implementation => implementation,
            implementation => execution.ReadSetupAllocatedBytes(
                implementation));
        int[] workerThreadIds = execution.ReadWorkerThreadIds();
        long freshSegmentsBefore = 0;
        long freshSegmentsAfter = 0;
        long workingSetBeforeBytes = 0;
        long primaryWorkingSetAfterBytes = 0;
        long capturingWorkingSetAfterBytes = 0;
        long peakWorkingSetBytes = 0;
        bool cancellationCleanupPassed = false;
        try
        {
            for (int warmupIndex = 0;
                warmupIndex < options.WarmupCount;
                warmupIndex++)
            {
                foreach (NativeWorkspaceStateImplementation implementation
                    in order)
                {
                    warmupMilliseconds[implementation] +=
                        execution.RunBatch(implementation);
                }
            }

            freshSegmentsBefore = execution.ReadFreshSegmentCount();
            Process process = Process.GetCurrentProcess();
            process.Refresh();
            workingSetBeforeBytes = process.WorkingSet64;
            for (int passIndex = 0;
                passIndex < options.MeasurementPassCount;
                passIndex++)
            {
                // UGG override: UGG7001
                // Why: The first two entries of the order are the managed and explicit-state implementations; the capturing one is measured afterwards.
                foreach (ref readonly NativeWorkspaceStateImplementation implementation in order.AsSpan(0, 2))
                {
                    MeasureSharedPass(
                        execution,
                        implementation,
                        passIndex,
                        measurementMilliseconds,
                        managedAllocatedBytes,
                        gen0Collections,
                        gen1Collections,
                        gen2Collections);
                    checksums[implementation] =
                        execution.ReadChecksums();
                }
            }

            process.Refresh();
            primaryWorkingSetAfterBytes = process.WorkingSet64;
            NativeWorkspaceStateImplementation capturing =
                NativeWorkspaceStateImplementation.CapturingWorkspace;
            for (int passIndex = 0;
                passIndex < options.MeasurementPassCount;
                passIndex++)
            {
                MeasureSharedPass(
                    execution,
                    capturing,
                    passIndex,
                    measurementMilliseconds,
                    managedAllocatedBytes,
                    gen0Collections,
                    gen1Collections,
                    gen2Collections);
                checksums[capturing] = execution.ReadChecksums();
            }

            process.Refresh();
            capturingWorkingSetAfterBytes = process.WorkingSet64;
            peakWorkingSetBytes = process.PeakWorkingSet64;
            freshSegmentsAfter = execution.ReadFreshSegmentCount();
            beforeCleanup?.Invoke();
            cancellationCleanupPassed =
                execution.VerifyCancellationCleanup();
        }
        finally
        {
            execution.Dispose();
        }

        NativeMemoryStatistics nativeFinal =
            NativeMemoryDiagnostics.Snapshot();
        bool exactlyOnceCleanupPassed = execution.VerifyBackingReleased();
        bool tieredCompilationDisabled = string.Equals(
            Environment.GetEnvironmentVariable(
                "DOTNET_TieredCompilation"),
            "0",
            StringComparison.Ordinal);
        bool tieredPgoDisabled = string.Equals(
            Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
            "0",
            StringComparison.Ordinal);
        NativeWorkspaceStateWorkerEvidence[] evidence = order
            .Select(implementation =>
            {
                double elapsed = measurementMilliseconds[
                    implementation].Average();
                return new NativeWorkspaceStateWorkerEvidence(
                    implementation,
                    options.WorkerCount,
                    options.MapCount,
                    options.MapSize,
                    workerThreadIds,
                    setupClock.Elapsed.TotalMilliseconds,
                    warmupMilliseconds[implementation],
                    elapsed,
                    measurementMilliseconds[implementation],
                    checked((double)options.MapCount
                        / (elapsed / 1_000d)),
                    setupAllocatedBytes[implementation],
                    managedAllocatedBytes[implementation],
                    gen0Collections[implementation],
                    gen1Collections[implementation],
                    gen2Collections[implementation],
                    workingSetBeforeBytes,
                    implementation
                        == NativeWorkspaceStateImplementation
                            .CapturingWorkspace
                            ? capturingWorkingSetAfterBytes
                            : primaryWorkingSetAfterBytes,
                    peakWorkingSetBytes,
                    implementation
                        == NativeWorkspaceStateImplementation.ManagedArray
                            ? 0
                            : freshSegmentsAfter
                                - freshSegmentsBefore,
                    ComputeOutputSha256(checksums[implementation]),
                    checksums[implementation],
                    cancellationCleanupPassed,
                    exactlyOnceCleanupPassed,
                    tieredCompilationDisabled,
                    tieredPgoDisabled,
                    Completed: true)
                {
                    ProcessNativeBytesBefore = nativeBaseline.OutstandingNativeBytes,
                    ProcessNativeBytesAfter = nativeFinal.OutstandingNativeBytes
                };
            })
            .ToArray();
        return new NativeWorkspaceStateIsolatedPairEvidence(
            sampleIndex,
            order,
            evidence);
    }

    private static void MeasureSharedPass(
        WorkspaceExecution execution,
        NativeWorkspaceStateImplementation implementation,
        int passIndex,
        Dictionary<
            NativeWorkspaceStateImplementation,
            double[]> measurementMilliseconds,
        Dictionary<NativeWorkspaceStateImplementation, long>
            managedAllocatedBytes,
        Dictionary<NativeWorkspaceStateImplementation, int>
            gen0Collections,
        Dictionary<NativeWorkspaceStateImplementation, int>
            gen1Collections,
        Dictionary<NativeWorkspaceStateImplementation, int>
            gen2Collections)
    {
        long allocationBefore =
            GC.GetTotalAllocatedBytes(precise: true);
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        measurementMilliseconds[implementation][passIndex] =
            execution.RunBatch(implementation);
        managedAllocatedBytes[implementation] +=
            GC.GetTotalAllocatedBytes(precise: true)
                - allocationBefore;
        gen0Collections[implementation] +=
            GC.CollectionCount(0) - gen0Before;
        gen1Collections[implementation] +=
            GC.CollectionCount(1) - gen1Before;
        gen2Collections[implementation] +=
            GC.CollectionCount(2) - gen2Before;
    }

    internal static NativeWorkspaceStateImplementation[]
        GetImplementationOrder(int sampleIndex) =>
        (sampleIndex & 1) == 0
            ?
            [
                NativeWorkspaceStateImplementation.ManagedArray,
                NativeWorkspaceStateImplementation.ExplicitStateWorkspace,
                NativeWorkspaceStateImplementation.CapturingWorkspace
            ]
            :
            [
                NativeWorkspaceStateImplementation.ExplicitStateWorkspace,
                NativeWorkspaceStateImplementation.ManagedArray,
                NativeWorkspaceStateImplementation.CapturingWorkspace
            ];

    // UGG override: UGG7001
    // Why: One means equal speed, so the mean speedup of explicit state over the managed array must not be below it. One means equal speed, so the speedup over total times must not fall below the managed array.
    internal static bool EvaluateGate(
        bool exactParity,
        bool balancedOrder,
        bool runtimeConfiguration,
        bool zeroFreshSegments,
        bool cleanup,
        bool allocationAdvantage,
        bool productionShape,
        bool binaryIdentity,
        double meanSpeedup,
        double aggregateSpeedup,
        double confidenceLower95) =>
        exactParity
        && balancedOrder
        && runtimeConfiguration
        && zeroFreshSegments
        && cleanup
        && allocationAdvantage
        && productionShape
        && binaryIdentity
        && meanSpeedup >= 1d
        && aggregateSpeedup >= 1d
        && confidenceLower95 >= RequiredConfidenceLower95;

    private static bool IsBalancedOrder(
        NativeWorkspaceStatePairEvidence[] pairs)
    {
        return pairs.Count(pair =>
                pair.ImplementationOrder[0]
                    == NativeWorkspaceStateImplementation.ManagedArray
                && pair.ImplementationOrder[1]
                    == NativeWorkspaceStateImplementation
                        .ExplicitStateWorkspace)
                == pairs.Length / 2
            && pairs.Count(pair =>
                pair.ImplementationOrder[0]
                    == NativeWorkspaceStateImplementation
                        .ExplicitStateWorkspace
                && pair.ImplementationOrder[1]
                    == NativeWorkspaceStateImplementation.ManagedArray)
                == pairs.Length / 2
            && pairs.All(pair =>
                pair.ImplementationOrder[2]
                    == NativeWorkspaceStateImplementation
                        .CapturingWorkspace);
    }

    private static async Task<NativeWorkspaceStateIsolatedPairEvidence>
        RunIsolatedPairAsync(
            int sampleIndex,
            NativeWorkspaceStateOptions options)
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
            typeof(NativeWorkspaceStateBenchmark).Assembly.Location);
        process.StartInfo.ArgumentList.Add(
            "--native-workspace-state-pair-worker");
        AddOption(process.StartInfo, "--sample-index", sampleIndex);
        AddOption(process.StartInfo, "--maps", options.MapCount);
        AddOption(process.StartInfo, "--map-size", options.MapSize);
        AddOption(
            process.StartInfo,
            "--workspace-length",
            options.WorkspaceLength);
        AddOption(process.StartInfo, "--workers", options.WorkerCount);
        AddOption(process.StartInfo, "--samples", options.SampleCount);
        AddOption(process.StartInfo, "--warmups", options.WarmupCount);
        AddOption(
            process.StartInfo,
            "--measurement-passes",
            options.MeasurementPassCount);
        AddOption(process.StartInfo, "--seed", options.Seed);
        process.StartInfo.Environment["DOTNET_TieredCompilation"] = "0";
        process.StartInfo.Environment["DOTNET_TieredPGO"] = "0";
        if (!process.Start())
        {
            throw new InvalidOperationException(
                "The workspace pair worker did not start.");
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
                $"The workspace pair worker exceeded {WorkerDeadline.Hang.TotalMinutes} minutes.");
        }

        string output = await outputTask.ConfigureAwait(false);
        string error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The workspace pair worker failed with exit code {process.ExitCode}: {error}");
        }

        string json = output.Split(
                ["\r\n", "\n"],
                StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()
            ?? throw new InvalidDataException(
                "The workspace pair worker produced no evidence.");
        return JsonSerializer.Deserialize<
                NativeWorkspaceStateIsolatedPairEvidence>(json, CompactJson)
            ?? throw new InvalidDataException(
                "The workspace pair evidence is invalid.");
    }

    private static void ValidatePair(
        NativeWorkspaceStateWorkerEvidence managed,
        NativeWorkspaceStateWorkerEvidence capturing,
        NativeWorkspaceStateWorkerEvidence explicitState)
    {
        if (!managed.Completed
            || !capturing.Completed
            || !explicitState.Completed
            || !string.Equals(managed.OutputSha256, capturing.OutputSha256, StringComparison.Ordinal) || !string.Equals(managed.OutputSha256, explicitState.OutputSha256, StringComparison.Ordinal) || !managed.WorkerChecksums.SequenceEqual(
                capturing.WorkerChecksums)
            || !managed.WorkerChecksums.SequenceEqual(
                explicitState.WorkerChecksums))
        {
            throw new InvalidDataException(
                "The paired workspace outputs are not equal.");
        }

        if (!managed.WorkerThreadIds.SequenceEqual(
                capturing.WorkerThreadIds)
            || !managed.WorkerThreadIds.SequenceEqual(
                explicitState.WorkerThreadIds))
        {
            throw new InvalidDataException(
                "The paired workspace paths did not use the same workers.");
        }
    }

    private static string ComputeOutputSha256(
        ulong[] checksums)
    {
        byte[] bytes = new byte[checked(
            checksums.Length * sizeof(ulong))];
        for (int index = 0; index < checksums.Length; index++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(
                bytes.AsSpan(
                    index * sizeof(ulong),
                    sizeof(ulong)),
                checksums[index]);
        }

        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void FillHeightMap(
        Span<float> destination,
        HeightProcessState state)
    {
        const float scale = 0.001f;
        int mapSize = state.MapSize;
        // UGG override: UGG7001
        // Why: Only the low sixteen bits of the seed enter the wave phase, which keeps that offset small.
        float seedPhase = (float)(state.Seed & 0xffff) * 0.000_001f;
        for (int x = 0; x < mapSize; x++)
        {
            int rowOffset = x * mapSize;
            float worldX = unchecked(x + state.BaseX) * scale;
            for (int z = 0; z < mapSize; z++)
            {
                float worldZ = unchecked(z + state.BaseZ) * scale;
                float wave = MathF.Sin(
                    worldX * 7.13f + worldZ * 3.71f + seedPhase);
                float ridge = MathF.Cos(
                    worldX * 2.17f - worldZ * 5.03f - seedPhase);
                destination[rowOffset + z] =
                    (wave + ridge + 2f) * 249.75f + 1f;
            }
        }
    }

    private static ulong ConsumeHeights(
        ulong checksum,
        ReadOnlySpan<float> values)
    {
        foreach (ref readonly float value in values)
        {
            checksum ^= unchecked(
                (uint)BitConverter.SingleToInt32Bits(value));
            checksum *= FnvPrime;
        }

        return checksum;
    }

    private static NativeWorkspaceStateBinaryIdentity CreateBinaryIdentity(
        Assembly assembly)
    {
        string informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion ?? string.Empty;
        int separator = informationalVersion.LastIndexOf('+');
        string sourceCommit = separator >= 0
            ? informationalVersion[(separator + 1)..]
            : string.Empty;
        string location = assembly.Location;
        return new NativeWorkspaceStateBinaryIdentity(
            assembly.GetName().Name ?? string.Empty,
            informationalVersion,
            sourceCommit,
            Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(location))));
    }

    private static NativeWorkspaceStateOptions ParseOptions(string[] args)
    {
        NativeWorkspaceStateOptions defaults = DefaultOptions;
        return new NativeWorkspaceStateOptions(
            ReadIntOption(args, "--maps", defaults.MapCount),
            ReadIntOption(args, "--map-size", defaults.MapSize),
            ReadIntOption(
                args,
                "--workspace-length",
                defaults.WorkspaceLength),
            ReadIntOption(args, "--workers", defaults.WorkerCount),
            ReadIntOption(args, "--samples", defaults.SampleCount),
            ReadIntOption(args, "--warmups", defaults.WarmupCount),
            ReadIntOption(
                args,
                "--measurement-passes",
                defaults.MeasurementPassCount),
            ReadLongOption(args, "--seed", defaults.Seed));
    }

    private static void ValidateOptions(
        NativeWorkspaceStateOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.MapCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.MapSize, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.WorkspaceLength, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.WorkerCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.SampleCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(
            options.WarmupCount, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            options.MeasurementPassCount, nameof(options));
        if ((options.SampleCount & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The sample count must be even.");
        }

        int valueCount = checked(options.MapSize * options.MapSize);
        if (options.WorkspaceLength < valueCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "The workspace is smaller than one map.");
        }
    }

    private static int ReadIntOption(
        string[] args,
        string name,
        int defaultValue) =>
        int.TryParse(
            ReadOptionalOption(args, name),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int value)
                ? value
                : defaultValue;

    private static long ReadLongOption(
        string[] args,
        string name,
        long defaultValue) =>
        long.TryParse(
            ReadOptionalOption(args, name),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out long value)
                ? value
                : defaultValue;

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
        for (int index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }

    private static bool HasOption(string[] args, string name) =>
        args.Contains(name, StringComparer.Ordinal);

    private static void AddOption(
        ProcessStartInfo startInfo,
        string name,
        IFormattable value)
    {
        startInfo.ArgumentList.Add(name);
        startInfo.ArgumentList.Add(
            value.ToString(null, CultureInfo.InvariantCulture));
    }

    private sealed class WorkspaceExecution : IDisposable
    {
        private readonly CountdownEvent _ready;
        private readonly CountdownEvent _completed;
        private readonly WorkspaceWorker[] _workers;
        private int _disposed;

        internal WorkspaceExecution(NativeWorkspaceStateOptions options)
        {
            _ready = new CountdownEvent(options.WorkerCount);
            _completed = new CountdownEvent(options.WorkerCount);
            _workers = new WorkspaceWorker[options.WorkerCount];
            for (int workerIndex = 0;
                workerIndex < _workers.Length;
                workerIndex++)
            {
                _workers[workerIndex] = new WorkspaceWorker(
                    options,
                    workerIndex,
                    _ready,
                    _completed);
            }

            if (!_ready.Wait(WorkerDeadline.Hang))
            {
                throw new TimeoutException(
                    "The persistent workspace workers did not start.");
            }

            ThrowWorkerFailure();
        }

        internal double RunBatch(
            NativeWorkspaceStateImplementation implementation)
        {
            Stopwatch clock = Stopwatch.StartNew();
            RunCommand(implementation switch
            {
                NativeWorkspaceStateImplementation.ManagedArray =>
                    WorkspaceWorkerCommand.RunManaged,
                NativeWorkspaceStateImplementation
                    .CapturingWorkspace =>
                    WorkspaceWorkerCommand.RunCapturing,
                NativeWorkspaceStateImplementation
                    .ExplicitStateWorkspace =>
                    WorkspaceWorkerCommand.RunExplicitState,
                _ => throw new ArgumentOutOfRangeException(
                    nameof(implementation))
            });
            clock.Stop();
            return clock.Elapsed.TotalMilliseconds;
        }

        internal long ReadSetupAllocatedBytes(
            NativeWorkspaceStateImplementation implementation) =>
            implementation == NativeWorkspaceStateImplementation.ManagedArray
                ? _workers.Sum(static worker =>
                    worker.ManagedSetupAllocatedBytes)
                : _workers.Sum(static worker =>
                    worker.NativeSetupAllocatedBytes);

        internal int[] ReadWorkerThreadIds() => _workers
            .Select(static worker => worker.ManagedThreadId)
            .ToArray();

        internal long ReadFreshSegmentCount()
        {
            RunCommand(WorkspaceWorkerCommand.Snapshot);
            return _workers.Sum(static worker =>
                worker.FreshSegmentAllocationCount);
        }

        internal ulong[] ReadChecksums()
        {
            var checksums = new ulong[_workers.Length];
            for (int index = 0; index < checksums.Length; index++)
            {
                checksums[index] = _workers[index].Checksum;
            }

            return checksums;
        }

        internal bool VerifyCancellationCleanup()
        {
            RunCommand(WorkspaceWorkerCommand.CancellationProbe);
            return _workers.All(static worker =>
                worker.CancellationCleanupPassed);
        }

        internal bool VerifyBackingReleased() => Volatile.Read(ref _disposed) != 0
            && _workers.All(static worker => worker.BackingReleasePassed);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            RunCommand(WorkspaceWorkerCommand.Stop);
            foreach (WorkspaceWorker worker in _workers)
            {
                // UGG override: UGG7001
                // Why: A limit on waiting for a worker thread; a run that reaches it is reported as failed.
                if (!worker.Join(WorkerDeadline.Hang))
                {
                    throw new TimeoutException(
                        "A persistent workspace worker did not stop.");
                }
            }

            ThrowWorkerFailure();
            _ready.Dispose();
            _completed.Dispose();
            foreach (WorkspaceWorker worker in _workers)
            {
                worker.Dispose();
            }
        }

        private void RunCommand(WorkspaceWorkerCommand command)
        {
            _completed.Reset(_workers.Length);
            foreach (WorkspaceWorker worker in _workers)
            {
                worker.Begin(command);
            }

            if (!_completed.Wait(WorkerDeadline.Hang))
            {
                throw new TimeoutException(
                    $"The persistent workspace batch exceeded {WorkerDeadline.Hang.TotalMinutes} minutes.");
            }

            ThrowWorkerFailure();
        }

        private void ThrowWorkerFailure()
        {
            Exception? failure = _workers
                .Select(static worker => worker.Failure)
                .FirstOrDefault(static exception => exception is not null);
            if (failure is not null)
            {
                throw new InvalidOperationException(
                    "A persistent workspace worker failed.",
                    failure);
            }
        }
    }

    private sealed class WorkspaceWorker : IDisposable
    {
        private readonly NativeWorkspaceStateOptions _options;
        private readonly int _workerIndex;
        private readonly CountdownEvent _ready;
        private readonly CountdownEvent _completed;
        private readonly AutoResetEvent _start = new(initialState: false);
        private readonly Thread _thread;
        private int _command;
        private int _readySignaled;

        internal WorkspaceWorker(
            NativeWorkspaceStateOptions options,
            int workerIndex,
            CountdownEvent ready,
            CountdownEvent completed)
        {
            _options = options;
            _workerIndex = workerIndex;
            _ready = ready;
            _completed = completed;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = $"NAM workspace benchmark {workerIndex}"
            };
            _thread.Start();
        }

        internal Exception? Failure { get; private set; }

        internal ulong Checksum { get; private set; }

        internal long FreshSegmentAllocationCount { get; private set; }

        internal long ManagedSetupAllocatedBytes { get; private set; }

        internal long NativeSetupAllocatedBytes { get; private set; }

        internal bool CancellationCleanupPassed { get; private set; } = true;

        internal bool BackingReleasePassed { get; private set; }

        internal int ManagedThreadId { get; private set; }

        internal void Begin(WorkspaceWorkerCommand command)
        {
            Failure = null;
            Volatile.Write(ref _command, (int)command);
            _start.Set();
        }

        internal bool Join(TimeSpan timeout) => _thread.Join(timeout);

        public void Dispose() => _start.Dispose();

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
        private void Run()
        {
            try
            {
                ManagedThreadId = Environment.CurrentManagedThreadId;
                long allocationBefore =
                    GC.GetAllocatedBytesForCurrentThread();
                var managedWorkspace = new float[
                    _options.WorkspaceLength];
                ManagedSetupAllocatedBytes =
                    GC.GetAllocatedBytesForCurrentThread()
                        - allocationBefore;

                allocationBefore =
                    GC.GetAllocatedBytesForCurrentThread();
                using NativeWorkspace<float> nativeWorkspace =
                    new(preLease: _options.WorkspaceLength);
                NativeSetupAllocatedBytes =
                    GC.GetAllocatedBytesForCurrentThread()
                        - allocationBefore;
                object backingState = nativeWorkspace.StateForTest;
                SignalReady();
                while (WaitForCommand() is WorkspaceWorkerCommand command)
                {
                    if (command == WorkspaceWorkerCommand.Stop)
                    {
                        try
                        {
                            nativeWorkspace.Dispose();
                            BackingReleasePassed = NativeWorkspace<float>
                                .IsBackingReleasedForDiagnostics(backingState);
                        }
                        finally
                        {
                            CompleteCommand();
                        }
                        break;
                    }

                    try
                    {
                        switch (command)
                        {
                            case WorkspaceWorkerCommand.RunManaged:
                                Checksum = RunManagedPartition(
                                    managedWorkspace);
                                break;
                            case WorkspaceWorkerCommand.RunCapturing:
                                Checksum = RunCapturingPartition(
                                    in nativeWorkspace);
                                break;
                            case WorkspaceWorkerCommand.RunExplicitState:
                                Checksum = RunExplicitStatePartition(
                                    in nativeWorkspace);
                                break;
                            case WorkspaceWorkerCommand.Snapshot:
                                FreshSegmentAllocationCount =
                                    NativeMemoryTestHooks.Snapshot()
                                        .AllocationCount;
                                break;
                            case WorkspaceWorkerCommand.CancellationProbe:
                                CancellationCleanupPassed =
                                    VerifyCancellationCleanup(
                                        in nativeWorkspace);
                                break;
                        }
                    }
                    catch (Exception exception)
                    {
                        Failure = exception;
                    }
                    finally
                    {
                        CompleteCommand();
                    }
                }
            }
            catch (Exception exception)
            {
                Failure = exception;
                SignalReady();
            }
        }

        private WorkspaceWorkerCommand? WaitForCommand()
        {
            _start.WaitOne();
            return (WorkspaceWorkerCommand)Volatile.Read(ref _command);
        }

        private void SignalReady()
        {
            if (Interlocked.Exchange(ref _readySignaled, 1) == 0)
            {
                _ready.Signal();
            }
        }

        private void CompleteCommand() => _completed.Signal();

        private ulong RunManagedPartition(float[] workspace)
        {
            int start = GetWorkerStart(_workerIndex);
            int end = GetWorkerStart(_workerIndex + 1);
            Span<float> values = workspace.AsSpan(
                0,
                checked(_options.MapSize * _options.MapSize));
            ulong checksum = FnvOffset;
            for (int mapIndex = start; mapIndex < end; mapIndex++)
            {
                HeightProcessState state = CreateState(
                    mapIndex,
                    checksum);
                FillHeightMap(values, state);
                checksum = ConsumeHeights(checksum, values);
            }

            return checksum;
        }

        private ulong RunCapturingPartition(
            scoped in NativeWorkspace<float> workspace)
        {
            int start = GetWorkerStart(_workerIndex);
            int end = GetWorkerStart(_workerIndex + 1);
            int valueCount = checked(
                _options.MapSize * _options.MapSize);
            ulong checksum = FnvOffset;
            for (int mapIndex = start; mapIndex < end; mapIndex++)
            {
                HeightProcessState state = CreateState(
                    mapIndex,
                    checksum);
                checksum = workspace.Process(
                    valueCount,
                    values => FillHeightMap(values, state),
                    values => ConsumeHeights(checksum, values));
            }

            return checksum;
        }

        private ulong RunExplicitStatePartition(
            scoped in NativeWorkspace<float> workspace)
        {
            int start = GetWorkerStart(_workerIndex);
            int end = GetWorkerStart(_workerIndex + 1);
            int valueCount = checked(
                _options.MapSize * _options.MapSize);
            ulong checksum = FnvOffset;
            for (int mapIndex = start; mapIndex < end; mapIndex++)
            {
                HeightProcessState state = CreateState(
                    mapIndex,
                    checksum);
                checksum = workspace.Process(
                    valueCount,
                    state,
                    static (values, callbackState) =>
                    {
                        FillHeightMap(values, callbackState);
                        return ConsumeHeights(
                            callbackState.Checksum,
                            values);
                    });
            }

            return checksum;
        }

        private static bool VerifyCancellationCleanup(
            scoped in NativeWorkspace<float> workspace)
        {
            using CancellationTokenSource cancellation = new();
            bool canceled = false;
            try
            {
                workspace.Process(
                    1,
                    cancellation,
                    static (values, state) =>
                    {
                        values[0] = 17f;
                        state.Cancel();
                        return values[0];
                    },
                    cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            float result = workspace.Process(
                1,
                19f,
                static (values, state) =>
                {
                    values[0] = state;
                    return values[0];
                });
            return canceled && result == 19f;
        }

        private HeightProcessState CreateState(
            int mapIndex,
            ulong checksum)
        {
            int side = (int)Math.Ceiling(
                Math.Sqrt(_options.MapCount));
            int mapX = mapIndex / side;
            int mapZ = mapIndex % side;
            return new HeightProcessState(
                _options.Seed,
                (mapX - side / 2) * _options.MapSize,
                (mapZ - side / 2) * _options.MapSize,
                _options.MapSize,
                checksum);
        }

        private int GetWorkerStart(int workerIndex) =>
            (int)((long)workerIndex
                * _options.MapCount
                / _options.WorkerCount);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct HeightProcessState(
        long Seed,
        int BaseX,
        int BaseZ,
        int MapSize,
        ulong Checksum);

    private enum WorkspaceWorkerCommand
    {
        RunManaged,
        RunCapturing,
        RunExplicitState,
        Snapshot,
        CancellationProbe,
        Stop
    }
}

internal enum NativeWorkspaceStateImplementation
{
    ManagedArray,
    CapturingWorkspace,
    ExplicitStateWorkspace
}

internal sealed record NativeWorkspaceStateOptions(
    int MapCount,
    int MapSize,
    int WorkspaceLength,
    int WorkerCount,
    int SampleCount,
    int WarmupCount,
    int MeasurementPassCount,
    long Seed);

internal sealed record NativeWorkspaceStateWorkerEvidence(
    NativeWorkspaceStateImplementation Implementation,
    int WorkerCount,
    int MapCount,
    int MapSize,
    IReadOnlyList<int> WorkerThreadIds,
    double SetupMilliseconds,
    double WarmupMilliseconds,
    double ElapsedMilliseconds,
    IReadOnlyList<double> MeasurementPassMilliseconds,
    double MapsPerSecond,
    long SetupManagedAllocatedBytes,
    long ManagedAllocatedBytes,
    int Gen0Collections,
    int Gen1Collections,
    int Gen2Collections,
    long WorkingSetBeforeBytes,
    long WorkingSetAfterBytes,
    long PeakWorkingSetBytes,
    long NativeFreshSegmentAllocationDelta,
    string OutputSha256,
    IReadOnlyList<ulong> WorkerChecksums,
    bool CancellationCleanupPassed,
    bool ExactlyOnceCleanupPassed,
    bool TieredCompilationDisabled,
    bool TieredPgoDisabled,
    bool Completed)
{
    public long ProcessNativeBytesBefore { get; init; }
    public long ProcessNativeBytesAfter { get; init; }
}

internal sealed record NativeWorkspaceStatePairEvidence(
    int SampleIndex,
    IReadOnlyList<NativeWorkspaceStateImplementation> ImplementationOrder,
    NativeWorkspaceStateWorkerEvidence Managed,
    NativeWorkspaceStateWorkerEvidence Capturing,
    NativeWorkspaceStateWorkerEvidence ExplicitState,
    double ManagedToExplicitStateSpeedup,
    double CapturingToExplicitStateSpeedup);

internal sealed record NativeWorkspaceStateIsolatedPairEvidence(
    int SampleIndex,
    IReadOnlyList<NativeWorkspaceStateImplementation> ImplementationOrder,
    IReadOnlyList<NativeWorkspaceStateWorkerEvidence> Evidence);

internal sealed record NativeWorkspaceStateBinaryIdentity(
    string AssemblyName,
    string InformationalVersion,
    string SourceCommit,
    string Sha256);

internal sealed record NativeWorkspaceStateReport(
    string SourceCommit,
    NativeWorkspaceStateBinaryIdentity RuntimeBinary,
    NativeWorkspaceStateBinaryIdentity BenchmarkBinary,
    NativeWorkspaceStateOptions Options,
    IReadOnlyList<NativeWorkspaceStatePairEvidence> Pairs,
    double ManagedMeanMilliseconds,
    double CapturingMeanMilliseconds,
    double ExplicitStateMeanMilliseconds,
    double ManagedToExplicitStateMeanSpeedup,
    double ManagedToExplicitStateAggregateSpeedup,
    double ManagedToExplicitStateConfidenceLower95,
    double CapturingToExplicitStateMeanSpeedup,
    double ManagedMeanTotalAllocatedBytes,
    double CapturingMeanTotalAllocatedBytes,
    double ExplicitStateMeanTotalAllocatedBytes,
    long ManagedMaximumPeakWorkingSetBytes,
    long CapturingMaximumPeakWorkingSetBytes,
    long ExplicitStateMaximumPeakWorkingSetBytes,
    bool ExactParity,
    bool BalancedOrder,
    bool RuntimeConfigurationValid,
    bool ZeroFreshSegments,
    bool CleanupPassed,
    bool AllocationAdvantage,
    bool ProductionShape,
    bool BinaryIdentityValid,
    bool GatePassed,
    double TotalElapsedMilliseconds,
    DateTimeOffset RecordedUtc);
