using System.Collections.Concurrent;

namespace Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

public sealed class WorkerLocalPressureSession : IPressureProfileSession
{
    // UGG override: UGG7001
    // Why: This is the most workers a session uses when the constructor's caller names no other maximum.
    private const int DefaultMaximumWorkerCount = 4;
    private readonly WorkerSlot[] _workers;
    private PressureChunkPlanEntry[] _canonicalPlan = [];
    private long[] _workerBudgets = [];
    private PressureWorkerCapacity[] _workerCapacities = [];
    private int _activeWorkerCount;
    private int _planSeed;
    private int _disposed;

    // UGG override: UGG7002
    // Why: A caller that names no maximum gets at most four workers, and never more than the processor count.
    public WorkerLocalPressureSession(
        string implementation,
        Func<IPressureProfileSession> workerFactory,
        int maximumWorkerCount = DefaultMaximumWorkerCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(
            implementation);
        ArgumentNullException.ThrowIfNull(workerFactory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
            maximumWorkerCount);
        Implementation = implementation;
        // UGG override: UGG3104, UGG7001
        // Why: The session creates no more workers than the machine has processors, and no more than the caller's maximum. One is the floor for the processor count, so the session always has at least one worker.
        int workerCount = Math.Min(
            maximumWorkerCount,
            Math.Max(1, Environment.ProcessorCount));
        _workers = new WorkerSlot[workerCount];
        try
        {
            for (int index = 0; index < workerCount; index++)
            {
                _workers[index] = new WorkerSlot(
                    workerFactory(),
                    implementation,
                    index);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Implementation { get; }

    public PressureProfileResult Run(
        PressureProfileRequest request,
        Action<PressureProgress> reportProgress)
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposed) != 0,
            this);
        request.Validate();
        ArgumentNullException.ThrowIfNull(reportProgress);
        PressureChunkPlanEntry[] plan = GetPlan(request);
        EnsureWorkerCapacityPlan(
            request,
            plan);
        WorkerPartition[] partitions = Partition(
            plan,
            _activeWorkerCount);
        using ManualResetEventSlim startGate = new();
        WorkerExecution[] executions = new WorkerExecution[
            partitions.Length];
        try
        {
            for (int index = 0;
                index < partitions.Length;
                index++)
            {
                WorkerPartition partition = partitions[index];
                PressureProfileRequest workerRequest =
                    CreateWorkerRequest(
                        request,
                        partition,
                        partitions.Length,
                        _workerBudgets[index],
                        index);
                WorkerExecution execution = new(
                    workerRequest,
                    startGate);
                executions[index] = execution;
                _workers[index].Submit(execution);
            }

            foreach (WorkerExecution execution in executions)
            {
                execution.Ready.Wait();
            }

            PressureRuntimeSnapshot before =
                PressureRuntimeSnapshot.Capture();
            reportProgress(new PressureProgress(
                Implementation,
                request.ProfilePercent,
                PressureProgressKind.ProcessingReady,
                0,
                0,
                VoxelPipelineStage.None,
                -1));
            startGate.Set();
            foreach (WorkerExecution execution in executions)
            {
                execution.ProcessingCompleted.Wait();
            }

            int completedChunks = executions.Sum(
                static execution =>
                    execution.Progress.CompletedChunks);
            long completedLogicalBytes = executions.Sum(
                static execution =>
                    execution.Progress.CompletedLogicalBytes);
            int lastCompletedChunkId = executions.Max(
                static execution =>
                    execution.Progress.LastCompletedChunkId);
            VoxelPipelineStage lastCompletedStage =
                executions.All(
                    static execution =>
                        execution.Progress.LastCompletedStage
                            == VoxelPipelineStage.Completed)
                ? VoxelPipelineStage.Completed
                : executions
                    .Select(
                        static execution =>
                            execution.Progress.LastCompletedStage)
                    .First(
                        static stage =>
                            stage != VoxelPipelineStage.Completed);
            reportProgress(new PressureProgress(
                Implementation,
                request.ProfilePercent,
                PressureProgressKind.ProcessingCompleted,
                completedChunks,
                completedLogicalBytes,
                lastCompletedStage,
                lastCompletedChunkId));
            foreach (WorkerExecution execution in executions)
            {
                execution.Complete();
            }

            PressureRuntimeSnapshot after =
                PressureRuntimeSnapshot.Capture();
            return Aggregate(
                request,
                plan,
                executions,
                before,
                after);
        }
        finally
        {
            startGate.Set();
            foreach (WorkerExecution? execution in executions)
            {
                execution?.Dispose();
            }
        }
    }

    private PressureChunkPlanEntry[] GetPlan(
        PressureProfileRequest request)
    {
        if (request.HasPlannedChunks)
        {
            throw new ArgumentException(
                "The outer pressure request cannot contain a worker chunk plan.",
                nameof(request));
        }

        int minimumChunks = request.Warmup
            ? request.RetentionDepth
            : 0;
        bool create = _canonicalPlan.Length == 0
            || _planSeed != request.Seed
            || _canonicalPlan.Sum(
                static entry =>
                    entry.LogicalDemandBytes)
                < request.RequestedCumulativeDemandBytes
            || _canonicalPlan.Length < minimumChunks;
        if (create)
        {
            _canonicalPlan =
                PressureWorkContract.CreateCanonicalChunkPlan(
                    request.Seed,
                    request.RequestedCumulativeDemandBytes,
                    minimumChunks);
            _planSeed = request.Seed;
        }

        long realizedDemand = 0;
        int count = 0;
        while (realizedDemand
                    < request.RequestedCumulativeDemandBytes
            || count < minimumChunks
            || count
                % PressureWorkContract.CanonicalPressureCycleLength
                != 0)
        {
            realizedDemand = checked(
                realizedDemand
                + _canonicalPlan[count].LogicalDemandBytes);
            count++;
        }

        return _canonicalPlan[..count];
    }

    private void EnsureWorkerCapacityPlan(
        PressureProfileRequest request,
        Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract.PressureChunkPlanEntry[] plan)
    {
        if (_activeWorkerCount != 0)
        {
            return;
        }

        if (!request.Warmup)
        {
            throw new InvalidOperationException(
                "The worker set requires a warmup capacity plan.");
        }

        // UGG override: UGG7001
        // Why: At least 16 MiB, or an eighth of the memory cap if larger, is kept back from the workers for the process.
        long processReserve = Math.Max(
            16L * 1024 * 1024,
            request.CgroupCapBytes / 8);
        long retainedLimit = checked(
            request.CgroupCapBytes - processReserve);
        if (retainedLimit <= 0)
        {
            // The pressure protocol classifies an exhausted cap as out of memory.
#pragma warning disable CA2201
            throw new OutOfMemoryException(
                "The process memory reserve consumes the complete pressure cap.");
#pragma warning restore CA2201
        }

        int maximumCount = Math.Min(
            _workers.Length,
            plan.Length);
        for (int candidate = maximumCount;
            // UGG override: UGG7001
            // Why: At least one worker must be tried.
            candidate >= 1;
            candidate--)
        {
            WorkerPartition[] partitions = Partition(
                plan,
                candidate);
            PressureWorkerCapacity[] capacities =
                new PressureWorkerCapacity[candidate];
            long selectionBytes = 0;
            bool fits = true;
            for (int index = 0; index < candidate; index++)
            {
                PressureProfileRequest workerRequest =
                     CreateWorkerRequest(
                         request,
                         partitions[index],
                         candidate,
                         retainedLimit,
                         index);
                try
                {
                    capacities[index] =
                        _workers[index].PlanCapacity(
                            workerRequest);
                    PressureWorkerCapacity capacity =
                        capacities[index];
                    if (capacity.MinimumRetainedBytes <= 0
                        || capacity.SafetyReserveBytes < 0
                        || capacity.PreferredRetainedBytes
                            < capacity.MinimumRetainedBytes)
                    {
                        throw new InvalidOperationException(
                            "A worker capacity plan contains invalid byte counts.");
                    }

                    selectionBytes = checked(
                        selectionBytes
                        + capacity.MinimumRetainedBytes
                        + capacity.SafetyReserveBytes);
                    if (selectionBytes > retainedLimit)
                    {
                        fits = false;
                        break;
                    }
                }
                catch (OutOfMemoryException)
                {
                    fits = false;
                    break;
                }
            }

            if (!fits)
            {
                continue;
            }

            _activeWorkerCount = candidate;
            _workerCapacities = capacities;
            _workerBudgets = AllocateWorkerBudgets(
                capacities,
                retainedLimit,
                selectionBytes);
            return;
        }

        // The pressure protocol classifies a plan exceeding worker capacity as out of memory.
#pragma warning disable CA2201
        throw new OutOfMemoryException(
            "One worker cannot fit the canonical pressure plan and its safety reserve.");
#pragma warning restore CA2201
    }

    private static long[] AllocateWorkerBudgets(
        Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract.PressureWorkerCapacity[] capacities,
        long retainedLimit,
        long selectionBytes)
    {
        long[] budgets = capacities
            .Select(
                static capacity =>
                    capacity.MinimumRetainedBytes)
            .ToArray();
        long distributable = checked(
            retainedLimit - selectionBytes);
        long totalPreferredGrowth = capacities.Sum(
            static capacity =>
                capacity.PreferredRetainedBytes
                - capacity.MinimumRetainedBytes);
        if (distributable == 0
            || totalPreferredGrowth == 0)
        {
            return budgets;
        }

        long distributed = 0;
        for (int index = 0; index < budgets.Length; index++)
        {
            long need = capacities[index]
                .PreferredRetainedBytes
                - capacities[index]
                    .MinimumRetainedBytes;
            long extra = checked(
                distributable * need
                / totalPreferredGrowth);
            budgets[index] = checked(
                budgets[index] + extra);
            distributed = checked(
                distributed + extra);
        }

        long remainder = distributable - distributed;
        for (int index = 0;
            remainder != 0 && index < budgets.Length;
            index++)
        {
            long need = capacities[index]
                .PreferredRetainedBytes
                - budgets[index];
            if (need <= 0)
            {
                continue;
            }

            long extra = Math.Min(need, remainder);
            budgets[index] = checked(
                budgets[index] + extra);
            remainder -= extra;
        }

        return budgets;
    }

    private static PressureProfileRequest CreateWorkerRequest(
        PressureProfileRequest request,
        WorkerPartition partition,
        int workerCount,
        long workerBudgetBytes,
        int workerIndex)
    {
        // UGG override: UGG7001
        // Why: Each worker keeps a retention depth of at least one, even when there are more workers than the depth.
        int workerRetentionDepth = Math.Max(
            1,
            (request.RetentionDepth
                + workerCount - 1)
            / workerCount);
        PressureDiagnosticRequest? diagnostic =
            request.Diagnostic is { } requested
                ? requested with
                {
                    WorkerIndex = workerIndex,
                    PartitionChunkCount =
                        partition.Chunks.Count,
                    PartitionLogicalBytes =
                        partition.LogicalDemandBytes
                }
                : null;
        return request with
        {
            CgroupCapBytes = workerBudgetBytes,
            RequestedCumulativeDemandBytes =
                partition.LogicalDemandBytes,
            RetentionDepth = workerRetentionDepth,
            ProgressEveryChunks = int.MaxValue,
            PlannedChunks =
                partition.Chunks.ToArray(),
            Diagnostic = diagnostic
        };
    }

    private static WorkerPartition[] Partition(
        PressureChunkPlanEntry[] plan,
        int maximumWorkerCount)
    {
        int workerCount = Math.Min(
            maximumWorkerCount,
            plan.Length);
        int cycleLength =
            PressureWorkContract.CanonicalPressureCycleLength;
        if (plan.Length % cycleLength != 0)
        {
            throw new InvalidOperationException(
                "The canonical pressure plan must contain complete cycles.");
        }

        WorkerPartition[] partitions = new WorkerPartition[
            workerCount];
#pragma warning disable HLQ013 // Each newly allocated array element must be initialized by index.
        for (int index = 0; index < workerCount; index++)
        {
            partitions[index] = new WorkerPartition();
        }
#pragma warning restore HLQ013

        int[] cycleOwners = new int[cycleLength];
        for (int cyclePosition = 0;
            cyclePosition < cycleLength;
            cyclePosition++)
        {
            int selected = SelectPartition(partitions);
            cycleOwners[cyclePosition] = selected;
            partitions[selected].Add(plan[cyclePosition]);
        }

        for (int index = cycleLength;
            index < plan.Length;
            index++)
        {
            int cyclePosition = index % cycleLength;
            PressureChunkPlanEntry template = plan[cyclePosition];
            PressureChunkPlanEntry entry = plan[index];
            if (entry.LogicalDemandBytes
                    != template.LogicalDemandBytes
                || entry.EstimatedWorkUnits
                    != template.EstimatedWorkUnits
                || entry.Shape != template.Shape)
            {
                throw new InvalidOperationException(
                    "The canonical pressure cycle changed its shape.");
            }

            partitions[cycleOwners[cyclePosition]].Add(entry);
        }

        return partitions;
    }

    private static int SelectPartition(
        IReadOnlyList<WorkerPartition> partitions)
    {
        int selected = 0;
        for (int index = 1;
            index < partitions.Count;
            index++)
        {
            if (partitions[index].EstimatedWorkUnits
                    < partitions[selected].EstimatedWorkUnits
                || (partitions[index].EstimatedWorkUnits
                        == partitions[selected].EstimatedWorkUnits
                    && partitions[index].LogicalDemandBytes
                        < partitions[selected].LogicalDemandBytes))
            {
                selected = index;
            }
        }

        return selected;
    }

    private PressureProfileResult Aggregate(
        PressureProfileRequest request,
        Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract.PressureChunkPlanEntry[] plan,
        IReadOnlyList<WorkerExecution> executions,
        PressureRuntimeSnapshot before,
        PressureRuntimeSnapshot after)
    {
        WorkerExecution? failedExecution =
            executions.FirstOrDefault(
                static execution =>
                    execution.Failure is not null);
        // UGG override: UGG4003
        // Why: The filter just before keeps only executions with a result, and a result once set is never cleared.
        PressureProfileResult[] results = executions
            .Where(
                static execution =>
                    execution.Result is not null)
            .Select(
                static execution =>
                    execution.Result!.Value)
            .ToArray();
        PressureProfileResult? failedResult = null;
        foreach (PressureProfileResult result in results)
        {
            if (result.Outcome
                != PressureProfileOutcome.Completed)
            {
                failedResult = result;
                break;
            }
        }

        PressureProfileOutcome outcome =
            failedExecution?.Failure is not null
                ? MapFailureOutcome(failedExecution.Failure)
                : failedResult?.Outcome
                    ?? PressureProfileOutcome.Completed;
        bool verification = request.RequiresExactVerification;
        PressureChunkEvidence[] evidence = verification
            ? results
                .SelectMany(
                    static result =>
                        result.ChunkEvidence)
                .OrderBy(
                    static chunk =>
                        chunk.ChunkId)
                .ToArray()
            : [];
        bool exactEvidencePlan = !verification
            || evidence.Length == plan.Length;
        if (verification && exactEvidencePlan)
        {
            for (int index = 0;
                index < evidence.Length;
                index++)
            {
                if (evidence[index].ChunkId
                    != plan[index].ChunkId)
                {
                    exactEvidencePlan = false;
                    break;
                }
            }
        }

        int completedChunks = results.Sum(
            static result =>
                result.CompletedChunks);
        long realizedDemand = results.Sum(
            static result =>
                result.RealizedCumulativeDemandBytes);
        long peakLiveLogicalBytes = results.Sum(
            static result =>
                result.PeakLiveLogicalBytes);
        bool correctness = outcome
                == PressureProfileOutcome.Completed
            && exactEvidencePlan
            && results.Length == executions.Count
            && executions.All(ResultMatchesWorkerPlan)
            && results.All(
                static result =>
                    result.CorrectnessPassed)
            && completedChunks == plan.Length
            && realizedDemand
                >= request.RequestedCumulativeDemandBytes;
        Exception? failure = failedExecution?.Failure;
        string? exceptionType =
            failure?.GetType().FullName
            ?? failedResult?.ExceptionType;
        string? exceptionMessage =
            failure?.Message
            ?? failedResult?.ExceptionMessage;
        IReadOnlyList<NativeOwnerProfile>? owners = results.Any(
            static result =>
                result.NativeOwners is not null)
            ? results.SelectMany(
                    static result =>
                        result.NativeOwners
                        ?? [])
                .ToArray()
            : null;
        int lastCompletedChunkId =
            outcome == PressureProfileOutcome.Completed
                ? plan[^1].ChunkId
                : results
                    .Select(
                        static result =>
                            result.LastCompletedChunkId)
                    .DefaultIfEmpty(-1)
                    .Max();
        VoxelPipelineStage lastStage =
            outcome == PressureProfileOutcome.Completed
                ? VoxelPipelineStage.Completed
                : failedResult?.LastCompletedStage
                    ?? VoxelPipelineStage.None;
        PressureSessionState stateAfterReset =
            AggregateResetState(
                request,
                results,
                after);
        PressureRequestDiagnostics? diagnostics =
            CreateRequestDiagnostics(
                request,
                executions);
        return new PressureProfileResult(
            Implementation,
            outcome,
            request.ProfilePercent,
            request.ExecutionMode,
            request.CgroupCapBytes,
            request.RequestedCumulativeDemandBytes,
            realizedDemand,
            Math.Max(
                0,
                realizedDemand
                    - request.RequestedCumulativeDemandBytes),
            request.DeadlineMilliseconds,
            completedChunks,
            results.Sum(
                static result =>
                    result.CompletedLogicalBytes),
            results.Sum(
                static result =>
                    result.SourceInputBytes),
            peakLiveLogicalBytes,
            peakLiveLogicalBytes == 0
                ? 0
                : realizedDemand
                    / (double)peakLiveLogicalBytes,
            request.RetentionDepth,
            results.Sum(
                static result =>
                    result.PeakRetentionDepth),
            results.Sum(
                static result =>
                    result.AdmissionBudgetBytes),
            results.Sum(
                static result =>
                    result.AdmissionThrottleCount),
            lastStage,
            lastCompletedChunkId,
            correctness,
            verification
                ? PressureWorkContract.ComputeProfileEvidenceHash(
                    evidence)
                : string.Empty,
            evidence,
            before,
            after,
            Math.Max(
                0,
                after.TotalAllocatedBytes
                    - before.TotalAllocatedBytes),
            Math.Max(
                0,
                after.Gen0Collections
                    - before.Gen0Collections),
            Math.Max(
                0,
                after.Gen1Collections
                    - before.Gen1Collections),
            Math.Max(
                0,
                after.Gen2Collections
                    - before.Gen2Collections),
            Math.Max(
                0,
                after.TotalPauseMilliseconds
                    - before.TotalPauseMilliseconds),
            results.Sum(
                static result =>
                    result.NativePeakBytes),
            results.Sum(
                static result =>
                    result.NativeRetainedBytes),
            results.Sum(
                static result =>
                    result.NativeFinalBytes),
            results.Sum(
                static result =>
                    result.TypedPhysicalReuseCount),
            results.Sum(
                static result =>
                    result.ScopedPhysicalReuseCount),
            results.Sum(
                static result =>
                    result.ScopedPhysicalReuseBytes),
            owners,
            exceptionType,
            exceptionMessage,
            ActiveWorkerCount: _activeWorkerCount,
            WorkerBudgetBytes: _workerBudgets,
            WorkerCapacities: _workerCapacities,
            StateAfterReset: stateAfterReset,
            Diagnostics: diagnostics);
    }

    private static PressureRequestDiagnostics? CreateRequestDiagnostics(
        PressureProfileRequest request,
        IReadOnlyList<WorkerExecution> executions)
    {
        if (request.Diagnostic is null)
        {
            return null;
        }

        PressureWorkerDiagnostic[] workers =
            new PressureWorkerDiagnostic[executions.Count];
        for (int index = 0; index < executions.Count; index++)
        {
            WorkerExecution execution = executions[index];
            IReadOnlyList<PressureWorkerDiagnostic>? workerDiagnostics =
                execution.Result?.Diagnostics?.Workers;
            if (workerDiagnostics is { Count: > 1 })
            {
                throw new InvalidOperationException(
                    "A partition produced more than one worker diagnostic.");
            }

            // UGG override: UGG7001
            // Why: Each partition has at most one diagnostic.
            PressureWorkerDiagnostic inner = workerDiagnostics is { Count: 1 }
                ? workerDiagnostics[0]
                : default;
            PressureDiagnosticRequest workerRequest =
                execution.Request.Diagnostic
                ?? throw new InvalidDataException(
                    "A diagnostic worker request is missing its partition data.");
            DateTime started = execution.ProcessingStartedUtc;
            DateTime processingCompleted =
                execution.ProcessingCompletedUtc;
            DateTime finished = execution.FinishedUtc;
            workers[index] = inner with
            {
                WorkerIndex = workerRequest.WorkerIndex,
                PartitionChunkCount =
                    workerRequest.PartitionChunkCount,
                PartitionLogicalBytes =
                    workerRequest.PartitionLogicalBytes,
                StartedUtc = started,
                ProcessingCompletedUtc = processingCompleted,
                FinishedUtc = finished,
                ProcessingMilliseconds =
                    GetElapsedMilliseconds(
                        started,
                        processingCompleted),
                FinishLatencyMilliseconds =
                    GetElapsedMilliseconds(
                        processingCompleted,
                        finished)
            };
        }

        return new PressureRequestDiagnostics(workers);
    }

    private static double GetElapsedMilliseconds(
        DateTime start,
        DateTime end) =>
        start == default || end < start
            ? 0
            : (end - start).TotalMilliseconds;

    private PressureSessionState AggregateResetState(
        PressureProfileRequest request,
        IReadOnlyList<PressureProfileResult> results,
        PressureRuntimeSnapshot runtimeBaseline)
    {
        PressureSessionState[] states = results
            .Select(
                static result =>
                    result.StateAfterReset
                    ?? throw new InvalidDataException(
                        "A worker did not report its reset state."))
            .ToArray();
        long[] fingerprintValues = new long[
            checked(
                3
                + _workerBudgets.Length
                + states.Length)];
        fingerprintValues[0] = _canonicalPlan.Length;
        fingerprintValues[1] = _activeWorkerCount;
        fingerprintValues[2] = _planSeed;
        _workerBudgets.CopyTo(
            fingerprintValues,
            3);
        for (int index = 0; index < states.Length; index++)
        {
            fingerprintValues[
                3 + _workerBudgets.Length + index] =
                    states[index].AllocationPlanFingerprint;
        }

        long completedRequestCount = states.Length == 0
            ? 0
            : states[0].CompletedRequestCount;
        if (states.Any(
                state =>
                    state.RequestOrdinal != request.RequestOrdinal
                    || state.CompletedRequestCount
                        != completedRequestCount))
        {
            completedRequestCount = 0;
        }

        return new PressureSessionState(
            Implementation,
            request.RequestOrdinal,
            completedRequestCount,
            states.Sum(
                static state =>
                    state.ActiveRetentionSlots),
            states.Sum(
                static state =>
                    state.ActiveSectionEntries),
            states.Sum(
                static state =>
                    state.EvidenceEntries),
            states.Sum(
                static state =>
                    state.HashStateEntries),
            states.Sum(
                static state =>
                    state.LogicalCursorBytes),
            states.Sum(
                static state =>
                    state.CompletedLogicalBytes),
            states.Sum(
                static state =>
                    state.MappedUploadPosition),
            states.Sum(
                static state =>
                    state.ActiveAllocationBytes),
            states.Sum(
                static state =>
                    state.RetainedCapacityBytes),
            states.Sum(
                static state =>
                    state.PersistentAllocationBytes),
            PressureStateFingerprint.Compute(
                fingerprintValues),
            states
                .Select(
                    static state =>
                        state.AllocationGeneration)
                .DefaultIfEmpty()
                .Max(),
            states.Sum(
                static state =>
                    state.PendingCommandCount),
            runtimeBaseline);
    }

    private static bool ResultMatchesWorkerPlan(
        WorkerExecution execution)
    {
        if (execution.Result is not { } result
            || execution.Request.PlannedChunks is not { Length: > 0 } plan)
        {
            return false;
        }

        long plannedDemand = plan.Sum(
            static chunk =>
                chunk.LogicalDemandBytes);
        bool verification =
            execution.Request.RequiresExactVerification;
        return result.ExecutionMode
                == execution.Request.ExecutionMode
            && result.CompletedChunks == plan.Length
            && result.RealizedCumulativeDemandBytes == plannedDemand
            && result.CompletedLogicalBytes == plannedDemand
            && result.SourceInputBytes == checked(
                (long)plan.Length
                    * PressureWorkContract.SourceInputBytesPerChunk)
            && result.LastCompletedStage
                == VoxelPipelineStage.Completed
            && result.LastCompletedChunkId
                == plan[^1].ChunkId
            && result.StateAfterReset is
            {
                LogicalResetPassed: true
            } reset
            && reset.RequestOrdinal
                == execution.Request.RequestOrdinal
            && (verification
                ? result.ChunkEvidence.Count == plan.Length
                : result.ChunkEvidence.Count == 0
                    && result.CanonicalEvidenceHash.Length == 0);
    }

    private static PressureProfileOutcome MapFailureOutcome(
        Exception failure) =>
        failure is OutOfMemoryException
            ? PressureProfileOutcome.OutOfMemory
            : PressureProfileOutcome.HarnessFailure;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_workers is null)
        {
            return;
        }

        foreach (WorkerSlot? worker in _workers)
        {
            worker?.Dispose();
        }
    }

    private sealed class WorkerPartition
    {
        internal List<PressureChunkPlanEntry> Chunks
        {
            get;
        } = [];

        internal long LogicalDemandBytes { get; private set; }

        internal long EstimatedWorkUnits { get; private set; }

        internal void Add(PressureChunkPlanEntry entry)
        {
            Chunks.Add(entry);
            LogicalDemandBytes = checked(
                LogicalDemandBytes
                + entry.LogicalDemandBytes);
            EstimatedWorkUnits = checked(
                EstimatedWorkUnits
                + entry.EstimatedWorkUnits);
        }
    }

    private sealed class WorkerExecution : IDisposable
    {
        internal WorkerExecution(
            PressureProfileRequest request,
            ManualResetEventSlim startGate)
        {
            Request = request;
            StartGate = startGate;
        }

        internal PressureProfileRequest Request { get; }

        internal ManualResetEventSlim StartGate { get; }

        internal ManualResetEventSlim Ready { get; } = new();

        internal ManualResetEventSlim ProcessingCompleted { get; } =
            new();

        internal ManualResetEventSlim Finished { get; } = new();

        internal PressureProgress Progress { get; set; }

        internal PressureProfileResult? Result { get; set; }

        internal Exception? Failure { get; set; }

        internal DateTime ProcessingStartedUtc { get; set; }

        internal DateTime ProcessingCompletedUtc { get; set; }

        internal DateTime FinishedUtc { get; set; }

        internal Task<PressureProfileResult>? QueuedResult
        {
            get;
            set;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
        internal void Complete()
        {
            if (QueuedResult is null)
            {
                Finished.Wait();
                return;
            }

            try
            {
                // Completion is a synchronous worker protocol with no captured synchronization context.
#pragma warning disable VSTHRD002
                Result = QueuedResult.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            }
            catch (Exception exception)
            {
                Failure = exception;
            }
            finally
            {
                FinishedUtc = DateTime.UtcNow;
                Finished.Set();
            }
        }

        public void Dispose()
        {
            Ready.Dispose();
            ProcessingCompleted.Dispose();
            Finished.Dispose();
        }
    }

    private sealed class WorkerSlot : IDisposable
    {
        private readonly BlockingCollection<WorkerExecution>
            _requests = new();
        private readonly IPressureProfileSession _session;
        private readonly Thread? _thread;
        private int _disposed;

        internal WorkerSlot(
            IPressureProfileSession session,
            string implementation,
            int workerIndex)
        {
            _session = session;
            if (session is IQueuedPressureProfileSession)
            {
                return;
            }

            _thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"{implementation} allocator worker {workerIndex}"
            };
            _thread.Start();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
        internal void Submit(WorkerExecution execution)
        {
            if (_session is IQueuedPressureProfileSession queued)
            {
                try
                {
                    execution.QueuedResult = queued.QueueAsync(
                        execution.Request,
                        progress => ReportProgress(
                            execution,
                            progress));
                }
                catch (Exception exception)
                {
                    execution.Failure = exception;
                    execution.FinishedUtc = DateTime.UtcNow;
                    execution.Ready.Set();
                    execution.ProcessingCompleted.Set();
                    execution.Finished.Set();
                }

                return;
            }

            _requests.Add(execution);
        }

        internal PressureWorkerCapacity PlanCapacity(
            PressureProfileRequest request) =>
            _session is IPressureWorkerCapacityPlanner planner
                ? planner.PlanWorkerCapacity(request)
                : new PressureWorkerCapacity(
                    1,
                    0,
                    1);

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
        private void WorkerLoop()
        {
            foreach (WorkerExecution execution
                in _requests.GetConsumingEnumerable())
            {
                try
                {
                    execution.Result = _session.Run(
                        execution.Request,
                        progress => ReportProgress(
                            execution,
                            progress));
                }
                catch (Exception exception)
                {
                    execution.Failure = exception;
                }
                finally
                {
                    execution.FinishedUtc = DateTime.UtcNow;
                    execution.Ready.Set();
                    execution.ProcessingCompleted.Set();
                    execution.Finished.Set();
                }
            }
        }

        private static void ReportProgress(
            WorkerExecution execution,
            PressureProgress progress)
        {
            if (progress.Kind
                == PressureProgressKind.ProcessingReady)
            {
                execution.Ready.Set();
                execution.StartGate.Wait();
                execution.ProcessingStartedUtc = DateTime.UtcNow;
                return;
            }

            if (progress.Kind
                == PressureProgressKind.ProcessingCompleted)
            {
                execution.Progress = progress;
                execution.ProcessingCompletedUtc =
                    DateTime.UtcNow;
                execution.ProcessingCompleted.Set();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_thread is not null)
            {
                _requests.CompleteAdding();
                if (!_thread.Join(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException(
                        "A worker-local pressure thread did not stop within ten seconds.");
                }
            }

            _session.Dispose();
            _requests.Dispose();
        }
    }
}
