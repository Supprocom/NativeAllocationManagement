using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

namespace Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.Harness;

internal static class PressureMatrixHarness
{
    private const int WarmupProfilePercent = 1000;
    private const int StressProfilePercent = 10000;
    // UGG override: UGG7001
    // Why: The stress profile takes six paired samples; an even number lets each side run first equally often.
    private const int StressProfileSamples = 6;
    // UGG override: UGG7001
    // Why: Each side gets six untimed preparation requests before its timed one; changing the count would make results incomparable with earlier runs.
    private const int MeasurementPreparationPassCount = 6;
    private const int TimedMeasurementRequestOrdinal = 11;
    private const int ProfileGateFailureExitCode = 5;
    private const int DiagnosticFailureExitCode = 6;
    private const int NonMeasuredOperationTimeoutSeconds = 60;
    // UGG override: UGG7001
    // Why: The demand levels measured by default, as percentages of the container memory limit; the command line can name others.
    private static readonly int[] ProfilePercents =
    [
        50,
        100,
        200,
        500,
        1000,
        10000
    ];

    internal static async Task<int> RunAsync(string[] args)
    {
        Options options = Options.Parse(args);
        DateTime startedUtc = DateTime.UtcNow;
        long endToEndStart = Stopwatch.GetTimestamp();
        // UGG override: UGG7001
        // Why: Reading the commit hash must not stall the run: after ten seconds git is killed and a TimeoutException ends the run.
        string commit = (await RunCommandAsync(
            "git",
            ["-C", options.RepositoryRoot, "rev-parse", "HEAD"],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false)).StandardOutput.Trim();
        // UGG override: UGG7001
        // Why: Reading the tracked changes must not stall the run: after ten seconds git is killed and a TimeoutException ends the run.
        string trackedChanges = (await RunCommandAsync(
            "git",
            [
                "-C",
                options.RepositoryRoot,
                "status",
                "--porcelain",
                "--untracked-files=no"
            ],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false)).StandardOutput;
        if (!string.IsNullOrWhiteSpace(trackedChanges))
        {
            throw new InvalidOperationException(
                "The pressure matrix requires a clean tracked worktree.");
        }

        List<PressureBinaryIdentity> binaryIdentities =
            CaptureBinaryIdentities(options.RepositoryRoot, commit);
        // UGG override: UGG7001
        // Why: Inspecting the image must not stall the run: after twenty seconds docker is killed and a TimeoutException ends the run.
        string imageId = (await RunCommandAsync(
            "docker",
            ["image", "inspect", "--format", "{{.Id}}", options.Image],
            TimeSpan.FromSeconds(20)).ConfigureAwait(false)).StandardOutput.Trim();
        // UGG override: UGG7001
        // Why: Asking Docker for its host information must not stall the run: after twenty seconds it is killed and a TimeoutException ends the run.
        string dockerInfo = (await RunCommandAsync(
            "docker",
            ["info", "--format", "{{json .}}"],
            TimeSpan.FromSeconds(20)).ConfigureAwait(false)).StandardOutput.Trim();

        List<string> commands = [];
        List<PressureWorkerLifecycle> workerLifecycles = [];
        List<PressureProfilePair> profiles = new(
            options.ProfilePercents.Count);
        using MatrixCheckpointWriter checkpointWriter = new(
            options,
            commit,
            imageId,
            binaryIdentities,
            startedUtc);
        await checkpointWriter.WriteCheckpointAsync(
            profiles,
            currentProfile: null,
            currentPair: null,
            commands,
            workerLifecycles,
            activeWorkers: []).ConfigureAwait(false);
        double totalMeasuredMilliseconds = 0;
        double totalInitializationMilliseconds = 0;
        int pairOrdinal = 0;
        for (int profileOrdinal = 0;
            profileOrdinal < options.ProfilePercents.Count;
            profileOrdinal++)
        {
            int percent = options.ProfilePercents[profileOrdinal];
            long target = checked(
                options.CgroupCapBytes * percent / 100);
            PressureProfileRequest request = new(
                percent,
                options.CgroupCapBytes,
                target,
                options.DeadlineMilliseconds,
                options.Seed,
                options.RetentionDepth,
                options.ProgressEveryChunks);
            int samplesInProfile =
                percent == StressProfilePercent
                    ? StressProfileSamples
                    : options.SamplesPerProfile;
            List<PressurePairedObservation> observations = new(
                samplesInProfile);
            List<PressureProfileInitialization> sampleInitializations =
                new(samplesInProfile);
            await checkpointWriter.WriteCheckpointAsync(
                profiles,
                CreateCurrentProfileCheckpoint(
                    request,
                    observations,
                    sampleInitializations),
                currentPair: null,
                commands,
                workerLifecycles,
                activeWorkers: []).ConfigureAwait(false);
            for (int sampleIndex = 0;
                sampleIndex < samplesInProfile;
                sampleIndex++)
            {
                if (workerLifecycles.Any(
                        static lifecycle =>
                            !lifecycle.DisposalCompleted
                            || lifecycle.ContainerAbsentAfterDisposal != true))
                {
                    throw new InvalidOperationException(
                        "A prior sample container remains active.");
                }

                bool safeFirst = PressureSamplePolicy.SafeRunsFirst(
                    sampleIndex);
                IsolatedPairRun pair = await RunIsolatedPairAsync(
                    options,
                    request,
                    imageId,
                    commands,
                    workerLifecycles,
                    pairOrdinal,
                    sampleIndex,
                    safeFirst,
                    checkpointWriter,
                    profiles,
                    observations,
                    sampleInitializations).ConfigureAwait(false);
                pairOrdinal++;
                observations.Add(pair.Observation);
                sampleInitializations.Add(pair.Initialization);
                await checkpointWriter.WriteCheckpointAsync(
                    profiles,
                    CreateCurrentProfileCheckpoint(
                        request,
                        observations,
                        sampleInitializations),
                    currentPair: null,
                    commands,
                    workerLifecycles,
                    activeWorkers: []).ConfigureAwait(false);
                totalInitializationMilliseconds +=
                    pair.Initialization.ElapsedMilliseconds;
                totalMeasuredMilliseconds +=
                    pair.Observation.Safe.ProfileElapsedMilliseconds
                        ?? pair.Observation.Safe.ElapsedLowerBoundMilliseconds;
                totalMeasuredMilliseconds +=
                    pair.Observation.Nam.ProfileElapsedMilliseconds
                        ?? pair.Observation.Nam.ElapsedLowerBoundMilliseconds;
            }

            if (!PressureSamplePolicy.HasBalancedOrder(observations))
            {
                throw new InvalidOperationException(
                    "The profile does not have an even paired run order.");
            }

            PressurePairedStatistics statistics = SummarizeProfile(
                percent,
                options,
                observations);
            PressureProfilePair profile = new(
                percent,
                options.CgroupCapBytes,
                target,
                sampleInitializations[0],
                observations,
                statistics,
                sampleInitializations);
            profiles.Add(profile);
            await checkpointWriter.WriteCheckpointAsync(
                profiles,
                currentProfile: null,
                currentPair: null,
                commands,
                workerLifecycles,
                activeWorkers: []).ConfigureAwait(false);
            if (!PressureProfileContinuationPolicy.CanStartNextProfile(
                    options.Enforce,
                    statistics))
            {
                PressureProfileGateFailure failure =
                    CreateProfileGateFailure(
                        profile,
                        samplesInProfile);
                await WriteProfileGateFailureReportAsync(
                    options,
                    commit,
                    imageId,
                    binaryIdentities,
                    profiles,
                    profile,
                    failure,
                    commands,
                    workerLifecycles,
                    startedUtc,
                    endToEndStart,
                    totalMeasuredMilliseconds,
                    totalInitializationMilliseconds,
                    pairOrdinal,
                    checkpointWriter).ConfigureAwait(false);
                Console.WriteLine(
                    JsonSerializer.Serialize(
                        failure,
                        VoxelJson.Options));
                Console.WriteLine(options.OutputPath);
                return ProfileGateFailureExitCode;
            }
        }

        if (workerLifecycles.Any(
                static lifecycle =>
                    !lifecycle.DisposalCompleted
                    || lifecycle.ContainerAbsentAfterDisposal != true))
        {
            throw new InvalidOperationException(
                "A measured profile container remains active.");
        }

        int verificationPercent = options.ProfilePercents.Max();
        long verificationTarget = checked(
            options.CgroupCapBytes * verificationPercent / 100);
        PressureProfileRequest verificationRequest = new(
            verificationPercent,
            options.CgroupCapBytes,
            verificationTarget,
            options.DeadlineMilliseconds,
            options.Seed,
            options.RetentionDepth,
            int.MaxValue,
            ExecutionMode: PressureExecutionMode.Verification);
        DateTime verificationInitializationStartedUtc = DateTime.UtcNow;
        long verificationInitializationStart =
            Stopwatch.GetTimestamp();
        Task<DockerWorker> safeVerificationStart = DockerWorker.StartAsync(
            options,
            "SafeCSharp",
            options.SafeCpuSet,
            imageId,
            commands,
            workerLifecycles);
        Task<DockerWorker> namVerificationStart = DockerWorker.StartAsync(
            options,
            "NAM",
            options.NamCpuSet,
            imageId,
            commands,
            workerLifecycles);
        try
        {
            await Task.WhenAll(safeVerificationStart, namVerificationStart).ConfigureAwait(false);
        }
        catch
        {
            if (safeVerificationStart.IsCompletedSuccessfully)
            {
                await (await safeVerificationStart.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            }

            if (namVerificationStart.IsCompletedSuccessfully)
            {
                await (await namVerificationStart.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        // These typed locals are used throughout the verification sequence;
        // ConfiguredAsyncDisposable would erase their DockerWorker members.
#pragma warning disable CA2007
        await using DockerWorker safeVerificationWorker =
            await safeVerificationStart.ConfigureAwait(false);
        await using DockerWorker namVerificationWorker =
            await namVerificationStart.ConfigureAwait(false);
#pragma warning restore CA2007
        if (!PressureCompilationPolicy.HasEquivalentDisabledTiering(
                safeVerificationWorker.StartupRuntime,
                namVerificationWorker.StartupRuntime))
        {
            throw new InvalidOperationException(
                "Both workers must disable tiered compilation and tiered PGO.");
        }

        await Task.WhenAll(
            safeVerificationWorker.WarmAsync(
                options,
                checkpointWriter.SignalActivity),
            namVerificationWorker.WarmAsync(
                options,
                checkpointWriter.SignalActivity)).ConfigureAwait(false);
        long verificationPreparationStart = Stopwatch.GetTimestamp();
        Task<PressureImplementationObservation>
            safeVerificationPreparationTask =
                safeVerificationWorker.PrepareMeasurementAsync(
                    verificationRequest,
                    options);
        Task<PressureImplementationObservation>
            namVerificationPreparationTask =
                namVerificationWorker.PrepareMeasurementAsync(
                    verificationRequest,
                    options);
        await Task.WhenAll(
            safeVerificationPreparationTask,
            namVerificationPreparationTask).ConfigureAwait(false);
        checkpointWriter.SignalActivity();
        PressureImplementationObservation safeVerificationPreparation =
            await safeVerificationPreparationTask.ConfigureAwait(false);
        PressureImplementationObservation namVerificationPreparation =
            await namVerificationPreparationTask.ConfigureAwait(false);
        double verificationPreparationMilliseconds =
            Stopwatch.GetElapsedTime(
                verificationPreparationStart).TotalMilliseconds;
        bool verificationPreparationPath =
            PreparationPathPassed(
                verificationRequest,
                safeVerificationPreparation,
                namVerificationPreparation);
        bool verificationPreparationReset =
            PreparationResetPassed(
                safeVerificationPreparation,
                namVerificationPreparation);
        if (!verificationPreparationPath
            || !verificationPreparationReset)
        {
            throw new InvalidOperationException(
                "The verification preparation did not produce an equal reset state.");
        }

        double verificationInitializationMilliseconds =
            Stopwatch.GetElapsedTime(
                verificationInitializationStart).TotalMilliseconds;
        PressureProfileInitialization verificationInitialization = new(
            options.ProfilePercents.Count,
            verificationInitializationStartedUtc,
            verificationInitializationMilliseconds,
            safeVerificationWorker.ContainerName,
            namVerificationWorker.ContainerName,
            DockerWorker.WarmupPassCount,
            WarmupProfilePercent,
            checked(
                options.CgroupCapBytes
                * WarmupProfilePercent
                / 100),
            new PressureMeasurementPreparation(
                verificationPercent,
                verificationTarget,
                verificationPreparationMilliseconds,
                safeVerificationPreparation,
                namVerificationPreparation,
                verificationPreparationPath,
                verificationPreparationReset));
        Task<PressureImplementationObservation> safeVerificationTask =
            safeVerificationWorker.VerifyProfileAsync(
                verificationRequest,
                options);
        Task<PressureImplementationObservation> namVerificationTask =
            namVerificationWorker.VerifyProfileAsync(
                verificationRequest,
                options);
        await Task.WhenAll(safeVerificationTask, namVerificationTask).ConfigureAwait(false);
        PressureImplementationObservation safeVerification =
            await safeVerificationTask.ConfigureAwait(false);
        PressureImplementationObservation namVerification =
            await namVerificationTask.ConfigureAwait(false);
        PressureVerificationPair verification = new(
            verificationPercent,
            verificationTarget,
            WarmupProfilePercent,
            checked(
                options.CgroupCapBytes
                * WarmupProfilePercent
                / 100),
            verificationInitialization,
            safeVerification,
            namVerification,
            ExactParity(
                safeVerification.ChildResult,
                namVerification.ChildResult));
        await safeVerificationWorker.DisposeAsync().ConfigureAwait(false);
        await namVerificationWorker.DisposeAsync().ConfigureAwait(false);

        DateTime completedUtc = DateTime.UtcNow;
        bool profileIsolation = ProfileIsolationPassed(
            profiles,
            verification,
            workerLifecycles);
        bool measuredParity = profiles.All(
            profile => profile.Statistics.CorrectnessGatePassed);
        bool exactParity = measuredParity && verification.ExactParityPassed;
        bool performanceGate = profiles.All(
            profile => profile.Statistics.PerformanceGatePassed);
        // UGG override: UGG7001
        // Why: Only profiles that demand at least twice the memory limit count toward the summary's pressure qualification.
        PressureMatrixSummary summary = new(
            startedUtc,
            completedUtc,
            totalMeasuredMilliseconds,
            totalInitializationMilliseconds,
            Stopwatch.GetElapsedTime(endToEndStart).TotalMilliseconds,
            profiles.Count(ProfileCompleted),
            profiles.Count(profile => !ProfileCompleted(profile)),
            profileIsolation,
            exactParity,
            profiles.All(profile => profile.Statistics.DeadlineGatePassed),
            profiles.Where(profile => profile.ProfilePercent >= 200)
                .All(profile => profile.Statistics.PressureQualified),
            performanceGate,
            profileIsolation
                && exactParity
                && profiles.All(profile => profile.Statistics.GatePassed));
        Dictionary<string, string> hostConfiguration = new(StringComparer.Ordinal)
        {
            ["os"] = Environment.OSVersion.ToString(),
            ["framework"] = Environment.Version.ToString(),
            ["hostLogicalProcessors"] = Environment.ProcessorCount.ToString(
                CultureInfo.InvariantCulture),
            ["dockerInfo"] = dockerInfo,
            ["safeCpuSet"] = options.SafeCpuSet,
            ["namCpuSet"] = options.NamCpuSet,
            ["cpuQuota"] = "none",
            ["pairExecution"] =
                "sequential with an even alternating order in each profile",
            ["profileInitialization"] =
                "fresh containers per pair, four fixed warmups, and six fixed measured-path preparations per implementation",
            ["crossProfileProcessState"] = "none",
            ["crossSampleProcessState"] = "none",
            ["memorySwapPolicy"] = "memory-swap equals memory; swappiness 0",
            ["gcServer"] = "1",
            ["gcHeapCount"] = "4",
            ["tieredCompilation"] = "0",
            ["tieredPgo"] = "0",
            ["pipelineWorkersPerImplementation"] = "1",
            ["safeTransientArrayPoolArraysPerBucket"] = "1",
            ["safeAdmission"] = "runtime tracked ArrayPool bucket budget",
            ["namAdmission"] = "runtime retained owner capacity",
            ["requestedRetentionDepth"] = options.RetentionDepth.ToString(
                CultureInfo.InvariantCulture),
            ["samplesPerProfile"] = options.SamplesPerProfile.ToString(
                CultureInfo.InvariantCulture),
            ["stressProfileSamples"] =
                $"{StressProfilePercent} percent uses "
                + $"{StressProfileSamples} complete paired samples",
            ["measurementPreparation"] =
                "each timed request has ordinal 11 after four warmups and six selected-profile preparations",
            ["measurementEvidence"] =
                "predeclared plan and terminal completion without per-chunk evidence",
            ["measurementBoundary"] =
                "host starts before BeginProcessing and stops at ProcessingCompleted",
            ["cgroupPeakTelemetry"] =
                "one reset before preparation, then a recorded cumulative peak before each request",
            ["exactVerification"] =
                "maximum deterministic prefix after all measured profiles",
            ["gcHeapHardLimitPercent"] = options.GcHeapHardLimitPercent.ToString(
                CultureInfo.InvariantCulture),
            ["pressureQualification"] =
                "informational constrained-memory check; it requires the equal binary cap, no swap, and at least 2x cumulative demand; it does not require GC collections or a resident-peak threshold"
        };
        PressureMatrixReport report = new(
            commit,
            imageId,
            binaryIdentities,
            options.CgroupCapBytes,
            "binary bytes; 256 MiB = 268435456 bytes",
            options.DeadlineMilliseconds,
            options.RetentionDepth,
            options.ProgressEveryChunks,
            options.SamplesPerProfile,
            options.Seed,
            options.ProfilePercents,
            profiles,
            verification,
            summary,
            hostConfiguration,
            commands,
            [
                "The host samples Docker and cgroup metrics outside each worker.",
                "The child does not run a benchmark timer or scan allocator statistics during processing.",
                "Measured child results contain no per-chunk evidence.",
                "Each paired sample uses new containers, four fixed warmups, and six measured-path preparations.",
                "Both workers disable tiered compilation and tiered PGO.",
                "The 10000-percent stress profile uses six complete paired samples.",
                "Each measured profile materializes every output and completes its mapped handoff.",
                "One exact maximum-demand run follows measurement. It reads every output byte."
            ],
            workerLifecycles);
        await checkpointWriter.WriteFinalReportAsync(report).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(summary, VoxelJson.Options));
        Console.WriteLine(options.OutputPath);
        return options.Enforce && !summary.GatePassed ? 3 : 0;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The diagnostic boundary captures any worker failure and writes a complete failure report.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The started DockerWorker is disposed in the immediately enclosing finally block.")]
    internal static async Task<int> RunSustainedDiagnosticAsync(
        string[] args)
    {
        Options options = Options.Parse(args);
        if (options.ProfilePercents.Count != 1
            || options.ProfilePercents[0] != WarmupProfilePercent)
        {
            throw new ArgumentException(
                "The sustained diagnostic requires only the 1000-percent profile.",
                nameof(args));
        }

        if (!string.Equals(
                options.SafeCpuSet,
                options.NamCpuSet,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The sustained diagnostic requires one shared CPU set.",
                nameof(args));
        }

        DateTime startedUtc = DateTime.UtcNow;
        // UGG override: UGG7001
        // Why: Reading the commit hash must not stall the diagnostic: after ten seconds git is killed and a TimeoutException ends the run.
        string commit = (await RunCommandAsync(
            "git",
            ["-C", options.RepositoryRoot, "rev-parse", "HEAD"],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false)).StandardOutput.Trim();
        string workingTreeSourceSha256 =
            await CaptureWorkingTreeSourceSha256Async(
                options.RepositoryRoot).ConfigureAwait(false);
        List<PressureBinaryIdentity> binaryIdentities =
            CaptureBinaryIdentities(
                options.RepositoryRoot,
                commit);
        // UGG override: UGG7001
        // Why: Inspecting the image must not stall the diagnostic: after twenty seconds docker is killed and a TimeoutException ends the run.
        string imageId = (await RunCommandAsync(
            "docker",
            [
                "image",
                "inspect",
                "--format",
                "{{.Id}}",
                options.Image
            ],
            TimeSpan.FromSeconds(20)).ConfigureAwait(false)).StandardOutput.Trim();
        PressureSustainedDiagnosticOptionsSnapshot diagnosticOptions =
            new(
                options.RepositoryRoot,
                options.Image,
                options.OutputPath,
                options.NamCpuSet,
                options.CgroupCapBytes,
                options.DeadlineMilliseconds,
                options.RetentionDepth,
                options.Seed,
                options.PidsLimit,
                options.GcHeapHardLimitPercent,
                WarmupProfilePercent,
                DockerWorker.WarmupPassCount,
                MeasurementPreparationPassCount,
                120,
                10,
                1,
                5);
        List<string> commands = [];
        List<PressureWorkerLifecycle> lifecycles = [];
        List<PressureSustainedDiagnosticTrace> traces = [];
        List<PressureProfileResult> safeBaseline = [];
        string? failure = null;
        using WindowsHostProcessorSampler hostSampler = new();
        List<PressureHostProcessorSample> initialHostSamples = [];
        // UGG override: UGG7001
        // Why: The baseline median uses as many host samples as the stability policy later requires in a row.
        for (int index = 0;
            index < PressureHostStabilityPolicy
                .RequiredConsecutiveSamples;
            index++)
        {
            initialHostSamples.Add(
                await hostSampler.SampleAsync().ConfigureAwait(false));
        }

        double initialPerformanceMedian =
            PressureHostStabilityPolicy
                .MedianProcessorPerformance(
                    initialHostSamples);
        (string Label, string Implementation, int WorkerCount)[] plan =
        [
            ("Safe-12", "SafeCSharp", 12),
            ("NAM-10", "NAM", 10),
            ("NAM-8", "NAM", 8),
            ("NAM-6", "NAM", 6)
        ];
        foreach ((string label, string implementation, int workerCount)
            in plan)
        {
            PressureHostStateGate hostGate =
                await WaitForStableHostAsync(
                    hostSampler,
                    initialPerformanceMedian,
                    diagnosticOptions).ConfigureAwait(false);
            if (!hostGate.Passed)
            {
                failure =
                    $"The host-state gate failed before {label}: "
                    + hostGate.FailureReason;
                await WriteSustainedDiagnosticAsync(
                    options.OutputPath,
                    commit,
                    workingTreeSourceSha256,
                    imageId,
                    binaryIdentities,
                    diagnosticOptions,
                    commands,
                    initialPerformanceMedian,
                    initialHostSamples,
                    traces,
                    lifecycles,
                    new PressureSustainedDiagnosticHostGateFailure(
                        label,
                        hostGate),
                    failure,
                    startedUtc).ConfigureAwait(false);
                return DiagnosticFailureExitCode;
            }

            List<PressureImplementationObservation> warmups = [];
            List<PressureImplementationObservation> preparations = [];
            PressureImplementationObservation timed = default;
            List<bool> exactParityByOrdinal = [];
            DockerWorker? worker = null;
            PressureWorkerLifecycle lifecycle = default;
            // UGG override: UGG3106
            // Why: A failure of one configuration is not lost: its type and message go into the report, and the diagnostic returns a failure code.
            try
            {
                worker = await DockerWorker.StartAsync(
                    options,
                    implementation,
                    options.NamCpuSet,
                    imageId,
                    commands,
                    lifecycles,
string.Equals(implementation, "NAM", StringComparison.Ordinal) ? workerCount
                        : null).ConfigureAwait(false);
                if (worker.StartupRuntime.ProcessorCount != 12)
                {
                    throw new InvalidOperationException(
                        "The diagnostic container must expose 12 processors.");
                }

                PressureProfileRequest request = new(
                    WarmupProfilePercent,
                    options.CgroupCapBytes,
                    checked(
                        options.CgroupCapBytes
                        * WarmupProfilePercent
                        / 100),
                    options.DeadlineMilliseconds,
                    options.Seed,
                    options.RetentionDepth,
                    options.ProgressEveryChunks,
                    Diagnostic:
                        new PressureDiagnosticRequest(
                            VerifyExactOutput: true));
                for (int index = 0;
                    index < DockerWorker.WarmupPassCount;
                    index++)
                {
                    PressureImplementationObservation observation =
                        await worker.RunDiagnosticRequestAsync(
                            request with
                            {
                                Warmup = true
                            },
                            options,
                            PressureCommandKind.Warmup,
                            enforceDeadline: false).ConfigureAwait(false);
                    ValidateDiagnosticObservation(
                        observation,
                        workerCount,
                        index + 1);
                    warmups.Add(observation);
                }

                for (int index = 0;
                    index < MeasurementPreparationPassCount;
                    index++)
                {
                    PressureImplementationObservation observation =
                        await worker.RunDiagnosticRequestAsync(
                            request,
                            options,
                            PressureCommandKind.RunProfile,
                            enforceDeadline: false).ConfigureAwait(false);
                    ValidateDiagnosticObservation(
                        observation,
                        workerCount,
                        DockerWorker.WarmupPassCount
                            + index
                            + 1);
                    preparations.Add(observation);
                }

                timed = await worker.RunDiagnosticRequestAsync(
                    request,
                    options,
                    PressureCommandKind.RunProfile,
                    enforceDeadline: true).ConfigureAwait(false);
                ValidateDiagnosticObservation(
                    timed,
                    workerCount,
                    TimedMeasurementRequestOrdinal);
                PressureImplementationObservation[] allRequests =
                    warmups
                        .Concat(preparations)
                        .Append(timed)
                        .ToArray();
                if (string.Equals(implementation, "SafeCSharp", StringComparison.Ordinal))
                {
                    // UGG override: UGG4003
                    // Why: Every warmup, preparation and timed observation here passed validation, which throws unless the child result is present.
                    safeBaseline.AddRange(
                        allRequests.Select(
                            static observation =>
                                observation.ChildResult!.Value));
                    exactParityByOrdinal.AddRange(
                        Enumerable.Repeat(
                            true,
                            allRequests.Length));
                }
                else
                {
                    if (safeBaseline.Count != allRequests.Length)
                    {
                        throw new InvalidDataException(
                            "The Safe baseline request count is not complete.");
                    }

                    for (int index = 0;
                        index < allRequests.Length;
                        index++)
                    {
                        bool parity = DiagnosticExactParity(
                            safeBaseline[index],
                            allRequests[index].ChildResult);
                        exactParityByOrdinal.Add(parity);
                        if (!parity)
                        {
                            throw new InvalidDataException(
                                $"The {label} output differs at request ordinal {index + 1}.");
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                failure =
                    $"{label} failed: {exception.GetType().FullName}: "
                    + exception.Message;
            }
            finally
            {
                if (worker is not null)
                {
                    await worker.DisposeAsync().ConfigureAwait(false);
                    lifecycle = lifecycles[^1];
                }
            }

            PressureHostProcessorSample hostAfter =
                await hostSampler.SampleAsync().ConfigureAwait(false);
            bool allRequestsVerified =
                failure is null
                && warmups.Count == DockerWorker.WarmupPassCount
                && preparations.Count
                    == MeasurementPreparationPassCount
                && DiagnosticObservationPassed(timed, workerCount)
                && exactParityByOrdinal.Count
                    == DockerWorker.WarmupPassCount
                        + MeasurementPreparationPassCount
                        + 1
                && exactParityByOrdinal.All(
                    static value => value)
                && lifecycle.DisposalCompleted
                && lifecycle.ContainerAbsentAfterDisposal == true;
            traces.Add(new PressureSustainedDiagnosticTrace(
                label,
                implementation,
                workerCount,
                hostGate,
                hostAfter,
                warmups,
                preparations,
                timed,
                exactParityByOrdinal,
                allRequestsVerified,
                lifecycle));
            await WriteSustainedDiagnosticAsync(
                options.OutputPath,
                commit,
                workingTreeSourceSha256,
                imageId,
                binaryIdentities,
                diagnosticOptions,
                commands,
                initialPerformanceMedian,
                initialHostSamples,
                traces,
                lifecycles,
                null,
                failure,
                startedUtc).ConfigureAwait(false);
            if (failure is not null || !allRequestsVerified)
            {
                return DiagnosticFailureExitCode;
            }
        }

        return 0;
    }

    private static async Task<PressureHostStateGate>
        WaitForStableHostAsync(
            WindowsHostProcessorSampler sampler,
            double initialPerformanceMedian,
            PressureSustainedDiagnosticOptionsSnapshot options)
    {
        List<PressureHostProcessorSample> samples = [];
        using CancellationTokenSource timeout = new(
            TimeSpan.FromSeconds(
                options.HostGateTimeoutSeconds));
        try
        {
            while (true)
            {
                samples.Add(
                    await sampler.SampleAsync(
                        timeout.Token).ConfigureAwait(false));
                if (PressureHostStabilityPolicy.HasStableTail(
                        samples,
                        initialPerformanceMedian,
                        options.MaximumHostCpuPercent,
                        options.MaximumProcessorQueueLength,
                        options.MaximumProcessorPerformanceDelta))
                {
                    return new PressureHostStateGate(
                        samples,
                        true,
                        string.Empty);
                }
            }
        }
        catch (OperationCanceledException)
            when (timeout.IsCancellationRequested)
        {
            return new PressureHostStateGate(
                samples,
                false,
                "The host did not supply three stable samples within 120 seconds.");
        }
    }

    private static void ValidateDiagnosticObservation(
        PressureImplementationObservation observation,
        int expectedWorkerCount,
        long expectedRequestOrdinal)
    {
        if (!DiagnosticObservationPassed(
                observation,
                expectedWorkerCount)
            || observation.ChildResult?.StateAfterReset
                    ?.RequestOrdinal
                != expectedRequestOrdinal)
        {
            throw new InvalidDataException(
                $"{observation.Implementation} request ordinal "
                + $"{expectedRequestOrdinal} did not produce complete diagnostic evidence.");
        }
    }

    private static bool DiagnosticObservationPassed(
        PressureImplementationObservation observation,
        int expectedWorkerCount)
    {
        if (observation.Outcome
                != PressureProfileOutcome.Completed
            || !observation.CorrectnessPassed
            || observation.ChildResult is not { } result
            || result.ActiveWorkerCount
                != expectedWorkerCount
            || result.StateAfterReset is not
            {
                LogicalResetPassed: true
            }
            || result.Diagnostics is not { } diagnostics
            || diagnostics.Workers.Count
                != expectedWorkerCount
            || result.ChunkEvidence.Count
                != result.CompletedChunks
            || result.ChunkEvidence.Count == 0
            || result.CanonicalEvidenceHash.Length == 0
            || result.ChunkEvidence.Any(
                static chunk =>
                    !chunk.ExactVerificationPassed)
            || !observation.ExternalBefore.Cgroup.Available
            || !observation.ExternalAfter.Cgroup.Available
            || !observation.ExternalBefore.Available
            || !observation.ExternalAfter.Available)
        {
            return false;
        }

        bool nam = string.Equals(
            observation.Implementation,
            "NAM",
            StringComparison.Ordinal);
        long partitionBytes = 0;
        int partitionChunks = 0;
        HashSet<int> indexes = [];
        foreach (PressureWorkerDiagnostic worker
            in diagnostics.Workers)
        {
            if (!indexes.Add(worker.WorkerIndex)
                || worker.PartitionChunkCount <= 0
                || worker.PartitionLogicalBytes <= 0
                || worker.StartedUtc == default
                || worker.ProcessingCompletedUtc
                    < worker.StartedUtc
                || worker.FinishedUtc
                    < worker.ProcessingCompletedUtc
                || worker.ProcessingMilliseconds <= 0
                || worker.FinishLatencyMilliseconds < 0
                || nam
                    && (!worker.AllocatorBefore.Available
                        || !worker.AllocatorAfterProcessing.Available
                        || !worker.AllocatorAfterReset.Available))
            {
                return false;
            }

            partitionBytes = checked(
                partitionBytes
                + worker.PartitionLogicalBytes);
            partitionChunks = checked(
                partitionChunks
                + worker.PartitionChunkCount);
        }

        return partitionBytes
                == result.RealizedCumulativeDemandBytes
            && partitionChunks == result.CompletedChunks;
    }

    private static bool DiagnosticExactParity(
        PressureProfileResult safe,
        PressureProfileResult? nam)
    {
        if (nam is not { } right)
        {
            return false;
        }

        return CompletionParity(safe, right)
            && safe.ChunkEvidence.Count
                == safe.CompletedChunks
            && right.ChunkEvidence.Count
                == right.CompletedChunks
            && safe.ChunkEvidence.Count != 0
            && safe.ChunkEvidence.SequenceEqual(
                right.ChunkEvidence)
            && safe.CanonicalEvidenceHash.Length != 0
            && string.Equals(
                safe.CanonicalEvidenceHash,
                right.CanonicalEvidenceHash,
                StringComparison.Ordinal);
    }

    private static async Task WriteSustainedDiagnosticAsync(
        string outputPath,
        string commit,
        string workingTreeSourceSha256,
        string imageId,
        IReadOnlyList<PressureBinaryIdentity> binaryIdentities,
        PressureSustainedDiagnosticOptionsSnapshot options,
        IReadOnlyList<string> commands,
        double initialPerformanceMedian,
        IReadOnlyList<PressureHostProcessorSample>
            initialHostSamples,
        List<PressureSustainedDiagnosticTrace> traces,
        List<PressureWorkerLifecycle> lifecycles,
        PressureSustainedDiagnosticHostGateFailure?
            hostGateFailure,
        string? failure,
        DateTime startedUtc)
    {
        int? activeContainers =
            await CountTaskContainersAsync().ConfigureAwait(false);
        PressureSustainedDiagnosticCleanup cleanup = new(
            traces.Count,
            lifecycles.Count,
            lifecycles.All(
                static lifecycle =>
                    lifecycle.DisposalCompleted),
            lifecycles.All(
                static lifecycle =>
                    lifecycle.ContainerAbsentAfterDisposal == true),
            activeContainers);
        PressureSustainedDiagnosticReport report = new(
            commit,
            workingTreeSourceSha256,
            imageId,
            binaryIdentities,
            options,
            commands.ToArray(),
            initialPerformanceMedian,
            initialHostSamples.ToArray(),
            traces.ToArray(),
            cleanup,
            hostGateFailure,
            failure,
            startedUtc,
            DateTime.UtcNow);
        await AtomicPressureArtifactFile.WriteJsonAsync(
            outputPath,
            report,
            new JsonSerializerOptions(VoxelJson.Options)
            {
                WriteIndented = true
            }).ConfigureAwait(false);
    }

    // UGG override: UGG7001
    // Why: Listing leftover containers for the report must not hang: after ten seconds docker is killed and a TimeoutException is thrown.
    private static Task<int?> CountTaskContainersAsync() =>
        CountContainersAsync("nam-voxel-", TimeSpan.FromSeconds(10));

    // Null means unknown: a failed listing says nothing about containers.
    private static async Task<int?> CountContainersAsync(string nameFilter, TimeSpan timeout)
    {
        CommandResult result = await RunCommandAsync(
            "docker",
            [
                "ps",
                "-a",
                "--filter",
                $"name={nameFilter}",
                "--format",
                "{{.ID}}"
            ],
            timeout,
            requireSuccess: false).ConfigureAwait(false);
        return result.ExitCode != 0
            ? null
            : result.StandardOutput.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private static async Task<string>
        CaptureWorkingTreeSourceSha256Async(
            string repositoryRoot)
    {
        // UGG override: UGG7001
        // Why: Reading the uncommitted diff for the source hash must not hang: after twenty seconds git is killed and a TimeoutException is thrown.
        CommandResult diff = await RunCommandAsync(
            "git",
            [
                "-C",
                repositoryRoot,
                "diff",
                "--binary",
                "--no-ext-diff",
                "HEAD",
                "--"
            ],
            TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        // UGG override: UGG7001
        // Why: Listing untracked files for the source hash must not hang: after ten seconds git is killed and a TimeoutException is thrown.
        CommandResult untracked = await RunCommandAsync(
            "git",
            [
                "-C",
                repositoryRoot,
                "ls-files",
                "--others",
                "--exclude-standard"
            ],
            TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        using IncrementalHash hash =
            IncrementalHash.CreateHash(
                HashAlgorithmName.SHA256);
        hash.AppendData(
            Encoding.UTF8.GetBytes(
                diff.StandardOutput));
        string[] paths = untracked.StandardOutput.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries)
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (string relativePath in paths)
        {
            string fullPath = Path.GetFullPath(
                Path.Combine(
                    repositoryRoot,
                    relativePath));
            hash.AppendData(
                Encoding.UTF8.GetBytes(
                    relativePath));
            hash.AppendData(
                await File.ReadAllBytesAsync(
                    fullPath).ConfigureAwait(false));
        }

        return Convert.ToHexString(
            hash.GetHashAndReset());
    }

    private static PressureCurrentProfileCheckpoint
        CreateCurrentProfileCheckpoint(
            PressureProfileRequest request,
            IReadOnlyList<PressurePairedObservation> observations,
            IReadOnlyList<PressureProfileInitialization> initializations) =>
        new(
            request.ProfilePercent,
            request.CgroupCapBytes,
            request.RequestedCumulativeDemandBytes,
            observations.ToArray(),
            initializations.ToArray());

    // UGG override: UGG7001
    // Why: Up to 100 percent the native side only has to be faster, so the failure report states a required speedup of one.
    private static PressureProfileGateFailure CreateProfileGateFailure(
        PressureProfilePair failedProfile,
        int requiredSampleCount) =>
        new(
            failedProfile.ProfilePercent,
            requiredSampleCount,
            failedProfile.ProfilePercent <= 100
                ? 1.00
                : RequiredSpeedup(failedProfile.ProfilePercent),
            1.00,
            failedProfile.Statistics);

    private static async Task WriteProfileGateFailureReportAsync(
        Options options,
        string commit,
        string imageId,
        IReadOnlyList<PressureBinaryIdentity> binaryIdentities,
        IReadOnlyList<PressureProfilePair> profiles,
        PressureProfilePair failedProfile,
        PressureProfileGateFailure failure,
        IReadOnlyList<string> commands,
        List<PressureWorkerLifecycle> workerLifecycles,
        DateTime startedUtc,
        long endToEndStart,
        double totalMeasuredMilliseconds,
        double totalInitializationMilliseconds,
        int completedPairCount,
        MatrixCheckpointWriter checkpointWriter)
    {
        int expectedLifecycleCount = checked(completedPairCount * 2);
        // UGG override: UGG7001
        // Why: An unknown container absence counts as still active until proven removed.
        int activeWorkerCount = workerLifecycles.Count(
            static lifecycle =>
                !lifecycle.DisposalCompleted
                || lifecycle.ContainerAbsentAfterDisposal != true);
        PressureCurrentProfileCheckpoint preservedCurrentProfile = new(
            failedProfile.ProfilePercent,
            failedProfile.CgroupCapBytes,
            failedProfile.RequestedCumulativeDemandBytes,
            failedProfile.Observations.ToArray(),
            (failedProfile.SampleInitializations
                ?? [failedProfile.Initialization]).ToArray());
        PressureMatrixCleanupState cleanup = new(
            expectedLifecycleCount,
            workerLifecycles.Count,
            workerLifecycles.Count == expectedLifecycleCount,
            workerLifecycles.All(
                static lifecycle => lifecycle.DisposalCompleted),
            workerLifecycles.All(
                static lifecycle =>
                    lifecycle.ContainerAbsentAfterDisposal == true),
            activeWorkerCount);
        PressureMatrixGateFailureReport report = new(
            commit,
            imageId,
            binaryIdentities,
            options.ToSnapshot(),
            profiles.ToArray(),
            failedProfile,
            failure,
            commands.ToArray(),
            workerLifecycles.ToArray(),
            cleanup,
            preservedCurrentProfile,
            PreservedCurrentPair: null,
            startedUtc,
            DateTime.UtcNow,
            totalMeasuredMilliseconds,
            totalInitializationMilliseconds,
            Stopwatch.GetElapsedTime(
                endToEndStart).TotalMilliseconds);
        await checkpointWriter.WriteFinalReportAsync(report).ConfigureAwait(false);
    }

    private static async Task<IsolatedPairRun> RunIsolatedPairAsync(
        Options options,
        PressureProfileRequest request,
        string imageId,
        List<string> commands,
        List<PressureWorkerLifecycle> workerLifecycles,
        int pairOrdinal,
        int sampleIndex,
        bool safeFirst,
        MatrixCheckpointWriter checkpointWriter,
        IReadOnlyList<PressureProfilePair> completedProfiles,
        IReadOnlyList<PressurePairedObservation> completedObservations,
        IReadOnlyList<PressureProfileInitialization> completedInitializations)
    {
        DateTime initializationStartedUtc = DateTime.UtcNow;
        long initializationStart = Stopwatch.GetTimestamp();
        Task<DockerWorker> safeStart = DockerWorker.StartAsync(
            options,
            "SafeCSharp",
            options.SafeCpuSet,
            imageId,
            commands,
            workerLifecycles);
        Task<DockerWorker> namStart = DockerWorker.StartAsync(
            options,
            "NAM",
            options.NamCpuSet,
            imageId,
            commands,
            workerLifecycles);
        try
        {
            await Task.WhenAll(safeStart, namStart).ConfigureAwait(false);
        }
        catch
        {
            if (safeStart.IsCompletedSuccessfully)
            {
                await (await safeStart.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            }

            if (namStart.IsCompletedSuccessfully)
            {
                await (await namStart.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        DockerWorker safe = await safeStart.ConfigureAwait(false);
        DockerWorker nam = await namStart.ConfigureAwait(false);
        string safeContainerName = safe.ContainerName;
        string namContainerName = nam.ContainerName;
        PreparationSeries safePreparation = PreparationSeries.Empty;
        PreparationSeries namPreparation = PreparationSeries.Empty;
        PressureImplementationObservation safeObservation = default;
        PressureImplementationObservation namObservation = default;
        bool safeTimedRequestStarted = false;
        bool namTimedRequestStarted = false;
        long safeTimedRequestOrdinal = 0;
        long namTimedRequestOrdinal = 0;
        bool equivalentMeasuredPath = false;
        bool preparationReset = false;
        double initializationMilliseconds = 0;
        double preparationMilliseconds = 0;
        List<PressurePreparationSeriesCheckpoint> completedPreparations = [];

        async Task CheckpointCurrentPairAsync()
        {
            PressureCurrentPairCheckpoint currentPair = new(
                pairOrdinal,
                sampleIndex,
                safeFirst,
                safeTimedRequestStarted ? safeObservation : null,
                namTimedRequestStarted ? namObservation : null,
                safeTimedRequestStarted,
                namTimedRequestStarted,
                completedPreparations.ToArray());
            await checkpointWriter.WriteCheckpointAsync(
                completedProfiles,
                CreateCurrentProfileCheckpoint(
                    request,
                    completedObservations,
                    completedInitializations),
                currentPair,
                commands,
                workerLifecycles,
                [safe.CaptureCheckpoint(), nam.CaptureCheckpoint()]).ConfigureAwait(false);
        }

        async Task CheckpointPreparationAsync(
            DockerWorker worker,
            PreparationSeries series)
        {
            PressurePreparationSeriesCheckpoint preparation = new(
                pairOrdinal,
                sampleIndex,
                safeFirst,
                worker.Implementation,
                request.ProfilePercent,
                request.RequestedCumulativeDemandBytes,
                series.ElapsedMilliseconds,
                series.Attempts,
                MeasurementPreparationPassCount,
                series.Attempts.Count
                    == MeasurementPreparationPassCount);
            completedPreparations.Add(preparation);
            await CheckpointCurrentPairAsync().ConfigureAwait(false);
        }

        try
        {
            if (!PressureCompilationPolicy.HasEquivalentDisabledTiering(
                    safe.StartupRuntime,
                    nam.StartupRuntime))
            {
                throw new InvalidOperationException(
                    "Both workers must disable tiered compilation and tiered PGO.");
            }

            await Task.WhenAll(
                safe.WarmAsync(
                    options,
                    checkpointWriter.SignalActivity),
                nam.WarmAsync(
                    options,
                    checkpointWriter.SignalActivity)).ConfigureAwait(false);
            initializationMilliseconds = Stopwatch.GetElapsedTime(
                initializationStart).TotalMilliseconds;
            if (safeFirst)
            {
                safePreparation = await PrepareMeasurementSeriesAsync(
                    safe,
                    request,
                    options,
                    checkpointWriter.SignalActivity).ConfigureAwait(false);
                preparationMilliseconds +=
                    safePreparation.ElapsedMilliseconds;
                await CheckpointPreparationAsync(
                    safe,
                    safePreparation).ConfigureAwait(false);
                safeObservation = await safe.RunProfileAsync(
                    request,
                    options).ConfigureAwait(false);
                safeTimedRequestStarted = true;
                safeTimedRequestOrdinal = safe.CurrentRequestOrdinal;
                await CheckpointCurrentPairAsync().ConfigureAwait(false);

                namPreparation = await PrepareMeasurementSeriesAsync(
                    nam,
                    request,
                    options,
                    checkpointWriter.SignalActivity).ConfigureAwait(false);
                preparationMilliseconds +=
                    namPreparation.ElapsedMilliseconds;
                await CheckpointPreparationAsync(
                    nam,
                    namPreparation).ConfigureAwait(false);
                namObservation = await nam.RunProfileAsync(
                    request,
                    options).ConfigureAwait(false);
                namTimedRequestStarted = true;
                namTimedRequestOrdinal = nam.CurrentRequestOrdinal;
                await CheckpointCurrentPairAsync().ConfigureAwait(false);
            }
            else
            {
                namPreparation = await PrepareMeasurementSeriesAsync(
                    nam,
                    request,
                    options,
                    checkpointWriter.SignalActivity).ConfigureAwait(false);
                preparationMilliseconds +=
                    namPreparation.ElapsedMilliseconds;
                await CheckpointPreparationAsync(
                    nam,
                    namPreparation).ConfigureAwait(false);
                namObservation = await nam.RunProfileAsync(
                    request,
                    options).ConfigureAwait(false);
                namTimedRequestStarted = true;
                namTimedRequestOrdinal = nam.CurrentRequestOrdinal;
                await CheckpointCurrentPairAsync().ConfigureAwait(false);

                safePreparation = await PrepareMeasurementSeriesAsync(
                    safe,
                    request,
                    options,
                    checkpointWriter.SignalActivity).ConfigureAwait(false);
                preparationMilliseconds +=
                    safePreparation.ElapsedMilliseconds;
                await CheckpointPreparationAsync(
                    safe,
                    safePreparation).ConfigureAwait(false);
                safeObservation = await safe.RunProfileAsync(
                    request,
                    options).ConfigureAwait(false);
                safeTimedRequestStarted = true;
                safeTimedRequestOrdinal = safe.CurrentRequestOrdinal;
                await CheckpointCurrentPairAsync().ConfigureAwait(false);
            }

            initializationMilliseconds += preparationMilliseconds;
            equivalentMeasuredPath =
                safePreparation.Attempts.Count
                    == MeasurementPreparationPassCount
                && namPreparation.Attempts.Count
                    == MeasurementPreparationPassCount
                && PreparationPathPassed(
                    request,
                    safePreparation.Attempts[^1],
                    namPreparation.Attempts[^1]);
            preparationReset =
                PreparationSeriesResetPassed(safePreparation)
                && PreparationSeriesResetPassed(namPreparation);
            if (!equivalentMeasuredPath
                || !preparationReset
                || safeTimedRequestOrdinal
                    != TimedMeasurementRequestOrdinal
                || namTimedRequestOrdinal
                    != TimedMeasurementRequestOrdinal)
            {
                throw new InvalidOperationException(
                    "The isolated measurement preparation is not valid.");
            }
        }
        finally
        {
            try
            {
                await safe.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await nam.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (!CompletedLifecyclePassed(
                workerLifecycles,
                safeContainerName,
                DockerWorker.WarmupPassCount
                    + safePreparation.Attempts.Count
                    + Convert.ToInt32(safeTimedRequestStarted))
            || !CompletedLifecyclePassed(
                workerLifecycles,
                namContainerName,
                DockerWorker.WarmupPassCount
                    + namPreparation.Attempts.Count
                    + Convert.ToInt32(namTimedRequestStarted)))
        {
            throw new InvalidOperationException(
                "An isolated sample container did not complete disposal.");
        }

        PressureProfileInitialization initialization = new(
            pairOrdinal,
            initializationStartedUtc,
            initializationMilliseconds,
            safeContainerName,
            namContainerName,
            DockerWorker.WarmupPassCount,
            WarmupProfilePercent,
            checked(
                options.CgroupCapBytes
                * WarmupProfilePercent
                / 100),
            new PressureMeasurementPreparation(
                request.ProfilePercent,
                request.RequestedCumulativeDemandBytes,
                preparationMilliseconds,
                safePreparation.Attempts.Count == 0
                    ? default
                    : safePreparation.Attempts[^1],
                namPreparation.Attempts.Count == 0
                    ? default
                    : namPreparation.Attempts[^1],
                equivalentMeasuredPath,
                preparationReset,
                safePreparation.Attempts,
                namPreparation.Attempts,
                MeasurementPreparationPassCount,
                safeTimedRequestOrdinal,
                namTimedRequestOrdinal,
                safeTimedRequestStarted,
                namTimedRequestStarted));
        PressurePairedObservation observation = new(
            sampleIndex,
            safeObservation,
            namObservation,
            StructuralParity(
                safeObservation.ChildResult,
                namObservation.ChildResult),
            safeFirst);
        return new IsolatedPairRun(observation, initialization);
    }

    private static async Task<PreparationSeries>
        PrepareMeasurementSeriesAsync(
            DockerWorker worker,
            PressureProfileRequest request,
            Options options,
            Action signalActivity)
    {
        long preparationStart = Stopwatch.GetTimestamp();
        List<PressureImplementationObservation> attempts =
            new(MeasurementPreparationPassCount);
        for (int attemptIndex = 0;
            attemptIndex < MeasurementPreparationPassCount;
            attemptIndex++)
        {
            PressureImplementationObservation observation =
                await worker.PrepareMeasurementAsync(
                    request,
                    options).ConfigureAwait(false);
            int expectedOrdinal =
                DockerWorker.WarmupPassCount + attemptIndex + 1;
            if (!PreparationObservationPassed(
                    request,
                    observation)
                || !ResetStatePassed(
                    observation.ChildResult?.StateAfterReset)
                || observation.ChildResult?.StateAfterReset?.RequestOrdinal
                    != expectedOrdinal
                || observation.ProfileElapsedMilliseconds is not > 0)
            {
                throw new InvalidOperationException(
                    "A measurement preparation attempt is not valid.");
            }

            attempts.Add(observation);
            signalActivity();
        }

        return new PreparationSeries(
            attempts.ToArray(),
            Stopwatch.GetElapsedTime(
                preparationStart).TotalMilliseconds);
    }

    private static bool PreparationSeriesResetPassed(
        PreparationSeries preparation) =>
        preparation.Attempts.Count
            == MeasurementPreparationPassCount
        && preparation.Attempts.All(
            static attempt => ResetStatePassed(
                attempt.ChildResult?.StateAfterReset));

    private static bool CompletedLifecyclePassed(
        IReadOnlyList<PressureWorkerLifecycle> lifecycles,
        string containerName,
        int expectedRequestCount)
    {
        PressureWorkerLifecycle[] matches = lifecycles
            .Where(
                lifecycle => string.Equals(lifecycle.ContainerName, containerName, StringComparison.Ordinal))
            .ToArray();
        // UGG override: UGG7001
        // Why: Exactly one lifecycle record must carry the container name; none or several fail the check. Request numbers start at one, and a container that served requests records one as its first; any other value fails the check.
        return matches.Length == 1
            && matches[0].DisposalCompleted
            && matches[0].ContainerAbsentAfterDisposal == true
            && matches[0].FirstRequestOrdinal == 1
            && matches[0].LastRequestOrdinal
                == expectedRequestCount
            && matches[0].RequestCount
                == expectedRequestCount;
    }

    private static int ExpectedSampleRequestCount(
        PressureProfileInitialization initialization,
        bool safe)
    {
        if (initialization.MeasurementPreparation is not { } preparation)
        {
            return -1;
        }

        IReadOnlyList<PressureImplementationObservation>? attempts =
            safe
                ? preparation.SafeAttempts
                : preparation.NamAttempts;
        bool timedRequestStarted = safe
            ? preparation.SafeTimedRequestStarted
            : preparation.NamTimedRequestStarted;
        // UGG override: UGG7001
        // Why: A preparation record without a list of attempts stands for one attempt, which is the contract's default attempt count.
        return initialization.WarmupPasses
            + (attempts?.Count ?? 1)
            + Convert.ToInt32(timedRequestStarted);
    }

    private static bool ProfileCompleted(PressureProfilePair profile) =>
        profile.Observations.All(
            static observation =>
                observation.Safe.Outcome
                    == PressureProfileOutcome.Completed
                && observation.Nam.Outcome
                    == PressureProfileOutcome.Completed
                && observation.Safe.CorrectnessPassed
                && observation.Nam.CorrectnessPassed);

    private static bool PreparationPathPassed(
        PressureProfileRequest request,
        PressureImplementationObservation safe,
        PressureImplementationObservation nam) =>
        PreparationObservationPassed(request, safe)
        && PreparationObservationPassed(request, nam)
        && StructuralParity(
            safe.ChildResult,
            nam.ChildResult);

    private static bool PreparationObservationPassed(
        PressureProfileRequest request,
        PressureImplementationObservation observation) =>
        observation.Outcome == PressureProfileOutcome.Completed
        && observation.CorrectnessPassed
        && observation.ChildResult is { } result
        && result.ExecutionMode == PressureExecutionMode.Measurement
        && result.ProfilePercent == request.ProfilePercent
        && result.RequestedCumulativeDemandBytes
            == request.RequestedCumulativeDemandBytes;

    private static bool PreparationResetPassed(
        PressureImplementationObservation safe,
        PressureImplementationObservation nam) =>
        ResetStatePassed(safe.ChildResult?.StateAfterReset)
        && ResetStatePassed(nam.ChildResult?.StateAfterReset);

    private static bool ResetStatePassed(
        PressureSessionState? state) =>
        state is { } captured
        && captured.RequestOrdinal > 0
        && captured.CompletedRequestCount
            == captured.RequestOrdinal
        && captured.AllocationPlanFingerprint > 0
        && captured.LogicalResetPassed;

    private static bool ProfileIsolationPassed(
        List<PressureProfilePair> profiles,
        PressureVerificationPair verification,
        List<PressureWorkerLifecycle> lifecycles)
    {
        Dictionary<string, int> containerOwners =
            new(StringComparer.Ordinal);
        for (int profileIndex = 0;
            profileIndex < profiles.Count;
            profileIndex++)
        {
            PressureProfilePair profile = profiles[profileIndex];
            IReadOnlyList<PressureProfileInitialization>? initializations =
                profile.SampleInitializations;
            if (initializations is null
                || initializations.Count != profile.Observations.Count
                || !PressureSamplePolicy.HasBalancedOrder(
                    profile.Observations))
            {
                return false;
            }

            for (int sampleIndex = 0;
                sampleIndex < profile.Observations.Count;
                sampleIndex++)
            {
                PressurePairedObservation observation =
                    profile.Observations[sampleIndex];
                PressureProfileInitialization initialization =
                    initializations[sampleIndex];
                int sampleOwner = checked(
                    ((profileIndex + 1) * 100_000) + sampleIndex);
                if (!string.Equals(initialization.SafeContainerName
, observation.Safe.Isolation.ContainerName, StringComparison.Ordinal) || !string.Equals(initialization.NamContainerName
, observation.Nam.Isolation.ContainerName, StringComparison.Ordinal))
                {
                    return false;
                }

                if (!RegisterContainer(
                        containerOwners,
                        initialization.SafeContainerName,
                        sampleOwner)
                    || !RegisterContainer(
                        containerOwners,
                        initialization.NamContainerName,
                        sampleOwner)
                    || !CompletedLifecyclePassed(
                        lifecycles,
                        initialization.SafeContainerName,
                        ExpectedSampleRequestCount(
                            initialization,
                            safe: true))
                    || !CompletedLifecyclePassed(
                        lifecycles,
                        initialization.NamContainerName,
                        ExpectedSampleRequestCount(
                            initialization,
                            safe: false)))
                {
                    return false;
                }
            }
        }

        int verificationOwner = -verification.ProfilePercent;
        bool namedContainersPassed = RegisterContainer(
                containerOwners,
                verification.Initialization.SafeContainerName,
                verificationOwner)
            && RegisterContainer(
                containerOwners,
                verification.Initialization.NamContainerName,
                verificationOwner)
            && RegisterContainer(
                containerOwners,
                verification.Safe.Isolation.ContainerName,
                verificationOwner)
            && RegisterContainer(
                containerOwners,
                verification.Nam.Isolation.ContainerName,
                verificationOwner);
        int measuredPairCount = profiles.Sum(
            static profile => profile.Observations.Count);
        // UGG override: UGG7001
        // Why: Request numbers start at one; a container that served no request records zero here and fails the check.
        if (!namedContainersPassed
            || lifecycles.Count != checked(
                (measuredPairCount + 1) * 2)
            || lifecycles.Any(
                static lifecycle =>
                    !lifecycle.DisposalCompleted
                    || lifecycle.ContainerAbsentAfterDisposal != true
                    || string.IsNullOrWhiteSpace(
                        lifecycle.ContainerId)
                    || lifecycle.ContainerProcessId <= 0
                    || string.IsNullOrWhiteSpace(
                        lifecycle.CgroupIdentity)
                    || lifecycle.FirstRequestOrdinal != 1
                    || lifecycle.LastRequestOrdinal
                        != lifecycle.RequestCount))
        {
            return false;
        }

        return lifecycles
                .Select(static lifecycle => lifecycle.ContainerName)
                .Distinct(StringComparer.Ordinal)
                .Count()
            == lifecycles.Count
            && lifecycles
                .Select(static lifecycle => lifecycle.ContainerId)
                .Distinct(StringComparer.Ordinal)
                .Count()
            == lifecycles.Count;
    }

    private static bool RegisterContainer(
        Dictionary<string, int> containerOwners,
        string containerName,
        int owner)
    {
        if (string.IsNullOrWhiteSpace(containerName))
        {
            return false;
        }

        if (containerOwners.TryGetValue(
                containerName,
                out int existingOwner))
        {
            return existingOwner == owner;
        }

        containerOwners.Add(containerName, owner);
        return true;
    }

    private static PressurePairedStatistics SummarizeProfile(
        int percent,
        Options options,
        List<PressurePairedObservation> observations)
    {
        if (observations.Count == 0)
        {
            throw new ArgumentException(
                "A pressure profile requires paired observations.",
                nameof(observations));
        }

        PressureImplementationObservation[] safeObservations = observations
            .Select(static observation => observation.Safe)
            .ToArray();
        PressureImplementationObservation[] namObservations = observations
            .Select(static observation => observation.Nam)
            .ToArray();
        bool namCompleted =
            PressureOutcomePolicy.AllSamplesCompletedWithinDeadline(
                namObservations);
        bool safeCompleted =
            PressureOutcomePolicy.AllSamplesCompletedWithinDeadline(
                safeObservations);
        bool parity = safeCompleted
            && namCompleted
            && observations.All(
                static observation =>
                    observation.StructuralParityPassed);
        bool completedPairOutputMismatch = observations.Any(
            static observation =>
                IsCompleted(observation.Safe)
                && IsCompleted(observation.Nam)
                && !observation.StructuralParityPassed);
        PressureOutcomeDecision outcomeDecision =
            PressureOutcomePolicy.Evaluate(
                percent,
                safeCompleted,
                namCompleted,
                parity,
                completedPairOutputMismatch,
                observations.Select(
                        static observation => observation.Safe.Outcome)
                    .ToArray(),
                observations.Select(
                        static observation => observation.Nam.Outcome)
                    .ToArray());
        bool decisiveNam = outcomeDecision.DecisiveNam;
        // UGG override: UGG4003
        // Why: The filter above keeps only pairs whose two runs completed, and a completed run has a profile time above zero.
        double[] speedups = observations
            .Where(
                static observation =>
                    IsCompleted(observation.Safe)
                    && IsCompleted(observation.Nam)
                    && observation.StructuralParityPassed)
            .Select(
                static observation =>
                    observation.Safe.ProfileElapsedMilliseconds!.Value
                    / observation.Nam.ProfileElapsedMilliseconds!.Value)
            .Where(double.IsFinite)
            .ToArray();
        int sampleCount = speedups.Length;
        double? mean = sampleCount == 0 ? null : speedups.Average();
        double? lower = null;
        double? upper = null;
        // UGG override: UGG1003, UGG7001
        // Why: A profile with fewer than two usable pairs reaches this test and gets no confidence interval, because one value has no spread. A spread needs at least two usable pairs.
        if (sampleCount >= 2 && mean.HasValue)
        {
            double deviation = StandardDeviation(speedups);
            double halfWidth = StudentT95Critical(sampleCount - 1)
                * deviation
                / Math.Sqrt(sampleCount);
            lower = mean.Value - halfWidth;
            upper = mean.Value + halfWidth;
        }

        double[] safeRates = observations
            .Where(
                static observation =>
                    IsCompleted(observation.Safe))
            .Select(
                static observation =>
                    MillisecondsPerGiB(observation.Safe))
            .ToArray();
        double[] namRates = observations
            .Where(
                static observation =>
                    IsCompleted(observation.Nam))
            .Select(
                static observation =>
                    MillisecondsPerGiB(observation.Nam))
            .ToArray();
        double? safeMeanRate = safeRates.Length == 0
            ? null
            : safeRates.Average();
        double? namMeanRate = namRates.Length == 0
            ? null
            : namRates.Average();
        double? safeP95 = Percentile(
            safeRates,
            0.95);
        double? safeP99 = Percentile(
            safeRates,
            0.99);
        double? namP95 = Percentile(
            namRates,
            0.95);
        double? namP99 = Percentile(
            namRates,
            0.99);
        // UGG override: UGG7001
        // Why: Profiles below twice the memory limit count as pressure qualified without the constrained-memory check.
        bool pressureQualified = percent < 200
            || observations.All(
                observation =>
                    IsConstrainedMemoryObservation(
                        observation.Safe,
                        options)
                    && IsConstrainedMemoryObservation(
                        observation.Nam,
                        options));
        bool deadlineGate = outcomeDecision.DeadlineGatePassed;
        bool correctnessGate = outcomeDecision.CorrectnessGatePassed
            && PressureSamplePolicy.HasBalancedOrder(observations);
        bool performanceGate;
        string interpretation;
        if (decisiveNam)
        {
            performanceGate = true;
            interpretation =
                "NAM completed every sample. SafeCSharp recorded a hard failure.";
            mean = null;
            lower = null;
            upper = null;
        }
        else if (!safeCompleted || !namCompleted || !parity)
        {
            performanceGate = false;
            interpretation =
                "The paired profile did not complete its sample series with exact parity.";
        }
        else
        {
            // UGG override: UGG7001
            // Why: Up to the memory limit itself the native side only has to be faster; above it a required speedup applies.
            if (percent <= 100)
            {
                // UGG override: UGG7001
                // Why: A speedup above one means the native side is faster, and both the mean and the lower confidence bound must show it.
                performanceGate = mean > 1.00 && lower > 1.00;
                interpretation =
                    "Both control implementations completed. NAM must exceed "
                    + "SafeCSharp with a positive confidence lower bound.";
            }
            else
            {
                double requiredSpeedup = RequiredSpeedup(percent);
                // UGG override: UGG7001
                // Why: The lower confidence bound must also exceed one, so that the mean speedup alone cannot pass the profile.
                bool confidenceGate =
                    percent == StressProfilePercent
                        ? PressureSamplePolicy.StressConfidencePassed(
                            sampleCount,
                            StressProfileSamples,
                            lower ?? double.NegativeInfinity)
                        : lower > 1.00;
                performanceGate = mean >= requiredSpeedup
                    && confidenceGate;
                interpretation = percent == StressProfilePercent
                    ? $"Both implementations completed the stress profile. "
                        + $"This profile requires {requiredSpeedup:F2}x "
                        + $"mean speedup from {StressProfileSamples} pairs "
                        + "and a positive confidence lower bound."
                    : $"Both implementations completed. This profile requires "
                        + $"{requiredSpeedup:F2}x mean speedup and a positive "
                        + "confidence lower bound.";
            }
        }

        bool gate = deadlineGate
            && correctnessGate
            && performanceGate;
        return new PressurePairedStatistics(
            sampleCount,
            mean,
            lower,
            upper,
            safeMeanRate,
            namMeanRate,
            safeP95,
            safeP99,
            namP95,
            namP99,
            pressureQualified,
            deadlineGate,
            correctnessGate,
            performanceGate,
            gate,
            interpretation);
    }

    // UGG override: UGG4003
    // Why: Both callers pass only observations filtered as completed, which requires a profile time above zero.
    private static double MillisecondsPerGiB(
        PressureImplementationObservation observation) =>
        observation.ProfileElapsedMilliseconds!.Value
        / (observation.RealizedCumulativeDemandBytes
            / (double)(1L << 30));

    // UGG override: UGG7001
    // Why: An observation counts as memory constrained only if it demanded at least twice the memory limit, among other conditions.
    private static bool IsConstrainedMemoryObservation(
        PressureImplementationObservation observation,
        Options options) =>
        observation.CgroupCapBytes == options.CgroupCapBytes
        && observation.Isolation.MemoryLimitBytes == options.CgroupCapBytes
        && observation.Isolation.MemorySwapLimitBytes == options.CgroupCapBytes
        && observation.Isolation.MemorySwappiness == 0
        && observation.RequestedCumulativeDemandBytes
            >= checked(options.CgroupCapBytes * 2);

    private static bool IsCompleted(
        PressureImplementationObservation observation) =>
        observation.Outcome == PressureProfileOutcome.Completed
        && observation.CorrectnessPassed
        && observation.ProfileElapsedMilliseconds is > 0;

    private static bool ExactParity(
        PressureProfileResult? safe,
        PressureProfileResult? nam)
    {
        if (safe is not { } left
            || nam is not { } right)
        {
            return false;
        }

        return CompletionParity(left, right)
            && left.ExecutionMode
                == PressureExecutionMode.Verification
            && right.ExecutionMode
                == PressureExecutionMode.Verification
            && left.ChunkEvidence.Count == left.CompletedChunks
            && right.ChunkEvidence.Count == right.CompletedChunks
            && left.ChunkEvidence.Count != 0
            && left.ChunkEvidence.SequenceEqual(
                right.ChunkEvidence)
            && left.CanonicalEvidenceHash.Length != 0
            && string.Equals(
                left.CanonicalEvidenceHash,
                right.CanonicalEvidenceHash,
                StringComparison.Ordinal)
            && left.ChunkEvidence.All(
                static chunk => chunk.ExactVerificationPassed)
            && right.ChunkEvidence.All(
                static chunk => chunk.ExactVerificationPassed);
    }

    private static bool StructuralParity(
        PressureProfileResult? safe,
        PressureProfileResult? nam)
    {
        if (safe is not { } left || nam is not { } right)
        {
            return false;
        }

        return CompletionParity(left, right)
            && left.ExecutionMode
                == PressureExecutionMode.Measurement
            && right.ExecutionMode
                == PressureExecutionMode.Measurement
            && left.CanonicalEvidenceHash.Length == 0
            && right.CanonicalEvidenceHash.Length == 0
            && left.ChunkEvidence.Count == 0
            && right.ChunkEvidence.Count == 0;
    }

    private static bool CompletionParity(
        PressureProfileResult left,
        PressureProfileResult right) =>
        left.CorrectnessPassed
            && right.CorrectnessPassed
            && left.ProfilePercent == right.ProfilePercent
            && left.RequestedCumulativeDemandBytes == right.RequestedCumulativeDemandBytes
            && left.RealizedCumulativeDemandBytes == right.RealizedCumulativeDemandBytes
            && left.DemandOvershootBytes == right.DemandOvershootBytes
            && left.SourceInputBytes == right.SourceInputBytes
            && left.CompletedLogicalBytes == right.CompletedLogicalBytes
            && left.CompletedChunks == right.CompletedChunks
            && left.LastCompletedStage == right.LastCompletedStage
            && left.LastCompletedChunkId == right.LastCompletedChunkId;

    // UGG override: UGG7001
    // Why: The required speedup is set at 200 percent demand and rises linearly from there up to 1000 percent. From 1000 percent demand upward the required speedup no longer rises. The required speedup at 200 percent demand is 1.75 times; higher demand asks for more. The highest required speedup is 2.00 times, asked at 1000 percent demand and above.
    private static double RequiredSpeedup(int percent) =>
        percent switch
        {
            200 => 1.75,
            >= 1000 => 2.00,
            _ => 1.75 + (percent - 200) / 800.0 * 0.25
        };

    private static double StandardDeviation(double[] values)
    {
        double mean = values.Average();
        double sum = values.Sum(value => (value - mean) * (value - mean));
        return Math.Sqrt(sum / (values.Length - 1));
    }

    private static double StudentT95Critical(int degreesOfFreedom) =>
        Supprocom.NativeAllocationManagement.Performance.StudentT.Critical95(degreesOfFreedom);

    private static double? Percentile(double[] values, double percentile)
    {
        if (values.Length == 0)
        {
            return null;
        }

        double[] sorted = [.. values.Order()];
        double position = (sorted.Length - 1) * percentile;
        int lower = (int)Math.Floor(position);
        int upper = (int)Math.Ceiling(position);
        if (lower == upper)
        {
            return sorted[lower];
        }

        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    private static List<PressureBinaryIdentity>
        CaptureBinaryIdentities(
            string repositoryRoot,
            string expectedCommit)
    {
        (string Component, string RelativePath)[] required =
        [
            (
                "Harness",
                "Harness/bin/Release/"
                    + "net10.0/VoxelChunkPipeline.Harness.dll"),
            (
                "SafeCSharp",
                "SafeCSharp/bin/Release/"
                    + "net10.0/linux-x64/publish/"
                    + "VoxelChunkPipeline.SafeCSharp.dll"),
            (
                "SafeSharedContract",
                "SafeCSharp/bin/Release/"
                    + "net10.0/linux-x64/publish/"
                    + "VoxelChunkPipeline.SharedContract.dll"),
            (
                "NAM",
                "NAM/bin/Release/"
                    + "net10.0/linux-x64/publish/"
                    + "VoxelChunkPipeline.NAM.dll"),
            (
                "NamSharedContract",
                "NAM/bin/Release/"
                    + "net10.0/linux-x64/publish/"
                    + "VoxelChunkPipeline.SharedContract.dll"),
            (
                "NativeAllocationManagement",
                "NAM/bin/Release/"
                    + "net10.0/linux-x64/publish/"
                    + "Supprocom.NativeAllocationManagement.dll")
        ];
        List<PressureBinaryIdentity> identities = new(required.Length);
        foreach ((string component, string relativePath) in required)
        {
            string path = Path.Combine(
                repositoryRoot,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new FileNotFoundException(
                    $"The required {component} binary does not exist.",
                    path);
            }

            FileVersionInfo version = FileVersionInfo.GetVersionInfo(path);
            string informationalVersion = version.ProductVersion
                ?? string.Empty;
            int separator = informationalVersion.LastIndexOf('+');
            string informationalCommit = separator >= 0
                ? informationalVersion[(separator + 1)..]
                : string.Empty;
            if (!string.Equals(
                    informationalCommit,
                    expectedCommit,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The {component} binary reports commit "
                    + $"'{informationalCommit}', but HEAD is "
                    + $"'{expectedCommit}'.");
            }

            using FileStream stream = File.OpenRead(path);
            identities.Add(new PressureBinaryIdentity(
                component,
                relativePath,
                Convert.ToHexString(SHA256.HashData(stream)),
                informationalVersion,
                informationalCommit));
        }

        PressureBinaryIdentity safeContract = identities.Single(
            static identity => string.Equals(identity.Component, "SafeSharedContract", StringComparison.Ordinal));
        PressureBinaryIdentity namContract = identities.Single(
            static identity => string.Equals(identity.Component, "NamSharedContract", StringComparison.Ordinal));
        if (!string.Equals(
                safeContract.Sha256,
                namContract.Sha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The Safe and NAM workers contain different SharedContract binaries.");
        }

        return identities;
    }

    private static async Task<CommandResult> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        bool requireSuccess = true)
    {
        ProcessStartInfo start = new(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using CancellationTokenSource cancellation = new(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"{fileName} {string.Join(' ', arguments)} exceeded {timeout}.",
                exception);
        }

        string standardOutput = await stdout.ConfigureAwait(false);
        string standardError = await stderr.ConfigureAwait(false);
        if (requireSuccess && process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"{fileName} exited {process.ExitCode}: {standardError}");
        }

        return new CommandResult(process.ExitCode, standardOutput, standardError);
    }

    private sealed class MatrixCheckpointWriter : IDisposable
    {
        private const int FormatVersion = 1;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly Lock _activityGate = new();
        private readonly Options _options;
        private readonly string _commit;
        private readonly string _imageId;
        private readonly IReadOnlyList<PressureBinaryIdentity>
            _binaryIdentities;
        private readonly DateTime _startedUtc;
        private long _sequence;

        internal MatrixCheckpointWriter(
            Options options,
            string commit,
            string imageId,
            IReadOnlyList<PressureBinaryIdentity> binaryIdentities,
            DateTime startedUtc)
        {
            _options = options;
            _commit = commit;
            _imageId = imageId;
            _binaryIdentities = binaryIdentities.ToArray();
            _startedUtc = startedUtc;
            string? activityDirectory =
                Path.GetDirectoryName(options.ActivityPath);
            if (!string.IsNullOrEmpty(activityDirectory))
            {
                Directory.CreateDirectory(activityDirectory);
            }

            SignalActivity();
        }

        internal void SignalActivity()
        {
            lock (_activityGate)
            {
                File.WriteAllText(
                    _options.ActivityPath,
                    DateTime.UtcNow.ToString(
                        "O",
                        CultureInfo.InvariantCulture),
                    Encoding.UTF8);
            }
        }

        internal async Task WriteCheckpointAsync(
            IReadOnlyList<PressureProfilePair> completedProfiles,
            PressureCurrentProfileCheckpoint? currentProfile,
            PressureCurrentPairCheckpoint? currentPair,
            IReadOnlyList<string> commands,
            IReadOnlyList<PressureWorkerLifecycle> workerLifecycles,
            IReadOnlyList<PressureWorkerCheckpoint> activeWorkers)
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                string[] commandSnapshot;
                lock (commands)
                {
                    commandSnapshot = commands.ToArray();
                }

                PressureWorkerLifecycle[] lifecycleSnapshot;
                lock (workerLifecycles)
                {
                    lifecycleSnapshot = workerLifecycles
                        .Where(
                            static lifecycle =>
                                lifecycle.DisposalCompleted
                                && lifecycle.ContainerAbsentAfterDisposal == true)
                        .ToArray();
                }

                PressureMatrixCheckpoint checkpoint = new(
                    FormatVersion,
                    checked(++_sequence),
                    _commit,
                    _imageId,
                    _binaryIdentities,
                    _options.ToSnapshot(),
                    completedProfiles.ToArray(),
                    currentProfile,
                    currentPair,
                    commandSnapshot,
                    lifecycleSnapshot,
                    activeWorkers.ToArray(),
                    _startedUtc,
                    DateTime.UtcNow);
                await AtomicPressureArtifactFile.WriteJsonAsync(
                    _options.OutputPath,
                    checkpoint,
                    CreateOutputOptions()).ConfigureAwait(false);
                SignalActivity();
            }
            finally
            {
                _writeGate.Release();
            }
        }

        internal async Task WriteFinalReportAsync<T>(T report)
        {
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await AtomicPressureArtifactFile.WriteJsonAsync(
                    _options.OutputPath,
                    report,
                    CreateOutputOptions()).ConfigureAwait(false);
                SignalActivity();
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private static JsonSerializerOptions CreateOutputOptions() =>
            new(VoxelJson.Options)
            {
                WriteIndented = true
            };

        public void Dispose()
        {
            _writeGate.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class DockerWorker : IAsyncDisposable
    {
        // UGG override: UGG7001
        // Why: Each new worker gets the same four warmup requests; changing the count would make results incomparable with earlier runs.
        internal const int WarmupPassCount = 4;
        private readonly Lock _sampleGate = new();
        private readonly List<RawHostSample> _samples = [];
        private readonly string _implementation;
        private readonly string _cpuSet;
        private readonly string _imageId;
        private readonly List<PressureWorkerLifecycle> _lifecycles;
        private readonly WindowsProcessLifetimeJob
            _processLifetime = new();
        private Process? _process;
        private Process? _statsProcess;
        private CancellationTokenSource? _statsCancellation;
        private Task? _statsReader;
        private Task<string>? _statsErrorReader;
        private Task<string>? _stderrReader;
        private long _requestOrdinal;
        private int _unreadableStatsLines;

        private DockerWorker(
            string implementation,
            string cpuSet,
            string imageId,
            List<PressureWorkerLifecycle> lifecycles)
        {
            _implementation = implementation;
            _cpuSet = cpuSet;
            _imageId = imageId;
            _lifecycles = lifecycles;
        }

        internal bool IsAlive => _process is { HasExited: false };

        internal string Implementation => _implementation;

        internal string ContainerName { get; private set; } = string.Empty;

        internal PressureRuntimeSnapshot StartupRuntime { get; private set; }

        internal PressureEffectiveIsolation Isolation { get; private set; }

        internal long CurrentRequestOrdinal => _requestOrdinal;

        internal PressureWorkerCheckpoint CaptureCheckpoint() =>
            new(
                _implementation,
                ContainerName,
                Isolation.ContainerId,
                Isolation.ContainerProcessId,
                Isolation.CgroupIdentity,
                StartupRuntime,
                Isolation,
                _requestOrdinal,
                IsAlive);

        internal static async Task<DockerWorker> StartAsync(
            Options options,
            string implementation,
            string cpuSet,
            string imageId,
            List<string> commands,
            List<PressureWorkerLifecycle> lifecycles,
            int? diagnosticWorkerCount = null)
        {
            DockerWorker worker = new(
                implementation,
                cpuSet,
                imageId,
                lifecycles);
            try
            {
                await worker.StartProcessAsync(
                    options,
                    commands,
                    diagnosticWorkerCount).ConfigureAwait(false);
                return worker;
            }
            catch
            {
                await worker.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal async Task WarmAsync(
            Options options,
            Action signalActivity)
        {
            int warmupPercent = WarmupProfilePercent;
            long warmupDemand = checked(
                options.CgroupCapBytes * warmupPercent / 100);
            PressureProfileRequest request = new(
                warmupPercent,
                options.CgroupCapBytes,
                warmupDemand,
                20_000,
                options.Seed,
                options.RetentionDepth,
                int.MaxValue,
                Warmup: true);
            for (int pass = 0; pass < WarmupPassCount; pass++)
            {
                PressureImplementationObservation observation =
                    await RunProfileCoreAsync(
                        request,
                        options,
                        PressureCommandKind.Warmup,
                        enforceDeadline: false,
                        collectTelemetry: false).ConfigureAwait(false);
                if (observation.Outcome
                        != PressureProfileOutcome.Completed
                    || !observation.CorrectnessPassed)
                {
                    throw new InvalidOperationException(
                        $"{_implementation} warmup failed as "
                        + $"{observation.Outcome}: "
                        + observation.ExceptionMessage);
                }

                signalActivity();
            }
        }

        internal Task<PressureImplementationObservation> RunProfileAsync(
            PressureProfileRequest request,
            Options options) =>
            RunProfileCoreAsync(
                request,
                options,
                PressureCommandKind.RunProfile,
                enforceDeadline: true,
                collectTelemetry: true);

        internal Task<PressureImplementationObservation>
            PrepareMeasurementAsync(
                PressureProfileRequest request,
                Options options) =>
                RunProfileCoreAsync(
                    request,
                    options,
                    PressureCommandKind.RunProfile,
                    enforceDeadline: false,
                    collectTelemetry: true);

        internal Task<PressureImplementationObservation> VerifyProfileAsync(
            PressureProfileRequest request,
            Options options) =>
            RunProfileCoreAsync(
                request,
                options,
                PressureCommandKind.VerifyProfile,
                enforceDeadline: false,
                collectTelemetry: true);

        internal Task<PressureImplementationObservation>
            RunDiagnosticRequestAsync(
                PressureProfileRequest request,
                Options options,
                PressureCommandKind commandKind,
                bool enforceDeadline) =>
                RunProfileCoreAsync(
                    request,
                    options,
                    commandKind,
                    enforceDeadline,
                    collectTelemetry: true);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1308", Justification = "The implementation name is a controlled Docker container-name component, which must be lowercase.")]
        private async Task StartProcessAsync(
            Options options,
            List<string> commands,
            int? diagnosticWorkerCount)
        {
            _requestOrdinal = 0;
            ContainerName =
                $"nam-voxel-{_implementation.ToLowerInvariant()}-{Guid.NewGuid():N}";
            string assembly = string.Equals(_implementation, "NAM", StringComparison.Ordinal) ? "/workspace/NAM/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.NAM.dll"
                : "/workspace/SafeCSharp/bin/Release/net10.0/linux-x64/publish/VoxelChunkPipeline.SafeCSharp.dll";
            List<string> arguments =
            [
                "run",
                "--rm",
                "-i",
                "--name",
                ContainerName,
                "--memory",
                options.CgroupCapBytes.ToString(CultureInfo.InvariantCulture),
                "--memory-swap",
                options.CgroupCapBytes.ToString(CultureInfo.InvariantCulture),
                "--memory-swappiness",
                "0",
                "--cpuset-cpus",
                _cpuSet,
                "--pids-limit",
                options.PidsLimit.ToString(CultureInfo.InvariantCulture),
                "--env",
                "DOTNET_gcServer=1",
                "--env",
                "DOTNET_GCHeapCount=4",
                "--env",
                $"DOTNET_GCHeapHardLimitPercent={options.GcHeapHardLimitPercent:X}",
                "--env",
                "DOTNET_TieredCompilation=0",
                "--env",
                "DOTNET_TieredPGO=0",
            ];
            if (diagnosticWorkerCount is { } workerCount)
            {
                if (!string.Equals(_implementation, "NAM", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Only the NAM diagnostic can select a worker count.");
                }

                arguments.Add("--env");
                arguments.Add(
                    $"NAM_DIAGNOSTIC_WORKER_COUNT={workerCount}");
            }

            arguments.AddRange(
            [
                "--volume",
                $"{options.RepositoryRoot}:/workspace:ro",
                "--workdir",
                "/workspace",
                options.Image,
                assembly,
                "--server"
            ]);
            lock (commands)
            {
                commands.Add($"docker {string.Join(' ', arguments)}");
            }
            ProcessStartInfo start = new("docker")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (ref readonly string argument in CollectionsMarshal.AsSpan(arguments))
            {
                start.ArgumentList.Add(argument);
            }

            _process = Process.Start(start)
                ?? throw new InvalidOperationException($"Could not start {_implementation}.");
            _processLifetime.Assign(_process);
            _stderrReader = _process.StandardError.ReadToEndAsync();
            // UGG override: UGG7001
            // Why: A worker that sends no startup message within twenty seconds fails the start with a TimeoutException.
            PressureEnvelope startup = await ReadEnvelopeAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (startup.Kind != PressureEnvelopeKind.Ready || startup.Runtime is not { } runtime)
            {
                throw new InvalidDataException(
                    $"{_implementation} did not send its startup envelope.");
            }

            StartupRuntime = runtime;
            StartStats();
            Isolation = await ReadIsolationAsync(options).ConfigureAwait(false);
        }

        private async Task<PressureImplementationObservation> RunProfileCoreAsync(
            PressureProfileRequest request,
            Options options,
            PressureCommandKind commandKind,
            bool enforceDeadline,
            bool collectTelemetry)
        {
            collectTelemetry =
                collectTelemetry
                || request.Diagnostic is not null;
            long commandOrdinal = checked(++_requestOrdinal);
            request = request with
            {
                RequestOrdinal = commandOrdinal
            };
            string requestId =
                $"{_implementation}-{request.ProfilePercent}-{commandOrdinal}-{Guid.NewGuid():N}";
            PressureCommand command = new(
                requestId,
                commandKind,
                request,
                commandOrdinal);
            string beginProcessing = JsonSerializer.Serialize(
                new PressureCommand(
                    requestId,
                    PressureCommandKind.BeginProcessing,
                    CommandOrdinal: commandOrdinal),
                VoxelJson.Options);
            CgroupMemorySnapshot initialCgroup = collectTelemetry
                ? await ReadCgroupAsync().ConfigureAwait(false)
                : default;
            PressureExternalProcessSnapshot externalBefore =
                request.Diagnostic is not null
                    ? await ReadExternalProcessSnapshotAsync(
                        initialCgroup).ConfigureAwait(false)
                    : default;
            long sentTick = Stopwatch.GetTimestamp();
            // UGG override: UGG4003
            // Why: A worker is returned only after its process starts, and only disposal clears the field, after the worker's requests have ended.
            await _process!.StandardInput.WriteLineAsync(
                JsonSerializer.Serialize(command, VoxelJson.Options)).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);

            long? startTick = null;
            long? completionTick = null;
            long resultTick = 0;
            PressureProfileResult? childResult = null;
            PressureProgress? lastProgress = null;
            List<(PressureProgress Progress, long Tick)> progress = [];
            PressureProfileOutcome outcome = PressureProfileOutcome.HarnessFailure;
            string? exceptionType = null;
            string? exceptionMessage = null;
            CgroupMemorySnapshot? terminalCgroup = null;
            IReadOnlyList<PressureHostSample>? preservedSamples = null;
            long? forcedObservationEnd = null;
            while (true)
            {
                TimeSpan timeout;
                if (completionTick.HasValue)
                {
                    // UGG override: UGG7001
                    // Why: After processing has completed, each read waits at most five seconds; a result that does not arrive is recorded as a harness failure.
                    timeout = TimeSpan.FromSeconds(5);
                }
                else if (startTick.HasValue && enforceDeadline)
                {
                    TimeSpan elapsed = Stopwatch.GetElapsedTime(startTick.Value);
                    timeout = TimeSpan.FromMilliseconds(request.DeadlineMilliseconds) - elapsed;
                    if (timeout <= TimeSpan.Zero)
                    {
                        outcome = PressureProfileOutcome.DeadlineExceeded;
                        exceptionType = typeof(TimeoutException).FullName;
                        exceptionMessage = "The external six-second processing deadline expired.";
                        break;
                    }
                }
                else
                {
                    // UGG override: UGG7001
                    // Why: Outside the timed section each read waits up to sixty seconds; a worker that stays silent is recorded as a harness failure.
                    timeout = TimeSpan.FromSeconds(
                        NonMeasuredOperationTimeoutSeconds);
                }

                PressureEnvelope envelope;
                // UGG override: UGG3106
                // Why: The timeout is not lost: it is recorded as a deadline or harness failure, with a message that says which wait expired. A worker whose output ends is recorded as out of memory if its cgroup counted an OOM kill, and as a crash otherwise.
                try
                {
                    envelope = await ReadEnvelopeAsync(timeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    outcome = completionTick.HasValue
                        ? PressureProfileOutcome.HarnessFailure
                        : startTick.HasValue && enforceDeadline
                            ? PressureProfileOutcome.DeadlineExceeded
                            : PressureProfileOutcome.HarnessFailure;
                    exceptionType = typeof(TimeoutException).FullName;
                    exceptionMessage = completionTick.HasValue
                        ? "The worker completed processing but did not transfer its result."
                        : startTick.HasValue && enforceDeadline
                            ? "The external six-second processing deadline expired."
                            : startTick.HasValue
                                ? "The non-measured worker operation exceeded its hard timeout."
                            : "The worker did not enter its processing boundary.";
                    break;
                }
                catch (EndOfStreamException exception)
                {
                    CgroupMemorySnapshot endedCgroup = await ReadCgroupAsync().ConfigureAwait(false);
                    terminalCgroup = endedCgroup;
                    outcome = endedCgroup.OomKillEvents > 0
                        ? PressureProfileOutcome.OutOfMemory
                        : PressureProfileOutcome.Crash;
                    exceptionType = exception.GetType().FullName;
                    exceptionMessage = exception.Message;
                    break;
                }

                if (!string.Equals(envelope.RequestId, requestId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (envelope.Kind == PressureEnvelopeKind.Progress
                    && envelope.Progress is { } current)
                {
                    long tick = Stopwatch.GetTimestamp();
                    lastProgress = current;
                    if (current.Kind == PressureProgressKind.ProcessingReady)
                    {
                        startTick = tick;
                        // UGG override: UGG4003
                        // Why: A worker is returned only after its process starts, and only disposal clears the field, after the worker's requests have ended.
                        await _process!.StandardInput.WriteLineAsync(
                            beginProcessing).ConfigureAwait(false);
                        await _process.StandardInput.FlushAsync().ConfigureAwait(false);
                    }
                    else if (startTick.HasValue)
                    {
                        progress.Add((current, tick));
                        if (current.Kind == PressureProgressKind.ProcessingCompleted)
                        {
                            completionTick = tick;
                        }
                    }

                    continue;
                }

                if (envelope.Kind == PressureEnvelopeKind.Result
                    && envelope.Result is { } result)
                {
                    resultTick = Stopwatch.GetTimestamp();
                    childResult = result;
                    outcome = result.Outcome;
                    exceptionType = result.ExceptionType;
                    exceptionMessage = result.ExceptionMessage;
                    break;
                }

                if (envelope.Kind == PressureEnvelopeKind.Failure)
                {
                    resultTick = Stopwatch.GetTimestamp();
                    outcome = PressureProfileOutcome.HarnessFailure;
                    exceptionType = envelope.ErrorType;
                    exceptionMessage = envelope.ErrorMessage;
                    break;
                }
            }

            if (outcome == PressureProfileOutcome.DeadlineExceeded)
            {
                completionTick = null;
                forcedObservationEnd = Stopwatch.GetTimestamp();
                if (collectTelemetry)
                {
                    terminalCgroup ??= await ReadCgroupAsync().ConfigureAwait(false);
                    preservedSamples = SelectSamples(
                        startTick ?? sentTick,
                        forcedObservationEnd.Value);
                }
                await KillAsync().ConfigureAwait(false);
            }
            else if (outcome == PressureProfileOutcome.HarnessFailure
                && completionTick.HasValue
                && childResult is null)
            {
                forcedObservationEnd = completionTick.Value;
                if (collectTelemetry)
                {
                    terminalCgroup ??= await ReadCgroupAsync().ConfigureAwait(false);
                    preservedSamples = SelectSamples(
                        startTick ?? sentTick,
                        forcedObservationEnd.Value);
                }
                await KillAsync().ConfigureAwait(false);
            }

            long observationEnd = completionTick
                ?? forcedObservationEnd
                ?? Stopwatch.GetTimestamp();
            double? elapsedMilliseconds = startTick.HasValue && completionTick.HasValue
                ? Stopwatch.GetElapsedTime(startTick.Value, completionTick.Value).TotalMilliseconds
                : null;
            // UGG override: UGG3103
            // Why: A run without both a start and a completion has no elapsed time; the comparison is then false and the earlier outcome stays.
            if (elapsedMilliseconds > request.DeadlineMilliseconds && enforceDeadline)
            {
                outcome = PressureProfileOutcome.DeadlineExceeded;
                exceptionType = typeof(TimeoutException).FullName;
                exceptionMessage = "Processing completed after the external six-second deadline.";
            }

            CgroupMemorySnapshot finalCgroup = collectTelemetry
                ? terminalCgroup ?? await ReadCgroupAsync().ConfigureAwait(false)
                : default;
            PressureExternalProcessSnapshot externalAfter =
                request.Diagnostic is not null
                    ? await ReadExternalProcessSnapshotAsync(
                        finalCgroup).ConfigureAwait(false)
                    : default;
            IReadOnlyList<PressureHostSample> samples = collectTelemetry
                ? preservedSamples
                    ?? SelectSamples(
                        startTick ?? sentTick,
                        observationEnd)
                : [];
            PressureExternalSummary external = PressureExternalSummary.Capture(
                initialCgroup, finalCgroup, samples, elapsedMilliseconds);
            PressureFailureAttribution attribution = outcome == PressureProfileOutcome.Completed
                ? PressureFailureAttribution.None
                : outcome == PressureProfileOutcome.HarnessFailure
                    ? PressureFailureAttribution.HarnessInfrastructure
                    : string.Equals(_implementation, "NAM", StringComparison.Ordinal) ? PressureFailureAttribution.NAM
                        : PressureFailureAttribution.SafeCSharp;
            int completedChunks = childResult?.CompletedChunks
                ?? lastProgress?.CompletedChunks
                ?? 0;
            long completedBytes = childResult?.CompletedLogicalBytes
                ?? lastProgress?.CompletedLogicalBytes
                ?? 0;
            VoxelPipelineStage stage = childResult?.LastCompletedStage
                ?? lastProgress?.LastCompletedStage
                ?? VoxelPipelineStage.None;
            // UGG override: UGG7001
            // Why: Minus one records that neither a result nor a progress report named a completed chunk; chunk numbers start at zero.
            int lastChunk = childResult?.LastCompletedChunkId
                ?? lastProgress?.LastCompletedChunkId
                ?? -1;
            long? managedSinceStart = childResult is { } completed
                ? ExternalObservation.Delta(StartupRuntime.TotalAllocatedBytes, completed.After.TotalAllocatedBytes) : null;
            int? gen2SinceStart = childResult is { } completedForGc
                ? (int?)ExternalObservation.Delta(StartupRuntime.Gen2Collections, completedForGc.After.Gen2Collections) : null;
            double? cpuSinceStart = childResult is { } completedForCpu
                && completedForCpu.After.ProcessCpuMilliseconds >= StartupRuntime.ProcessCpuMilliseconds
                ? completedForCpu.After.ProcessCpuMilliseconds - StartupRuntime.ProcessCpuMilliseconds : null;
            IReadOnlyList<PressureHostProgress> hostProgress = startTick.HasValue
                ? progress.Select(item => new PressureHostProgress(
                    item.Progress,
                    Stopwatch.GetElapsedTime(startTick.Value, item.Tick).TotalMilliseconds))
                    .ToArray()
                : [];
            return new PressureImplementationObservation(
                _implementation,
                request.ProfilePercent,
                outcome,
                attribution,
                request.CgroupCapBytes,
                request.RequestedCumulativeDemandBytes,
                childResult?.RealizedCumulativeDemandBytes ?? completedBytes,
                request.DeadlineMilliseconds,
                elapsedMilliseconds,
                startTick.HasValue
                    ? Stopwatch.GetElapsedTime(startTick.Value, observationEnd).TotalMilliseconds
                    : Stopwatch.GetElapsedTime(sentTick, observationEnd).TotalMilliseconds,
                startTick.HasValue
                    ? Stopwatch.GetElapsedTime(sentTick, startTick.Value).TotalMilliseconds
                    : Stopwatch.GetElapsedTime(sentTick, observationEnd).TotalMilliseconds,
                completionTick.HasValue && resultTick != 0
                    ? Stopwatch.GetElapsedTime(completionTick.Value, resultTick).TotalMilliseconds
                    : 0,
                completedChunks,
                completedBytes,
                stage,
                lastChunk,
                childResult?.CorrectnessPassed == true
                    && outcome == PressureProfileOutcome.Completed,
                _process is { HasExited: true } ? _process.ExitCode : null,
                exceptionType,
                exceptionMessage,
                childResult,
                managedSinceStart,
                gen2SinceStart,
                cpuSinceStart,
                hostProgress,
                samples,
                initialCgroup,
                finalCgroup,
                false,
                external.ObservedPeakBytes,
                external.CpuPercentMean,
                external.CpuPercentPeak,
                Isolation,
                external.EffectiveCpuCores,
                external.PageFaultsDelta,
                external.MajorPageFaultsDelta,
                externalBefore,
                externalAfter,
                external.CpuSampleCount,
                external.NewKernelHighWater);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD003", Justification = "The stderr reader task is started by this DockerWorker when its child process starts.")]
        private async Task<PressureEnvelope> ReadEnvelopeAsync(TimeSpan timeout)
        {
            using CancellationTokenSource cancellation = new(timeout);
            string? line;
            try
            {
                // UGG override: UGG4003
                // Why: The process is assigned before the first read, and only disposal clears it, after the worker's requests have ended.
                line = await _process!.StandardOutput.ReadLineAsync(cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception)
            {
                throw new TimeoutException(
                    $"{_implementation} did not produce a protocol envelope within {timeout}.",
                    exception);
            }

            if (line is null)
            {
                string stderr = _stderrReader is null ? string.Empty : await _stderrReader.ConfigureAwait(false);
                throw new EndOfStreamException(
                    $"{_implementation} ended its protocol stream. {stderr}");
            }

            return JsonSerializer.Deserialize<PressureEnvelope>(line, VoxelJson.Options);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Optional telemetry startup must not mask a running worker's primary result.")]
        private void StartStats()
        {
            try
            {
                ProcessStartInfo start = new("docker")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                start.ArgumentList.Add("stats");
                start.ArgumentList.Add("--format");
                start.ArgumentList.Add("{{json .}}");
                start.ArgumentList.Add(ContainerName);
                _statsProcess = Process.Start(start);
                if (_statsProcess is null)
                {
                    return;
                }

                _processLifetime.Assign(_statsProcess);
                _statsCancellation = new CancellationTokenSource();
                CancellationToken cancellation = _statsCancellation.Token;
                _statsErrorReader = _statsProcess.StandardError.ReadToEndAsync();
                _statsReader = Task.Run(async () =>
                {
                    // UGG override: UGG3106
                    // Why: Stopping the statistics reader cancels its pending read, so this cancellation is the normal way for the reader to end. Host statistics are optional: a failed read or an unparsable line ends the sampling without failing the run.
                    try
                    {
                        while (true)
                        {
                            string? line = await _statsProcess.StandardOutput
                                .ReadLineAsync(cancellation).ConfigureAwait(false);
                            if (line is null)
                            {
                                return;
                            }

                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                RecordStatsLine(line);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch
                    {
                    }
                });
            }
            catch
            {
                StopStatsAfterStartFailure();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Best-effort telemetry cleanup preserves the startup failure.")]
        private void StopStatsAfterStartFailure()
        {
            Process? process = _statsProcess;
            _statsProcess = null;
            if (process is null)
            {
                return;
            }

            // UGG override: UGG3106
            // Why: Statistics are optional, and a failure while cleaning up their process must not fail the worker start.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    // UGG override: UGG7001
                    // Why: After killing the statistics process this waits up to three seconds for it to exit, then disposes it either way.
                    process.WaitForExit(3_000);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        private void RecordStatsLine(string line)
        {
            // docker stats puts terminal control sequences around the lines it streams.
            line = Regex.Replace(line, "\u001b\\[[0-?]*[ -/]*[@-~]", string.Empty, RegexOptions.NonBacktracking);
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            using JsonDocument? document = ParseStatsLine(line);
            // UGG override: UGG4002
            // Why: Non-object JSON lines are counted as unreadable stats lines and skipped.
            if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
            {
                Interlocked.Increment(ref _unreadableStatsLines);
                return;
            }

            // UGG override: UGG4002
            // Why: The root element is a typed property of the parsed line, so nothing is cast; fields are read from it by name.
            JsonElement root = document.RootElement;
            long tick = Stopwatch.GetTimestamp();
            DateTime utc = DateTime.UtcNow;
            (long? memory, long? limit) = ExternalObservation.ParseUsage(GetText("MemUsage"));
            double? cpu = ExternalObservation.ParsePercent(GetText("CPUPerc"));
            int? pids = ExternalObservation.ParseCount(GetText("PIDs"));
            (long? networkInput, long? networkOutput) = ExternalObservation.ParseUsage(GetText("NetIO"));
            (long? blockRead, long? blockWrite) = ExternalObservation.ParseUsage(GetText("BlockIO"));
            lock (_sampleGate)
            {
                _samples.Add(new RawHostSample(
                    tick,
                    utc,
                    memory,
                    limit,
                    cpu,
                    pids,
                    networkInput,
                    networkOutput,
                    blockRead,
                    blockWrite));
            }

            // UGG override: UGG4002
            // Why: Only a JSON string is read as text, since GetString throws on numbers and objects; other kinds are recorded as absent. A name that the statistics line does not hold gives no text, and that field is recorded as absent. The kind test before this makes the value a string or gives null, which records the field as absent.
            string? GetText(string name) => root.TryGetProperty(name, out JsonElement value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        private static JsonDocument? ParseStatsLine(string line)
        {
            try
            {
                return JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private PressureHostSample[] SelectSamples(long startTick, long endTick)
        {
            lock (_sampleGate)
            {
                return _samples
                    .Where(sample => sample.Tick >= startTick && sample.Tick <= endTick)
                    .Select(sample => new PressureHostSample(
                        sample.Utc,
                        Stopwatch.GetElapsedTime(startTick, sample.Tick).TotalMilliseconds,
                        sample.MemoryBytes,
                        sample.MemoryLimitBytes,
                        sample.CpuPercent,
                        sample.Pids,
                        sample.NetworkInputBytes,
                        sample.NetworkOutputBytes,
                        sample.BlockReadBytes,
                        sample.BlockWriteBytes))
                    .ToArray();
            }
        }

        private async Task<PressureEffectiveIsolation> ReadIsolationAsync(Options options)
        {
            // UGG override: UGG7001
            // Why: Reading back the container's settings must not hang: after ten seconds docker is killed and a TimeoutException is thrown.
            CommandResult inspect = await RunCommandAsync(
                "docker",
                ["inspect", "--format", "{{json .HostConfig}}", ContainerName],
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            // UGG override: UGG7001
            // Why: Reading the container's identifier and process id must not hang: after ten seconds docker is killed and a TimeoutException is thrown.
            CommandResult identity = await RunCommandAsync(
                "docker",
                [
                    "inspect",
                    "--format",
                    "{{.Id}}|{{.State.Pid}}",
                    ContainerName
                ],
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            // UGG override: UGG7001
            // Why: Reading the effective cgroup limits inside the container must not hang: after ten seconds docker is killed and a TimeoutException is thrown.
            CommandResult effective = await RunCommandAsync(
                "docker",
                [
                    "exec",
                    ContainerName,
                    "sh",
                    "-c",
                    "cat /sys/fs/cgroup/cpuset.cpus.effective; cat /sys/fs/cgroup/cpu.max; cat /sys/fs/cgroup/memory.max; cat /sys/fs/cgroup/memory.swap.max"
                ],
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            // UGG override: UGG7001
            // Why: Reading the container's cgroup identity must not hang: after ten seconds docker is killed and a TimeoutException is thrown.
            CommandResult cgroupIdentity = await RunCommandAsync(
                "docker",
                [
                    "exec",
                    ContainerName,
                    "sh",
                    "-c",
                    "cat /proc/1/cgroup; readlink /proc/1/ns/cgroup"
                ],
                TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            string[] lines = effective.StandardOutput
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            string[] identityParts = identity.StandardOutput
                .Trim()
                .Split('|', StringSplitOptions.TrimEntries);
            string containerId =
                identityParts.ElementAtOrDefault(0)
                ?? string.Empty;
            _ = int.TryParse(
                identityParts.ElementAtOrDefault(1),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int containerProcessId);
            string effectiveCgroupIdentity = string.Join(
                ';',
                cgroupIdentity.StandardOutput.Split(
                    ['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries
                        | StringSplitOptions.TrimEntries));
            Dictionary<string, string> inspectValues = new(StringComparer.Ordinal)
            {
                ["hostConfig"] = inspect.StandardOutput.Trim(),
                ["effectiveMemoryMax"] = lines.ElementAtOrDefault(2) ?? string.Empty,
                ["effectiveMemorySwapMax"] = lines.ElementAtOrDefault(3) ?? string.Empty,
                ["containerId"] = containerId,
                ["containerProcessId"] = containerProcessId.ToString(
                    CultureInfo.InvariantCulture),
                ["cgroupIdentity"] = effectiveCgroupIdentity
            };
            return new PressureEffectiveIsolation(
                ContainerName,
                _imageId,
                options.CgroupCapBytes,
                options.CgroupCapBytes,
                0,
                _cpuSet,
                lines.ElementAtOrDefault(0) ?? string.Empty,
                lines.ElementAtOrDefault(1) ?? string.Empty,
                options.PidsLimit,
                StartupRuntime.ProcessorCount,
                StartupRuntime.GcConfiguration,
                inspectValues,
                containerId,
                containerProcessId,
                effectiveCgroupIdentity,
                StartupRuntime);
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Optional OS sampling reports unavailable on command or transport failure.")]
        private async Task<CgroupMemorySnapshot> ReadCgroupAsync()
        {
            if (!IsAlive)
            {
                return default;
            }

            try
            {
                // UGG override: UGG7001
                // Why: Cgroup sampling is optional: a docker command still running after three seconds is killed, and the reading is left empty.
                CommandResult result = await RunCommandAsync(
                    "docker",
                    ["exec", ContainerName, "sh", "-c", """
                    root=/sys/fs/cgroup
                    if [ -e "$root/cgroup.controllers" ] || [ -e "$root/memory.max" ]; then
                        files='memory.max memory.current memory.peak memory.events memory.stat memory.swap.current memory.swap.peak cpu.stat'
                    else
                        if [ -d "$root/memory" ]; then root="$root/memory"; fi
                        files='memory.limit_in_bytes memory.usage_in_bytes memory.max_usage_in_bytes memory.stat memory.failcnt memory.oom_control'
                    fi
                    printf '[source]\n%s\n' "$root"
                    for file in $files; do
                        if content=$(cat "$root/$file" 2>/dev/null); then
                            printf '[%s]\n%s\n' "$file" "$content"
                        fi
                    done
                    exit 0
                    """],
                    TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                IReadOnlyDictionary<string, string> files = ExternalObservation.ParseFileSections(result.ExitCode, result.StandardOutput);
                return CgroupMemorySnapshot.FromFiles(files) with { SourcePath = files.GetValueOrDefault("source")?.Trim() };
            }
            catch
            {
                return default;
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Optional process sampling reports unavailable on command or transport failure.")]
        private async Task<PressureExternalProcessSnapshot> ReadExternalProcessSnapshotAsync(CgroupMemorySnapshot cgroup)
        {
            DateTime utc = DateTime.UtcNow;
            if (!IsAlive)
            {
                return PressureExternalProcessSnapshot.FromCommand(utc, cgroup, -1, string.Empty);
            }

            try
            {
                // UGG override: UGG7001
                // Why: Process sampling is optional: a docker command still running after three seconds is killed, and the sample is marked as unread.
                CommandResult result = await RunCommandAsync(
                    "docker",
                    ["exec", ContainerName, "sh", "-c", """
                    if clock=$(getconf CLK_TCK 2>/dev/null); then printf 'clock_ticks %s\n' "$clock"; fi
                    if stat=$(cat /proc/1/stat 2>/dev/null); then
                        tail=${stat##*) }
                        set -- $tail
                        if [ "$#" -ge 13 ]; then
                            shift 11
                            printf 'user_ticks %s\nsystem_ticks %s\n' "$1" "$2"
                        fi
                    fi
                    awk '/^Threads:/{print "threads " $2} /^voluntary_ctxt_switches:/{print "voluntary " $2} /^nonvoluntary_ctxt_switches:/{print "nonvoluntary " $2} /^VmRSS:/{print "working_set_kib " $2}' /proc/1/status 2>/dev/null
                    exit 0
                    """],
                    TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                return PressureExternalProcessSnapshot.FromCommand(utc, cgroup, result.ExitCode, result.StandardOutput);
            }
            catch
            {
                return PressureExternalProcessSnapshot.FromCommand(utc, cgroup, -1, string.Empty);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Best-effort child cleanup must continue across Docker and process-kill failures.")]
        private async Task KillAsync()
        {
            if (string.IsNullOrEmpty(ContainerName))
            {
                return;
            }

            // UGG override: UGG3106
            // Why: A failed or timed-out docker kill is ignored, so that the worker's process tree is still killed below.
            try
            {
                // UGG override: UGG7001
                // Why: A docker kill still running after three seconds is itself killed, so that cleanup goes on to the worker process.
                await RunCommandAsync(
                    "docker",
                    ["kill", ContainerName],
                    TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
            }

            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Shutdown captures independent child cleanup failures without masking later cleanup steps.")]
        private async Task StopAsync()
        {
            await StopStatsAsync().ConfigureAwait(false);
            if (_process is null)
            {
                return;
            }

            string stoppedContainerName = ContainerName;
            PressureEffectiveIsolation stoppedIsolation = Isolation;
            PressureRuntimeSnapshot stoppedRuntime = StartupRuntime;
            long stoppedRequestCount = _requestOrdinal;
            if (!_process.HasExited)
            {
                try
                {
                    PressureCommand shutdown = new(
                        $"shutdown-{Guid.NewGuid():N}",
                        PressureCommandKind.Shutdown);
                    await _process.StandardInput.WriteLineAsync(
                        JsonSerializer.Serialize(shutdown, VoxelJson.Options)).ConfigureAwait(false);
                    await _process.StandardInput.FlushAsync().ConfigureAwait(false);
                    // UGG override: UGG7001
                    // Why: A worker that has not exited three seconds after the shutdown command is killed with its container.
                    using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
                    await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                    await KillAsync().ConfigureAwait(false);
                }
            }

            if (!_process.HasExited)
            {
                // UGG override: UGG3106
                // Why: A wait that times out is not lost: the next statement records whether the process has exited.
                try
                {
                    // UGG override: UGG7001
                    // Why: Allows three more seconds for the worker to exit; whether it did is then recorded in its lifecycle entry.
                    using CancellationTokenSource timeout =
                        new(TimeSpan.FromSeconds(3));
                    await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            bool processStopped = _process.HasExited;
            _process?.Dispose();
            _process = null;
            bool? containerAbsent = await WaitForContainerAbsenceAsync(
                stoppedContainerName).ConfigureAwait(false);
            PressureWorkerLifecycle lifecycle = new(
                _implementation,
                stoppedContainerName,
                stoppedIsolation.ContainerId,
                stoppedIsolation.ContainerProcessId,
                stoppedIsolation.CgroupIdentity,
                stoppedRuntime,
                stoppedRequestCount == 0 ? 0 : 1,
                stoppedRequestCount,
                checked((int)stoppedRequestCount),
                processStopped,
                containerAbsent,
                DateTime.UtcNow,
                Volatile.Read(ref _unreadableStatsLines));
            lock (_lifecycles)
            {
                _lifecycles.Add(lifecycle);
            }

            lock (_sampleGate)
            {
                _samples.Clear();
            }
        }

        private static async Task<bool?> WaitForContainerAbsenceAsync(
            string containerName)
        {
            int? listed = null;
            // UGG override: UGG7001
            // Why: Up to twenty looks give a removed container time to disappear; after that it is recorded as still present.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                // UGG override: UGG7001
                // Why: Listing the container for absence verification must not hang: after three seconds docker is killed and a TimeoutException goes to the caller.
                listed = await CountContainersAsync(
                    $"^/{containerName}$",
                    TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                if (listed == 0)
                {
                    return true;
                }

                // UGG override: UGG7001
                // Why: A short pause between two looks at the container; the twenty attempts limit how long the looking goes on.
                await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            }

            return listed is null ? null : false;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Optional telemetry shutdown continues after independent process, reader, and cancellation failures.")]
        private async Task StopStatsAsync()
        {
            if (_statsCancellation is { } cancellation)
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
            }
            if (_statsProcess is { HasExited: false })
            {
                // UGG override: UGG3106
                // Why: A failure to kill the statistics process is ignored, so that the rest of the shutdown still runs.
                try
                {
                    _statsProcess.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }

            if (_statsProcess is not null)
            {
                // UGG override: UGG3106
                // Why: Statistics are optional, so a statistics process that has not exited in time does not fail the shutdown.
                try
                {
                    // UGG override: UGG7001
                    // Why: Waits at most three seconds for the killed statistics process to exit, then carries on with disposal.
                    using CancellationTokenSource timeout =
                        new(TimeSpan.FromSeconds(3));
                    await _statsProcess.WaitForExitAsync(
                        timeout.Token).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (_statsReader is not null)
            {
                // UGG override: UGG3106
                // Why: A statistics reader that failed or has not finished after 250 milliseconds must not fail the shutdown.
                try
                {
                    await _statsReader.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            if (_statsErrorReader is not null)
            {
                // UGG override: UGG3106
                // Why: A statistics error reader that failed or has not finished after 250 milliseconds must not fail the shutdown.
                try
                {
                    await _statsErrorReader.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            _statsCancellation?.Dispose();
            _statsCancellation = null;
            _statsReader = null;
            _statsErrorReader = null;
            _statsProcess?.Dispose();
            _statsProcess = null;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                _processLifetime.Dispose();
            }
        }
    }

    private sealed record Options(
        string RepositoryRoot,
        string Image,
        string OutputPath,
        string ActivityPath,
        string SafeCpuSet,
        string NamCpuSet,
        long CgroupCapBytes,
        double DeadlineMilliseconds,
        int RetentionDepth,
        int ProgressEveryChunks,
        int Seed,
        int PidsLimit,
        int GcHeapHardLimitPercent,
        int SamplesPerProfile,
        IReadOnlyList<int> ProfilePercents,
        int InactivityTimeoutSeconds,
        long AbsoluteFailSafeTimeoutSeconds,
        bool Enforce)
    {
        internal static Options Parse(string[] args)
        {
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            bool enforce = false;
            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                if (argument is
                    "--pressure-matrix"
                    or "--sustained-diagnostic")
                {
                    continue;
                }

                if (string.Equals(argument, "--enforce", StringComparison.Ordinal))
                {
                    enforce = true;
                    continue;
                }

                if (!argument.StartsWith("--", StringComparison.Ordinal)
                    || index + 1 >= args.Length)
                {
                    throw new ArgumentException($"Invalid pressure harness argument '{argument}'.", nameof(args));
                }

                values[argument] = args[++index];
            }

            string repository = Required(values, "--repo");
            string image = Required(values, "--image");
            string output = Required(values, "--output");
            string activity = values.GetValueOrDefault(
                "--activity",
                output + ".activity");
            return new Options(
                Path.GetFullPath(repository),
                image,
                Path.GetFullPath(output),
                Path.GetFullPath(activity),
                values.GetValueOrDefault("--safe-cpuset", "0-3"),
                values.GetValueOrDefault("--nam-cpuset", "4-7"),
                ParseLong(values.GetValueOrDefault("--cap-bytes", "268435456")),
                ParseDouble(values.GetValueOrDefault("--deadline-ms", "6000")),
                ParseInt(values.GetValueOrDefault(
                    "--retention",
                    PressureWorkContract.DefaultRetentionDepth.ToString(
                        CultureInfo.InvariantCulture))),
                ParseInt(values.GetValueOrDefault(
                    "--progress-every",
                    PressureWorkContract.DefaultProgressEveryChunks.ToString(
                        CultureInfo.InvariantCulture))),
                ParseInt(values.GetValueOrDefault("--seed", "17")),
                ParseInt(values.GetValueOrDefault("--pids-limit", "128")),
                ParseInt(values.GetValueOrDefault("--gc-hard-limit-percent", "90")),
                ParseEvenPositiveInt(
                    values.GetValueOrDefault(
                        "--samples-per-profile",
                        "6"),
                    "--samples-per-profile"),
                ParseProfiles(values.GetValueOrDefault(
                    "--profiles",
                    string.Join(',', PressureMatrixHarness.ProfilePercents))),
                ParseInt(values.GetValueOrDefault(
                    "--inactivity-timeout-seconds",
                    "120")),
                ParseLong(values.GetValueOrDefault(
                    "--absolute-fail-safe-timeout-seconds",
                    "0")),
                enforce);
        }

        internal PressureMatrixOptionsSnapshot ToSnapshot() =>
            new(
                RepositoryRoot,
                Image,
                OutputPath,
                ActivityPath,
                SafeCpuSet,
                NamCpuSet,
                CgroupCapBytes,
                DeadlineMilliseconds,
                RetentionDepth,
                ProgressEveryChunks,
                Seed,
                PidsLimit,
                GcHeapHardLimitPercent,
                SamplesPerProfile,
                ProfilePercents.ToArray(),
                InactivityTimeoutSeconds,
                AbsoluteFailSafeTimeoutSeconds,
                Enforce);

        private static string Required(
            Dictionary<string, string> values,
            string key) =>
            values.TryGetValue(key, out string? value)
                ? value
                : throw new ArgumentException($"Missing required argument {key}.", nameof(values));

        private static int ParseInt(string value) =>
            int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);

        private static int ParseEvenPositiveInt(
            string value,
            string name)
        {
            int result = ParseInt(value);
            if (result <= 0 || (result & 1) != 0)
            {
                throw new ArgumentOutOfRangeException(
                    name,
                    "The sample count must be positive and even.");
            }

            return result;
        }

        private static long ParseLong(string value) =>
            long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);

        private static double ParseDouble(string value) =>
            double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

        private static int[] ParseProfiles(string value)
        {
            int[] profiles = value.Split(
                    ',',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ParseInt)
                .ToArray();
            if (!PressureProfileOrderPolicy.FollowsCanonicalOrder(
                    profiles,
                    PressureMatrixHarness.ProfilePercents))
            {
                throw new ArgumentException(
                    "Profiles must be a canonical-order subset of 50,100,200,500,1000,10000.",
                    nameof(value));
            }

            return profiles;
        }
    }

    private readonly record struct RawHostSample(
        long Tick,
        DateTime Utc,
        long? MemoryBytes,
        long? MemoryLimitBytes,
        double? CpuPercent,
        int? Pids,
        long? NetworkInputBytes,
        long? NetworkOutputBytes,
        long? BlockReadBytes,
        long? BlockWriteBytes);

    private readonly record struct CommandResult(
        int ExitCode,
        string StandardOutput,
        string StandardError);

    private readonly record struct IsolatedPairRun(
        PressurePairedObservation Observation,
        PressureProfileInitialization Initialization);

    private readonly record struct PreparationSeries(
        IReadOnlyList<PressureImplementationObservation> Attempts,
        double ElapsedMilliseconds)
    {
        internal static PreparationSeries Empty { get; } =
            new([], 0);
    }
}
