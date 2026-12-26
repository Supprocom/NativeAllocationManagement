using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

internal enum NativeOwnerKind
{
    Pool,
    Region,
    Arena
}

/// <summary>Describes the lifecycle gate state of a native owner.</summary>
public enum NativeOwnerLifecycle
{
    /// <summary>The owner accepts allocations and bounded native operations.</summary>
    Active,
    /// <summary>A lifecycle transition has claimed the owner gate.</summary>
    Returning,
    /// <summary>A lease-generation transition has claimed the owner gate.</summary>
    RollingOver,
    /// <summary>The current generation is stale and cannot be used.</summary>
    Returned,
    /// <summary>The owner is permanently closed.</summary>
    Disposed,
    /// <summary>The owner-shaped value was never constructed.</summary>
    Uninitialized,
    /// <summary>The owner was declared without leasing its first generation.</summary>
    Unleased
}

internal enum NativeAllocationLifecycle
{
    Initializing,
    Active,
    Returning,
    Returned
}

internal static class NativeOperationAdmission
{
    private const int ClosedBit = int.MinValue;
    private const int CountMask = int.MaxValue;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryEnter(ref int state) => TryEnter(ref state, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryEnter(ref int state, out int count)
    {
        int entered = Interlocked.Increment(ref state);
        count = entered & CountMask;
        if (entered > 0)
        {
            return true;
        }

        Interlocked.Decrement(ref state);
        if (entered == ClosedBit)
        {
            throw new InvalidOperationException(
                "The native operation count reached its limit.");
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Exit(ref int state)
    {
        int exited = Interlocked.Decrement(ref state);
        int count = exited & CountMask;
        if (count == CountMask)
        {
            Interlocked.Increment(ref state);
            throw new InvalidOperationException(
                "The native operation count is already zero.");
        }

        return count;
    }

    internal static int Close(ref int state) =>
        Interlocked.Or(ref state, ClosedBit) & CountMask;

    internal static void Open(ref int state)
    {
        while (true)
        {
            int observed = Volatile.Read(ref state);
            int opened = observed & CountMask;
            if (observed == opened
                || Interlocked.CompareExchange(
                    ref state,
                    opened,
                    observed)
                == observed)
            {
                return;
            }
        }
    }

    internal static void Reset(ref int state) =>
        Volatile.Write(ref state, 0);

    internal static int Count(ref int state) =>
        Volatile.Read(ref state) & CountMask;
}

internal readonly record struct NativePoolLease(
    long AllocationId,
    NativeAllocation AllocationState)
{
    internal long Generation =>
        AllocationState.GenerationState.Number;

    internal int Length => AllocationState.Length;

    internal int Capacity => AllocationState.Capacity;

    internal NativeGeneration GenerationState =>
        AllocationState.GenerationState;
}

internal readonly record struct NativeRegionAllocation(
    long AllocationId,
    NativeAllocation AllocationState)
{
    internal long Generation =>
        AllocationState.GenerationState.Number;

    internal int Length => AllocationState.Length;

    internal int Capacity => AllocationState.Capacity;

    internal NativeGeneration GenerationState =>
        AllocationState.GenerationState;
}

internal readonly record struct NativeArenaAllocation(
    NativeGeneration GenerationState,
    IntPtr Pointer,
    nuint OriginalCursor,
    int Length,
    long ScopeEpoch = long.MinValue)
{
    internal long Generation => GenerationState.Number;

    internal int Capacity => Length;

    internal bool Scoped => ScopeEpoch != long.MinValue;
}

internal readonly struct NativeBumpInitialization
{
    internal NativeBumpInitialization(
        NativeAllocation allocation,
        NativeBumpSegment? createdSegment,
        nuint originalCursor,
        bool cursorCaptured,
        bool scoped,
        bool startedScope,
        int initializingThread)
    {
        Allocation = allocation;
        CreatedSegment = createdSegment;
        OriginalCursor = originalCursor;
        CursorCaptured = cursorCaptured;
        Scoped = scoped;
        StartedScope = startedScope;
        InitializingThread = initializingThread;
    }

    internal NativeGeneration Generation =>
        Allocation.GenerationState;

    internal NativeAllocation Allocation { get; }

    internal NativeRegionAllocation Lease =>
        new(Allocation.Id, Allocation);

    internal NativeBumpSegment? BumpSegment =>
        Allocation.BumpSegment;

    internal NativeBumpSegment? CreatedSegment { get; }

    internal nuint OriginalCursor { get; }

    internal bool CursorCaptured { get; }

    internal bool Scoped { get; }

    internal bool StartedScope { get; }

    // The thread whose single initializer this is (see
    // NativeGeneration.LockedInitializers); zero for a group's reservations.
    internal int InitializingThread { get; }
}

internal readonly record struct NativeBumpBatchRequest(
    int Length,
    nuint ByteLength,
    nuint Alignment,
    bool ContainsReferences);

[InlineArray(8)]
internal struct NativeBumpBatchRequestBuffer
{
    private NativeBumpBatchRequest _element0;
}

[InlineArray(8)]
internal struct NativeBumpCursorBuffer
{
    private nuint _element0;
}

[InlineArray(8)]
internal struct NativeBumpInitializationBuffer
{
    private NativeBumpInitialization _element0;
}

[InlineArray(4)]
internal struct NativeBumpInitializationGroupBuffer
{
    private NativeBumpInitialization _element0;
}

[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
internal readonly record struct NativeHandleMetadata(int Length, int Capacity);

/// <summary>Reports physical native storage observed by the NAM runtime.</summary>
/// <remarks>
/// Gauges count known NAM-owned backend extents, including headers and padding,
/// not borrowed payload, opaque native allocator overhead or process RSS. Gauges
/// remain exact; cumulative completed histories saturate with HistoryOverflowed.
/// Internal measurement resets require quiescent producers and advance MetricsEpoch.
/// Capture samples independently changing counters, not an atomic global instant.
/// </remarks>
/// <param name="OutstandingNativeBytes">Current acquired extent bytes across all NAM-owned retained, retired, quarantined and detached storage.</param>
/// <param name="PeakOutstandingNativeBytes">Greatest process outstanding extent gauge recorded in this measurement epoch; capture does not reset it.</param>
/// <param name="DetachedNativeBytes">Current outstanding extent bytes detached for eventual physical release; a subset of outstanding bytes.</param>
/// <param name="RetiredNativeBytes">Current outstanding extent bytes in retired or quarantined generation banks awaiting cleanup or reuse.</param>
/// <param name="ReusedNativeSegmentCount">Completed reuse events for existing native segments in this measurement epoch; not a fresh backend acquisition count.</param>
/// <param name="ReclaimedRangeReuseCount">Completed bump reservations satisfied from reclaimed tail ranges in this measurement epoch.</param>
/// <param name="ReclaimedRangeReuseBytes">Storage bytes actually intersecting previously reclaimed scoped ranges in completed reservations in this measurement epoch; not total requested demand or geometric capacity.</param>
// UGG override: UGG7002
// Why: The default is part of the documented public signature: a snapshot built without reuse counts reports none.
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct NativeMemoryStatistics(
    long OutstandingNativeBytes,
    long PeakOutstandingNativeBytes,
    long DetachedNativeBytes,
    long RetiredNativeBytes,
    long ReusedNativeSegmentCount,
    long ReclaimedRangeReuseCount = 0,
    long ReclaimedRangeReuseBytes = 0)
{
    /// <summary>Gets fresh backing acquisitions accounted in this measurement epoch, including realloc from null.</summary>
    public long AllocationCount { get; init; }

    /// <summary>Gets successful realloc calls; replacement is not counted as an invented free and allocation pair.</summary>
    public long ReallocationCount { get; init; }

    /// <summary>Gets actual physical free calls accounted in this epoch.</summary>
    public long FreeCount { get; init; }

    /// <summary>Gets transfers whose storage the finalizer freed because they were never disposed.</summary>
    public long FinalizedTransferCount { get; init; }

    /// <summary>Gets the accounting epoch; only internal quiescent measurement resets advance it.</summary>
    public long MetricsEpoch { get; init; }

    /// <summary>Gets whether a completed event or byte history has saturated; current gauges remain exact.</summary>
    public bool HistoryOverflowed { get; init; }

    /// <summary>Gets fresh zeroed backing acquisitions accounted in this epoch.</summary>
    public long ZeroedAllocationCount { get; init; }

    /// <summary>Gets generation detach events accounted in this epoch.</summary>
    public long DetachedGenerationCount { get; init; }

    /// <summary>Gets actual bump-search segment visits accounted in this epoch.</summary>
    public long BumpTraversalVisitCount { get; init; }

    /// <summary>Gets NAM-controlled nonempty storage-clear operations, not arbitrary consumer span clears.</summary>
    public long StorageClearCount { get; init; }

    /// <summary>Gets bytes visited by NAM-controlled clears, including already-empty reference slots.</summary>
    public long StorageClearBytes { get; init; }

    /// <summary>Gets bytes actually zero-written by NAM-controlled clears; empty reference slots require no write.</summary>
    public long WrittenClearBytes { get; init; }

    /// <summary>Gets bytes actually copied by NAM-controlled unmanaged bulk operations; excludes same-start no-ops, opaque realloc and managed-root assignment.</summary>
    public long CopiedBytes { get; init; }

    /// <summary>Gets currently acquired NAM-owned extent bytes not detached for eventual release, including direct owners and retired or quarantined banks; derived as outstanding minus detached, not a separate charge.</summary>
    public long RetainedNativeBytes => OutstandingNativeBytes - DetachedNativeBytes;
}

/// <summary>Reports the current physical and logical state of one native owner.</summary>
/// <remarks>
/// Requested bytes describe initialized live demand; thread-confined arenas
/// report occupied bump bytes, including inter-range alignment and pending
/// reservations. InitializedPayloadBytes separates their published logical demand.
/// Direct workspaces also report bounded entered Process demand on prior
/// zero-initialized reusable storage, without publishing a persistent binding.
/// Retained bytes describe known owned
/// backing extents, including native headers and backend size-alignment padding.
/// Provider-owned ranges are reported separately in BorrowedBytes.
/// Growth slack is therefore derived only while a request is live; retained idle
/// capacity must not be interpreted as geometric growth slack.
/// </remarks>
/// <param name="Lifecycle">The owner lifecycle state at capture; numeric observation does not grant storage authority.</param>
/// <param name="Generation">Current or most recent synchronized generation identity or thread-confined arena epoch; fast pools, lexical regions and direct owners report zero.</param>
/// <param name="RequestedBytes">Current initialized logical demand, except thread-confined arenas report occupied bump bytes including padding/pending reservations; their InitializedPayloadBytes separates published demand.</param>
/// <param name="RetainedBytes">Known owned extent bytes retained in the current storage bank, including headers/padding; excludes retired banks and provider-owned payload.</param>
/// <param name="RetiredBytes">Known owned extent bytes held by retired or quarantined banks, not detached physical storage.</param>
/// <param name="SegmentCount">Storage slabs/bump segments in the current bank, including attached external ranges; a direct owner has at most one backing block.</param>
/// <param name="AvailableSegmentCount">Completely idle current slabs or bump segments; direct owners report their unused active block. This is not free-byte capacity.</param>
/// <param name="RetiredSegmentCount">Storage segments in retired or quarantined banks; unavailable for ordinary allocation.</param>
/// <param name="TrimmedBytes">Owner-lifetime sum of extent bytes physically released by explicit trim operations; saturated histories set HistoryOverflowed.</param>
/// <param name="TrimCallCount">Completed explicit owner trim calls, including calls releasing zero bytes; lifetime history independent of process measurement reset.</param>
/// <param name="FreshSegmentAllocationCount">Owner-lifetime count of successful first backing-segment acquisitions, not reuse or direct-builder reallocations; saturated histories set HistoryOverflowed.</param>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct NativeOwnerStatistics(
    NativeOwnerLifecycle Lifecycle,
    long Generation,
    long RequestedBytes,
    long RetainedBytes,
    long RetiredBytes,
    int SegmentCount,
    int AvailableSegmentCount,
    int RetiredSegmentCount,
    long TrimmedBytes,
    long TrimCallCount,
    long FreshSegmentAllocationCount)
{
    /// <summary>Gets whether a completed owner event or byte history has exceeded Int64.MaxValue; current gauges remain exact.</summary>
    public bool HistoryOverflowed { get; init; }

    /// <summary>Gets the actual allocator storage/lifecycle model.</summary>
    public NativeOwnerModel Model { get; init; }

    /// <summary>Gets the stable process-local allocator identity, independent of generation.</summary>
    public long OwnerId { get; init; }

    /// <summary>Gets exposed owned payload capacity, excluding headers, tail padding and borrowed ranges.</summary>
    public long UsableCapacityBytes { get; init; }

    /// <summary>Gets provider-owned range bytes currently borrowed, excluded from owned backing.</summary>
    public long BorrowedBytes { get; init; }

    /// <summary>Gets provider-owned range bytes still held by retired or quarantined banks.</summary>
    public long RetiredBorrowedBytes { get; init; }

    /// <summary>Gets currently acquired NAM-owned extent bytes, including detached, retired and quarantined storage; excludes borrowed payload and opaque backend overhead.</summary>
    public long OutstandingNativeBytes { get; init; }

    /// <summary>Gets the subset of outstanding extent bytes detached for eventual physical release.</summary>
    public long DetachedNativeBytes { get; init; }

    /// <summary>Gets the owner lifetime high-water extent recorded at successful acquisition boundaries, including backing later released after failed publication; trim, generation changes and disposal do not reset it.</summary>
    public long PeakOutstandingNativeBytes { get; init; }

    /// <summary>Gets fully initialized logical payload bytes in the active lifetime, excluding padding and unpublished initialization; aliases and materialized views do not add demand.</summary>
    public long InitializedPayloadBytes { get; init; }

    /// <summary>Gets the greatest initialized active demand recorded at successful publication accounting boundaries across the owner's lifetimes; recycle, trim, generation changes and terminal return do not reset it.</summary>
    public long PeakInitializedPayloadBytes { get; init; }
}

/// <summary>Reports structural state from one native owner under its actual lifecycle model.</summary>
/// <remarks>
/// Synchronized owners capture under their lifecycle gate; fast owners capture on
/// their construction thread. The value retains no ownership authority.
/// Entered operations can still advance payload and fast-lane state. Capture at a
/// quiescent maintenance boundary to reconcile fields with other snapshots.
/// Record counts describe runtime metadata, not the number of logical bump leases.
/// </remarks>
/// <param name="Lifecycle">The current owner lifecycle gate state.</param>
/// <param name="Generation">The current or most recent generation identity.</param>
/// <param name="ScopeEpoch">The current scoped-lifetime epoch, or zero without a current generation.</param>
/// <param name="MetricsEpoch">The process accounting epoch; resets are confined to internal measurement tests.</param>
/// <param name="ActiveRecords">Current active allocation records, transfer slots, the grouped fast scoped lane, or the direct builder/workspace block control.</param>
/// <param name="ScopedRecords">Current scoped records, including the grouped fast scoped lane.</param>
/// <param name="ReferenceRoots">Current managed reference roots held for native reference slots.</param>
/// <param name="OrdinaryTraversalIndex">The actual bump-search frontier, ordinary pool returned-slot candidate, prepared pool free-list head, or minus one without a candidate.</param>
/// <param name="ScopedTraversalIndex">The reverse scoped-search frontier; minus one denotes no candidate.</param>
/// <param name="RetainedSegmentCount">The current storage bank's slab/bump segments, including attached backing, or the one possible direct block.</param>
/// <param name="AvailableSegmentCount">Current idle slabs and completely idle bump segments.</param>
/// <param name="RetiredGenerationCount">Generations awaiting entered-operation drain, excluding quarantine.</param>
/// <param name="RetiredSegmentCount">Segments in retired or quarantined generation banks.</param>
/// <param name="RetiredBytes">Recorded segment extent bytes in retired or quarantined generation banks.</param>
/// <param name="QuarantinedGenerationCount">Generations whose failed drain prevents normal reuse.</param>
/// <param name="QuarantinedSegmentCount">Segments belonging to quarantined generations; a subset of retired segments.</param>
/// <param name="CurrentGenerationQuarantined">Whether the current generation's quarantine flag is set.</param>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct NativeOwnerDiagnosticSnapshot(
    NativeOwnerLifecycle Lifecycle,
    long Generation,
    long ScopeEpoch,
    long MetricsEpoch,
    int ActiveRecords,
    int ScopedRecords,
    int ReferenceRoots,
    int OrdinaryTraversalIndex,
    int ScopedTraversalIndex,
    int RetainedSegmentCount,
    int AvailableSegmentCount,
    int RetiredGenerationCount,
    int RetiredSegmentCount,
    long RetiredBytes,
    int QuarantinedGenerationCount,
    int QuarantinedSegmentCount,
    bool CurrentGenerationQuarantined)
{
    /// <summary>Gets whether an owner lifetime history has saturated; current structural observations remain exact.</summary>
    public bool HistoryOverflowed { get; init; }

    /// <summary>Gets the actual allocator storage/lifecycle model.</summary>
    public NativeOwnerModel Model { get; init; }

    /// <summary>Gets the stable process-local allocator identity, independent of generation.</summary>
    public long OwnerId { get; init; }

    /// <summary>Gets currently acquired NAM-owned extent bytes across retained, retired, quarantined and detached banks; excludes borrowed payload and opaque backend overhead.</summary>
    public long OutstandingNativeBytes { get; init; }

    /// <summary>Gets the subset of outstanding extent bytes detached for eventual physical release.</summary>
    public long DetachedNativeBytes { get; init; }

    /// <summary>Gets the owner lifetime high-water extent recorded at successful acquisition boundaries, including backing later released after failed publication; independent finalizers may decrease gauges after capture.</summary>
    public long PeakOutstandingNativeBytes { get; init; }

    /// <summary>Gets fully initialized logical payload bytes in the active lifetime, excluding padding and unpublished initialization; aliases and materialized views do not add demand.</summary>
    public long InitializedPayloadBytes { get; init; }

    /// <summary>Gets the greatest initialized active demand recorded at successful publication accounting boundaries across the owner's lifetimes; recycle, trim, generation changes and terminal return do not reset it.</summary>
    public long PeakInitializedPayloadBytes { get; init; }
}

/// <summary>Provides process-local physical storage counters for measurement and diagnostics.</summary>
/// <remarks>
/// Byte gauges (outstanding, peak, detached and retired bytes) are always active.
/// Per-event counters (allocations, reallocations, frees, detached generations,
/// clears, copies, reuse and bump traversal) cost cycles on hot paths and run only
/// when the <c>Supprocom.NativeAllocationManagement.DetailedCounters</c> AppContext
/// switch, or the <c>NAM_DETAILED_COUNTERS</c> environment variable, is set when the
/// process starts; otherwise they stay zero. Owned extents include native headers and
/// known backend alignment, but exclude provider-owned buffers and opaque allocator
/// overhead. Detached and retired categories overlap outstanding storage and must not
/// be added to it. Snapshots allocate no managed storage; capture at a quiescent
/// boundary to reconcile fields while concurrent producers advance.
/// </remarks>
public static class NativeMemoryDiagnostics
{
    /// <summary>Gets whether per-event counters were enabled for this process at startup.</summary>
    public static bool DetailedCountersEnabled => NativeMemoryAccounting.DetailedCounters;

    /// <summary>Reads the current physical native storage counters.</summary>
    public static NativeMemoryStatistics Snapshot() => NativeMemoryAccounting.SnapshotPublic();
}

internal static class NativeMemoryTestHooks
{
    private static int _forcedFailures;
    private static int _forcedClearFailures;
    private static int _forcedCommitBoundary;
    private static int _commitBoundary;
    private static int _forcedPostCommitBoundary;
    private static int _postCommitBoundary;
    private static int _forcedRetiredSnapshotPreparation;
    private static int _forcedQuarantineReservation;
    private static int _forcedManagedPublicationBoundary;
    private static int _forcedAccountingClaimBoundary;
    private static Action<string>? _operationEntered;
    private static Action<string>? _beforeOperationEntry;
    private static Action<string, NativeOwnerKernel>? _beforeOperationEntryWithKernel;
    private static Action<string, NativeOwnerKernel, long, long>? _operationEnteredWithAllocation;
    private static Action<string, NativeGenerationOwner>? _operationEnteredWithGenerationOwner;
    private static int _operationHooksEnabled;

    // Runs on a thread placing a scoped range under the owner lock, after its
    // segment is chosen and before the segment's top moves. Unlike the
    // operation hooks it arms nothing, so lanes and the owner's lane keep their
    // paths: a test lets another thread allocate inside that window.
    private static Action? _beforeScopedCursorWrite;

    internal static void SetBeforeScopedCursorWrite(Action? callback) =>
        Volatile.Write(ref _beforeScopedCursorWrite, callback);

    internal static void BeforeScopedCursorWrite() =>
        Volatile.Read(ref _beforeScopedCursorWrite)?.Invoke();

    // Runs as a slow filled rent returns its published lease: a test releases
    // the pool there and checks that the rent writes nothing afterwards.
    private static Action? _afterSlowFilledRent;

    internal static void SetAfterSlowFilledRent(Action? callback) =>
        Volatile.Write(ref _afterSlowFilledRent, callback);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativePoolLease AfterSlowFilledRent(NativePoolLease lease)
    {
        Volatile.Read(ref _afterSlowFilledRent)?.Invoke();
        return lease;
    }

    // Set when a test arms any fault or hook and cleared only by Reset, so the
    // reuse caches check one flag while no test injects anything.
    private static int _faultsArmed;

    internal static void Reset()
    {
        NativeMemoryAccounting.ResetForTests();
        Interlocked.Exchange(ref _forcedFailures, 0);
        Interlocked.Exchange(ref _forcedClearFailures, 0);
        Interlocked.Exchange(ref _forcedCommitBoundary, 0);
        Interlocked.Exchange(ref _commitBoundary, 0);
        Interlocked.Exchange(ref _forcedPostCommitBoundary, 0);
        Interlocked.Exchange(ref _postCommitBoundary, 0);
        Interlocked.Exchange(ref _forcedRetiredSnapshotPreparation, 0);
        Interlocked.Exchange(ref _forcedQuarantineReservation, 0);
        Interlocked.Exchange(ref _forcedManagedPublicationBoundary, 0);
        Interlocked.Exchange(ref _forcedAccountingClaimBoundary, 0);
        Volatile.Write(ref _operationEntered, null);
        Volatile.Write(ref _beforeOperationEntry, null);
        Volatile.Write(ref _beforeOperationEntryWithKernel, null);
        Volatile.Write(ref _operationEnteredWithAllocation, null);
        Volatile.Write(ref _operationEnteredWithGenerationOwner, null);
        Volatile.Write(ref _beforeScopedCursorWrite, null);
        Volatile.Write(ref _afterSlowFilledRent, null);
        Volatile.Write(ref _operationHooksEnabled, 0);
        Volatile.Write(ref _faultsArmed, 0);
    }

    internal static long CurrentMetricsEpoch => NativeMemoryAccounting.CurrentMetricsEpoch;

    internal static void FailAccountingClaimAt(int boundary)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(boundary, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(boundary, 3);
        Interlocked.Exchange(ref _forcedAccountingClaimBoundary, boundary);
    }

    internal static void AccountingClaimBoundary(int boundary)
    {
        if (Interlocked.CompareExchange(ref _forcedAccountingClaimBoundary, 0, boundary) == boundary)
        {
#pragma warning disable CA2201 // Cold metadata OOM is injected to prove non-throwing production accounting fallback.
            throw new OutOfMemoryException("Injected cold accounting metadata failure.");
#pragma warning restore CA2201
        }
    }

    internal static void FailNextAllocation()
    {
        Volatile.Write(ref _faultsArmed, 1);
        Interlocked.Increment(ref _forcedFailures);
    }

    internal static bool ConsumeForcedFailure()
    {
        while (true)
        {
            int current = Volatile.Read(ref _forcedFailures);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _forcedFailures, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    internal static void FailNextClear() => Interlocked.Increment(ref _forcedClearFailures);

    internal static bool ConsumeForcedClearFailure()
    {
        while (true)
        {
            int current = Volatile.Read(ref _forcedClearFailures);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _forcedClearFailures, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    internal static void FailAtCommitBoundary(int boundary)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(boundary);
        Volatile.Write(ref _faultsArmed, 1);
        Volatile.Write(ref _forcedCommitBoundary, boundary);
    }

    internal static void FailAfterCommitBoundary(int boundary)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(boundary);
        Volatile.Write(ref _forcedPostCommitBoundary, boundary);
    }

    internal static void FailNextRetiredSnapshotPreparation() =>
        Interlocked.Increment(ref _forcedRetiredSnapshotPreparation);

    internal static bool ConsumeRetiredSnapshotPreparationFailure() =>
        ConsumeCounter(ref _forcedRetiredSnapshotPreparation);

    internal static void FailNextQuarantineReservation() =>
        Interlocked.Increment(ref _forcedQuarantineReservation);

    internal static bool ConsumeQuarantineReservationFailure() =>
        ConsumeCounter(ref _forcedQuarantineReservation);

    internal static void FailAtManagedPublicationBoundary(
        int boundary)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(boundary);
        Volatile.Write(ref _faultsArmed, 1);
        Volatile.Write(
            ref _forcedManagedPublicationBoundary,
            boundary);
    }

    internal static void CheckManagedPublicationBoundary(
        string operation,
        int ordinal,
        string publication)
    {
        if (!Enabled)
        {
            return;
        }

        int configured = Volatile.Read(
            ref _forcedManagedPublicationBoundary);
        if (configured != ordinal
            || Interlocked.CompareExchange(
                ref _forcedManagedPublicationBoundary,
                0,
                configured) != configured)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Injected managed publication failure during {operation} before {publication}.");
    }

    private static bool ConsumeCounter(ref int counter)
    {
        while (true)
        {
            int current = Volatile.Read(ref counter);
            if (current == 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    internal static void BeginCommitSequence() => Volatile.Write(ref _commitBoundary, 0);

    internal static void BeginPostCommitSequence() => Volatile.Write(ref _postCommitBoundary, 0);

    internal static void CheckCommitBoundary(string operation, string boundary)
    {
        if (!Enabled || Volatile.Read(ref _forcedCommitBoundary) == 0)
        {
            return;
        }

        int ordinal = Interlocked.Increment(ref _commitBoundary);
        if (Volatile.Read(ref _forcedCommitBoundary) == ordinal
            && Interlocked.CompareExchange(ref _forcedCommitBoundary, 0, ordinal) == ordinal)
        {
            throw new InvalidOperationException($"Injected pre-publication failure during {operation} at {boundary} commit boundary {ordinal}.");
        }
    }

    internal static void CheckPostCommitBoundary(string operation, string boundary)
    {
        if (!Enabled || Volatile.Read(ref _forcedPostCommitBoundary) == 0)
        {
            return;
        }

        int ordinal = Interlocked.Increment(ref _postCommitBoundary);
        if (Volatile.Read(ref _forcedPostCommitBoundary) == ordinal
            && Interlocked.CompareExchange(ref _forcedPostCommitBoundary, 0, ordinal) == ordinal)
        {
            throw new InvalidOperationException($"Injected post-publication cleanup failure during {operation} at {boundary} commit boundary {ordinal}.");
        }
    }

    internal static long RecordAllocation(nuint bytes, bool zeroed) => NativeMemoryAccounting.RecordAllocation(bytes, zeroed);
    internal static long RecordReallocation(nuint previous, nuint bytes, long epoch) => NativeMemoryAccounting.RecordReallocation(previous, bytes, epoch);
    internal static void RecordFree(nuint bytes, bool detached, long epoch) => NativeMemoryAccounting.RecordFree(bytes, detached, epoch);
    internal static void RecordDetachedGeneration(long epoch) => NativeMemoryAccounting.RecordDetachedGeneration(epoch);
    internal static void RecordDetachedBytes(nuint bytes, long epoch) => NativeMemoryAccounting.RecordDetachedBytes(bytes, epoch);
    internal static void RecordRetiredBytes(nuint bytes, bool add, long epoch) => NativeMemoryAccounting.RecordRetiredBytes(bytes, add, epoch);
    internal static NativeMemoryStatistics Snapshot() => NativeMemoryAccounting.SnapshotPublic();
    internal static NativeMemoryStatistics SnapshotPublic() => NativeMemoryAccounting.SnapshotPublic();
    internal static void RecordBumpTraversalVisit() => NativeMemoryAccounting.RecordBumpTraversalVisit();
    internal static void RecordReusedNativeSegment() => NativeMemoryAccounting.RecordReusedNativeSegment();
    internal static void RecordReclaimedRangeReuse(nuint bytes) => NativeMemoryAccounting.RecordReclaimedRangeReuse(bytes);
    internal static void RecordReclaimedRangeReuse(int ranges, nuint bytes) => NativeMemoryAccounting.RecordReclaimedRangeReuse(ranges, bytes);
    internal static void RecordStorageClear(nuint bytes, nuint written) => NativeMemoryAccounting.RecordStorageClear(bytes, written);

    internal const string Switch = "Supprocom.NativeAllocationManagement.EnableTestHooks";

    // A separate holder keeps this class free of a type initializer.
    private static class TestHooksSwitch
    {
        internal static readonly bool Enabled =
            AppContext.TryGetSwitch(Switch, out bool enabled) && enabled;
    }

    internal static bool Enabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => TestHooksSwitch.Enabled;
    }

    internal static bool HasForcedCommitBoundary =>
        Enabled && Volatile.Read(ref _forcedCommitBoundary) != 0;

    // Storage reuse caches skip physical allocation and return; they stand down
    // while a test injects a failure into either path.
    internal static bool FaultInjectionPending =>
        Enabled
        && Volatile.Read(ref _faultsArmed) != 0
        && AnyFaultPending;

    private static bool AnyFaultPending =>
        Volatile.Read(ref _forcedFailures) != 0
        || Volatile.Read(ref _forcedManagedPublicationBoundary) != 0
        || HasForcedCommitBoundary
        || OperationHooksEnabled;

    internal static bool OperationHooksEnabled =>
        Enabled && Volatile.Read(ref _operationHooksEnabled) != 0;

    internal static void SetOperationEntered(Action<string>? callback)
    {
        Volatile.Write(ref _operationEntered, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void SetBeforeOperationEntry(Action<string>? callback)
    {
        Volatile.Write(ref _beforeOperationEntry, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void SetBeforeOperationEntryWithKernel(Action<string, NativeOwnerKernel>? callback)
    {
        Volatile.Write(ref _beforeOperationEntryWithKernel, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void SetOperationEnteredWithAllocation(Action<string, NativeOwnerKernel, long, long>? callback)
    {
        Volatile.Write(ref _operationEnteredWithAllocation, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void SetOperationEnteredWithGenerationOwner(Action<string, NativeGenerationOwner>? callback)
    {
        Volatile.Write(ref _operationEnteredWithGenerationOwner, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void NotifyBeforeOperationEntry(string operation, NativeOwnerKernel kernel)
    {
        if (!Enabled || Volatile.Read(ref _operationHooksEnabled) == 0)
        {
            return;
        }

        Volatile.Read(ref _beforeOperationEntry)?.Invoke(operation);
        Volatile.Read(ref _beforeOperationEntryWithKernel)?.Invoke(operation, kernel);
    }

    internal static void NotifyBeforeOperationEntry(string operation)
    {
        if (!Enabled || Volatile.Read(ref _operationHooksEnabled) == 0)
        {
            return;
        }

        Volatile.Read(ref _beforeOperationEntry)?.Invoke(operation);
    }

    internal static void NotifyOperationEntered(
        string operation,
        NativeOwnerKernel kernel,
        NativeGenerationOwner generationOwner,
        long generation,
        long allocationId)
    {
        if (!Enabled || Volatile.Read(ref _operationHooksEnabled) == 0)
        {
            return;
        }

        Volatile.Read(ref _operationEntered)?.Invoke(operation);
        Volatile.Read(ref _operationEnteredWithAllocation)?.Invoke(operation, kernel, generation, allocationId);
        Volatile.Read(ref _operationEnteredWithGenerationOwner)?.Invoke(operation, generationOwner);
    }

    private static void RefreshOperationHooksEnabled()
    {
        bool enabled = Volatile.Read(ref _operationEntered) is not null
            || Volatile.Read(ref _beforeOperationEntry) is not null
            || Volatile.Read(ref _beforeOperationEntryWithKernel) is not null
            || Volatile.Read(ref _operationEnteredWithAllocation) is not null
            || Volatile.Read(ref _operationEnteredWithGenerationOwner) is not null;
        if (enabled)
        {
            Volatile.Write(ref _faultsArmed, 1);
        }

        Volatile.Write(ref _operationHooksEnabled, enabled ? 1 : 0);
    }

}

internal static class NativeStorageClear
{
    internal static void Clear(IntPtr pointer, nuint byteLength)
    {
        // UGG override: UGG3105
        // Why: An empty range has nothing to clear.
        if (byteLength == 0)
        {
            return;
        }

        unsafe
        {
            NativeMemory.Clear((void*)pointer, byteLength);
        }

        NativeMemoryAccounting.RecordStorageClear(byteLength, byteLength);
    }
}

// Bump ranges of 1 KiB or more start on a 32-byte boundary: a fill or vector
// loop over one that does not splits a third of its 32-byte stores across
// cache lines and ran 1.67x slower on the reference host (22 ns more for 1 KiB,
// 86 ns for 16 KiB). Smaller ranges keep their element alignment: they gain
// about a nanosecond and would pay the extra check on every lease.
internal static class NativeVectorAlignment
{
    // UGG override: UGG7001
    // Why: Ranges of at least this many bytes get the wider start; smaller ones would gain too little to justify the extra check.
    internal const nuint MinimumBytes = 1024;
    // UGG override: UGG7001
    // Why: Large ranges start on a 32-byte boundary, so that 32-byte vector loops over them don't split stores across cache lines.
    internal const nuint Alignment = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nuint For(nuint byteLength, nuint alignment) =>
        byteLength >= MinimumBytes && alignment < Alignment ? Alignment : alignment;
}

internal sealed class NativeSegment
{
    // UGG override: UGG7001
    // Why: Native segments start on a 64-byte boundary, a common cache line size, which also covers the wider vector alignment.
    internal const nuint Alignment = 64;
    private IntPtr _pointer;
    private SafeBuffer? _externalBuffer;
    private int _detached;
    private long _metricsEpoch;
    private readonly bool _ownsNativeMemory;
    private NativeMemoryBudget? _budget;
    private readonly long _allocationOrdinal;
    private readonly NativeOwnerBackingHistory? _backingHistory;

    private NativeSegment(
        IntPtr pointer,
        nuint byteLength,
        long metricsEpoch,
        bool ownsNativeMemory,
        SafeBuffer? externalBuffer,
        NativeMemoryBudget? budget,
        long allocationOrdinal,
        NativeOwnerBackingHistory? backingHistory)
    {
        _pointer = pointer;
        ByteLength = byteLength;
        _metricsEpoch = metricsEpoch;
        _ownsNativeMemory = ownsNativeMemory;
        _externalBuffer = externalBuffer;
        _budget = budget;
        _allocationOrdinal = allocationOrdinal;
        _backingHistory = backingHistory;
        AllocationByteLength = ownsNativeMemory
            ? NativeAlignedAllocation.GetBackingByteLength(byteLength) : 0;
    }

    internal nuint ByteLength { get; }

    internal nuint AllocationByteLength { get; }

    internal long MetricsEpoch => _metricsEpoch;

    internal long AllocationOrdinal => _allocationOrdinal;

    internal IntPtr Pointer => Volatile.Read(ref _pointer);

    internal bool MarkDetached()
    {
        if (!_ownsNativeMemory || Pointer == IntPtr.Zero
            || Interlocked.Exchange(ref _detached, 1) != 0)
        {
            return false;
        }

        _backingHistory?.RecordDetached(AllocationByteLength);
        return true;
    }

    // UGG override: UGG7002
    // Why: A caller that has no allocation number to record leaves this at zero. Zero means that no smaller segment will do: the budget has to grant the full size.
    internal static NativeSegment Allocate(
        nuint byteLength,
        string ownerKind,
        long generation,
        string operation,
        NativeOwnerLifecycle currentLifecycle,
        bool zeroed,
        NativeMemoryBudget? budget = null,
        nuint minimumByteLength = 0,
        NativeOwnerBackingHistory? backingHistory = null,
        long allocationOrdinal = 0)
    {
        if (byteLength == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "A native segment must contain at least one byte.");
        }

        // UGG override: UGG7001
        // Why: Zero means no owner, which the trace reports as null.
        long ownerId = backingHistory?.OwnerId ?? 0;
        nuint allocationBytes = NativeAlignedAllocation.GetBackingByteLength(byteLength);
        if (budget is not null)
        {
            nuint preferredBytes = allocationBytes;
            nuint minimumBytes = minimumByteLength == 0 ? allocationBytes
                : NativeAlignedAllocation.GetBackingByteLength(minimumByteLength);
            if (!budget.TryReservePreferred(preferredBytes, minimumBytes, out allocationBytes, out long availableBytes, ownerId))
            {
                throw new NativeMemoryBudgetExceededException(budget.Id, budget.CapacityBytes, minimumBytes, availableBytes);
            }
            if (allocationBytes != preferredBytes)
            {
                byteLength = minimumByteLength;
            }
        }

        IntPtr pointer = IntPtr.Zero;
        bool acquired = false;
        bool recorded = false;
        bool backingRecorded = false;
        long metricsEpoch = 0;
        try
        {
            backingHistory?.ValidateAcquisition(allocationBytes);
            // Allocate the control before payload. Its finalizer has no native
            // authority until admission, acquisition and accounting succeed.
            NativeSegment segment = new(IntPtr.Zero, byteLength, metricsEpoch: 0,
                ownsNativeMemory: true, externalBuffer: null, budget: budget,
                allocationOrdinal: allocationOrdinal, backingHistory: backingHistory);
            if (NativeMemoryTestHooks.ConsumeForcedFailure())
            {
                throw new NativeAllocationFailedException(allocationBytes, ownerKind, generation, operation, currentLifecycle);
            }
            unsafe
            {
                pointer = (IntPtr)NativeMemory.AlignedAlloc(
                    allocationBytes,
                    Alignment);
                if (pointer == IntPtr.Zero)
                {
                    throw new NativeAllocationFailedException(byteLength, ownerKind, generation, operation, currentLifecycle);
                }

                backingHistory?.RecordAcquisition(allocationBytes);
                backingRecorded = true;
                if (zeroed)
                {
                    NativeMemory.Clear(
                        (void*)pointer,
                        byteLength);
                }

                metricsEpoch = NativeMemoryAccounting.RecordAllocation(allocationBytes, zeroed);
                recorded = true;
                budget?.Commit(allocationBytes, ownerId, allocationOrdinal: allocationOrdinal);
                segment._metricsEpoch = metricsEpoch;
                segment._pointer = pointer;
                acquired = true;
                return segment;
            }
        }
        catch (OutOfMemoryException exception)
        {
            throw new NativeAllocationFailedException(byteLength, ownerKind, generation, operation, currentLifecycle, exception);
        }
        finally
        {
            if (!acquired)
            {
                if (pointer != IntPtr.Zero)
                {
                    unsafe
                    {
                        NativeMemory.AlignedFree((void*)pointer);
                    }
                    if (backingRecorded)
                    {
                        backingHistory?.RecordFree(allocationBytes, detached: false);
                    }
                    if (recorded)
                    {
                        NativeMemoryAccounting.RecordFree(allocationBytes, detached: false, metricsEpoch);
                    }
                }
                budget?.Cancel(allocationBytes, ownerId);
            }
        }
    }

    internal static NativeSegment Borrow(
        SafeBuffer buffer,
        nuint byteOffset,
        nuint byteLength,
        long allocationOrdinal)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfZero(byteLength);

        bool referenceAdded = false;
        try
        {
            buffer.DangerousAddRef(ref referenceAdded);
            ulong availableBytes = buffer.ByteLength;
            ulong requestedOffset = checked((ulong)byteOffset);
            ulong requestedLength = checked((ulong)byteLength);
            if (requestedOffset > availableBytes
                || requestedLength > availableBytes - requestedOffset)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(byteLength),
                    "The external memory range exceeds the safe buffer.");
            }

            nint baseAddress = buffer.DangerousGetHandle();
            if (baseAddress == 0 || baseAddress == -1)
            {
                throw new ArgumentException(
                    "The external memory buffer has an invalid address.",
                    nameof(buffer));
            }

            nint address = checked(
                baseAddress + checked((nint)byteOffset));
            // A valid SafeBuffer byte count alone does not prove native address addition cannot wrap.
            _ = checked(unchecked((nuint)address) + byteLength - 1);
            if (unchecked((nuint)address) % Alignment != 0)
            {
                throw new ArgumentException(
                    $"The external memory address must use {Alignment}-byte alignment.",
                    nameof(byteOffset));
            }

            return new NativeSegment(
                address,
                byteLength,
                metricsEpoch: 0,
                ownsNativeMemory: false,
                externalBuffer: buffer,
                budget: null,
                allocationOrdinal: allocationOrdinal,
                backingHistory: null);
        }
        catch
        {
            if (referenceAdded)
            {
                buffer.DangerousRelease();
            }

            throw;
        }
    }

    internal void FreeNow()
    {
        IntPtr pointer = Interlocked.Exchange(ref _pointer, IntPtr.Zero);
        if (pointer == IntPtr.Zero)
        {
            return;
        }

        SafeBuffer? externalBuffer =
            Interlocked.Exchange(ref _externalBuffer, null);
        if (externalBuffer is not null)
        {
            externalBuffer.DangerousRelease();
            return;
        }

        unsafe
        {
            NativeMemory.AlignedFree((void*)pointer);
        }

        _backingHistory?.RecordFree(AllocationByteLength, Volatile.Read(ref _detached) != 0);
        _budget?.Release(AllocationByteLength, _backingHistory?.OwnerId ?? 0,
            allocationOrdinal: _allocationOrdinal);
        NativeMemoryAccounting.RecordFree(AllocationByteLength, Volatile.Read(ref _detached) != 0, _metricsEpoch);
        _budget = null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An emergency finalizer must never let cleanup exceptions terminate the process.")]
    ~NativeSegment()
    {
        // UGG override: UGG3106
        // Why: This finalizer must not throw, because that would end the process; storage not yet freed when an error occurs stays allocated until the process exits.
        try
        {
            FreeNow();
        }
        catch
        {
        }
    }
}

internal sealed class NativeSlab
{
    internal NativeSlab(NativeSegment segment, int capacity, bool containsReferences, long allocationOrdinal)
    {
        Segment = segment;
        Capacity = capacity;
        ContainsReferences = containsReferences;
        AllocationOrdinal = allocationOrdinal;
    }

    internal NativeSegment Segment { get; }

    internal int Capacity { get; }

    internal bool ContainsReferences { get; }

    internal long AllocationOrdinal { get; }

    internal bool HasBeenUsed { get; set; }
}

/// <summary>
/// Owns the managed roots for native pointer-sized handle slots. The native segment
/// is the slot storage; this table is only the GC root side of that representation.
/// </summary>
internal sealed class NativeReferenceRootTable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, object?> _roots = [];
    private readonly Stack<long> _availableIds = [];
    private long _nextId;

    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _roots.Count;
            }
        }
    }

    internal void ReserveForClear(int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotCount);
        // UGG override: UGG3105
        // Why: Clearing no slots returns no ids, so no room has to be reserved.
        if (slotCount == 0)
        {
            return;
        }

        lock (_gate)
        {
            _availableIds.EnsureCapacity(checked(_availableIds.Count + slotCount));
        }
    }

    internal void Set<T>(NativeSegment segment, nuint offsetBytes, T value)
    {
        lock (_gate)
        {
            nuint previousRawId = ReadSlot(segment, offsetBytes);
            long previousId = previousRawId == 0 ? 0 : checked((long)previousRawId);
            _availableIds.EnsureCapacity(checked(_availableIds.Count + (previousId == 0 ? 0 : 1)));
            _roots.EnsureCapacity(checked(_roots.Count + 1));

            bool reusedId = _availableIds.Count != 0;
            long id = reusedId
                ? _availableIds.Peek()
                : checked(_nextId + 1);
            _roots.Add(id, value);
            try
            {
                WriteSlot(segment, offsetBytes, checked((nuint)id));
            }
            catch
            {
                _roots.Remove(id);
                throw;
            }

            if (reusedId)
            {
                _availableIds.Pop();
            }
            else
            {
                _nextId = id;
            }

            if (previousId != 0 && _roots.Remove(previousId))
            {
                _availableIds.Push(previousId);
            }
        }
    }

    internal void SetInitial<T>(
        NativeSegment segment,
        nuint offsetBytes,
        T value)
    {
        lock (_gate)
        {
            if (value is null)
            {
                WriteSlot(segment, offsetBytes, 0);
                return;
            }

            _roots.EnsureCapacity(checked(_roots.Count + 1));
            bool reusedId = _availableIds.Count != 0;
            long id = reusedId
                ? _availableIds.Peek()
                : checked(_nextId + 1);
            _roots.Add(id, value);
            try
            {
                WriteSlot(segment, offsetBytes, checked((nuint)id));
            }
            catch
            {
                _roots.Remove(id);
                throw;
            }

            if (reusedId)
            {
                _availableIds.Pop();
            }
            else
            {
                _nextId = id;
            }
        }
    }

    internal T Get<T>(NativeSegment segment, nuint offsetBytes)
    {
        lock (_gate)
        {
            nuint rawId = ReadSlot(segment, offsetBytes);
            if (rawId == 0)
            {
                // UGG override: UGG4003
                // Why: A zero slot holds no value, so it reads as the default of the element type, which is null for a reference type.
                return default!;
            }

            long id = checked((long)rawId);
            if (!_roots.TryGetValue(id, out object? value))
            {
                throw new InvalidOperationException("The native reference slot has no owner-held root.");
            }

            // UGG override: UGG4002, UGG4003
            // Why: A stored null is returned as the element type's default, which is null for a reference type. The root table stores values as objects, so the cast restores the element type the caller asks for; an incompatible object throws.
            return value is null ? default! : (T)value;
        }
    }

    internal void Clear(NativeSegment segment, nuint offsetBytes)
    {
        lock (_gate)
        {
            _availableIds.EnsureCapacity(checked(_availableIds.Count + 1));
            int roots = _roots.Count;
            ClearLocked(segment, offsetBytes);
            NativeMemoryAccounting.RecordStorageClear((nuint)IntPtr.Size, (nuint)(roots - _roots.Count) * (nuint)IntPtr.Size);
        }
    }

    internal void ClearRange(NativeSegment segment, nuint offsetBytes, int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotCount);
        ValidateSlotRange(offsetBytes, slotCount);
        lock (_gate)
        {
            _availableIds.EnsureCapacity(checked(_availableIds.Count + slotCount));
            int roots = _roots.Count;
            for (int index = 0; index < slotCount; index++)
            {
                ClearLocked(segment, ComputeSlotOffset(offsetBytes, index, slotCount));
            }
            if (slotCount != 0)
            {
                NativeMemoryAccounting.RecordStorageClear((nuint)slotCount * (nuint)IntPtr.Size,
                    (nuint)(roots - _roots.Count) * (nuint)IntPtr.Size);
            }
        }
    }

    internal void ClearRangeReserved(NativeSegment segment, nuint offsetBytes, int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slotCount);
        ValidateSlotRange(offsetBytes, slotCount);
        lock (_gate)
        {
            int roots = _roots.Count;
            for (int index = 0; index < slotCount; index++)
            {
                ClearLocked(segment, ComputeSlotOffset(offsetBytes, index, slotCount));
            }
            if (slotCount != 0)
            {
                NativeMemoryAccounting.RecordStorageClear((nuint)slotCount * (nuint)IntPtr.Size,
                    (nuint)(roots - _roots.Count) * (nuint)IntPtr.Size);
            }
        }
    }

    internal static nuint ComputeSlotOffsetForTest(nuint offsetBytes, int index, int slotCount) =>
        ComputeSlotOffset(offsetBytes, index, slotCount);

    private static void ValidateSlotRange(nuint offsetBytes, int slotCount)
    {
        if (slotCount == 0)
        {
            return;
        }

        _ = ComputeSlotOffset(offsetBytes, checked(slotCount - 1), slotCount);
    }

    internal static nuint ComputeSlotOffset(nuint offsetBytes, int index, int slotCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, slotCount);

        nuint stride = (nuint)IntPtr.Size;
        nuint totalBytes = checked((nuint)slotCount * stride);
        _ = checked(offsetBytes + totalBytes - stride);
        return checked(offsetBytes + checked((nuint)index * stride));
    }

    private void ClearLocked(NativeSegment segment, nuint offsetBytes)
    {
        nuint rawId = ReadSlot(segment, offsetBytes);
        if (rawId == 0)
        {
            return;
        }

        WriteSlot(segment, offsetBytes, 0);
        long id = checked((long)rawId);
        if (_roots.Remove(id))
        {
            _availableIds.Push(id);
        }
    }

    private static nuint ReadSlot(NativeSegment segment, nuint offsetBytes)
    {
        unsafe
        {
            byte* pointer = (byte*)segment.Pointer + checked((nint)offsetBytes);
            // UGG override: UGG4002
            // Why: The slot holds a root table id as a native-sized number, so those untyped bytes are read as nuint.
            return Unsafe.Read<nuint>(pointer);
        }
    }

    private static void WriteSlot(NativeSegment segment, nuint offsetBytes, nuint value)
    {
        unsafe
        {
            byte* pointer = (byte*)segment.Pointer + checked((nint)offsetBytes);
            Unsafe.Write(pointer, value);
        }
    }
}

internal sealed class NativeBumpSegment
{
    internal NativeBumpSegment(NativeSegment segment, long allocationOrdinal)
    {
        Segment = segment;
        HighCursor = segment.ByteLength;
        AllocationOrdinal = allocationOrdinal;
    }

    internal NativeSegment Segment { get; }

    internal nuint LowCursor { get; set; }

    internal nuint HighCursor { get; set; }

    internal long AllocationOrdinal { get; }

    internal long ReclaimedScopeEpoch { get; set; }

    internal bool IsArenaFastSegment { get; set; }

    internal bool IsArenaTransferSegment { get; set; }

    internal bool ContainsReferenceRoots { get; set; }

    internal nuint ReclaimedRangeStart { get; set; }

    internal nuint ReclaimedRangeEnd { get; set; }

    internal long PendingScopeEpoch { get; set; } = -1;

    internal nuint PendingScopeRangeStart { get; set; }

    internal nuint PendingScopeRangeEnd { get; set; }

    internal bool IsCompletelyIdle => LowCursor == 0 && HighCursor == Segment.ByteLength;

    internal void BeginPendingScopeRange(long scopeEpoch, nuint start, nuint end)
    {
        PendingScopeEpoch = scopeEpoch;
        PendingScopeRangeStart = start;
        PendingScopeRangeEnd = end;
    }

    internal void ExtendPendingScopeRange(nuint start)
    {
        if (start < PendingScopeRangeStart)
        {
            PendingScopeRangeStart = start;
        }
    }

    internal void ClearPendingScopeRange()
    {
        PendingScopeEpoch = -1;
        PendingScopeRangeStart = 0;
        PendingScopeRangeEnd = 0;
    }

    internal void MarkReclaimedRange(long scopeEpoch, nuint start, nuint end)
    {
        if (end <= start)
        {
            return;
        }

        ReclaimedScopeEpoch = scopeEpoch;
        ReclaimedRangeStart = start;
        ReclaimedRangeEnd = end;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal nuint ReclaimedOverlap(nuint offset, nuint length, long scopeEpoch)
    {
        if (scopeEpoch != ReclaimedScopeEpoch || length == 0)
        {
            return 0;
        }

        nuint end = checked(offset + length);
        nuint start = offset > ReclaimedRangeStart ? offset : ReclaimedRangeStart;
        nuint overlapEnd = end < ReclaimedRangeEnd ? end : ReclaimedRangeEnd;
        return overlapEnd > start ? overlapEnd - start : 0;
    }
}

internal sealed class NativeAllocation
{
    private long _id;
    private long _scopeEpoch;
    private int _lifecycle;

    internal NativeAllocation(
        NativeGeneration generationState,
        long id,
        NativeSlab? slab,
        NativeBumpSegment? bumpSegment,
        nuint offsetBytes,
        int length,
        int capacity,
        nuint storageBytes,
        NativeReferenceRootTable? referenceRoots,
        bool scoped,
        long scopeEpoch)
    {
        Self = this;
        GenerationState = generationState;
        Reset(id, slab, bumpSegment, offsetBytes, length, capacity, storageBytes, referenceRoots, scoped, scopeEpoch);
    }

    // A view of values with references locates its record through a ref to
    // this field; see NativeLeaseView.
    internal NativeAllocation Self;

    internal NativeGeneration GenerationState { get; }

    internal long Id => Volatile.Read(ref _id);

    internal NativeSlab? Slab { get; private set; }

    internal NativeBumpSegment? BumpSegment { get; private set; }

    internal NativeSegment? Segment => Slab?.Segment ?? BumpSegment?.Segment;

    internal nuint OffsetBytes { get; private set; }

    internal int Length { get; private set; }

    internal int Capacity { get; private set; }

    internal nuint StorageBytes { get; private set; }

    internal NativeReferenceRootTable? ReferenceRoots { get; private set; }

    internal bool IsScoped { get; private set; }

    internal long ScopeEpoch => Volatile.Read(ref _scopeEpoch);

    internal void SetScopeEpochForTest(long value) =>
        Volatile.Write(ref _scopeEpoch, value);

    internal NativeAllocationLifecycle Lifecycle
    {
        get => (NativeAllocationLifecycle)Volatile.Read(ref _lifecycle);
        set => Volatile.Write(ref _lifecycle, (int)value);
    }

    internal bool TryTransitionLifecycle(
        NativeAllocationLifecycle expected,
        NativeAllocationLifecycle next) =>
        Interlocked.CompareExchange(
            ref _lifecycle,
            (int)next,
            (int)expected) == (int)expected;

    private int _operationAdmission;

    internal int ActiveOperations =>
        NativeOperationAdmission.Count(ref _operationAdmission);

    internal int InitializedLength { get; set; }

    // The thread cache that holds this record, free or leased; see NativePoolThreadCache.
    internal NativePoolThreadCache? CacheOwner;

    // The record's index in its cache's leased set or transfer list.
    internal int CacheSlot;

    // The cache whose transfer list holds this transferable lease. Unlike
    // CacheOwner it does not make the record owner-thread only.
    internal NativePoolThreadCache? TransferOwner;

    // Only the owning thread touches a cached record's admission until a fold.
    internal void EnterOwnerOperation() => _operationAdmission++;

    internal void ExitOwnerOperation() => _operationAdmission--;

    // The storage address of a slab record, set when the record gets its slab
    // (Reset): a cached rent reaches its storage in one load. A slab's segment
    // keeps its pointer until it is freed or detached, and both first revoke
    // every thread cache, so no cached record uses an address after that. The
    // lease's admitted operations keep the slab alive while they use it.
    internal nint CachedAddress;

    internal bool HasNoOwnerOperations => _operationAdmission == 0;

    // Re-rents a record its thread cache already holds: the slab, offset,
    // capacity, reference roots and scope flag are those of its last cached rent.
    // Cached records are never scoped, and only a scoped record's epoch is ever
    // compared, so the epoch is left as it is. A filled rent publishes the
    // record active here: no other thread holds its new id, and a revoker waits
    // for the rent's busy window to close.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ResetCached(long id, int length, nuint storageBytes, NativeAllocationLifecycle lifecycle)
    {
        Volatile.Write(ref _id, 0);
        Length = length;
        StorageBytes = storageBytes;
        Lifecycle = lifecycle;
        NativeOperationAdmission.Reset(ref _operationAdmission);
        InitializedLength = 0;
        Volatile.Write(ref _id, id);
    }

    // ResetCached for a record taken from its cache's free list (TakeFree), which
    // skips two stores the other sources need:
    // - The zero first written to _id hides a half-reset record from a reader on
    //   another thread. Id is read by the owner's own handle checks (this
    //   thread, in order), by a fold (after the owner left its window), by the
    //   transferable-lease checks (TryEnterTransferOperation,
    //   TryEnterCachedTransferOperation) and by IsDirectHandleActive. The last
    //   lease of a free record was an ordinary one (a record that was
    //   transferable gets a fresh id through ResetCached before it joins the
    //   free list), so only this thread held that id; ids are never reused, so
    //   a stale transfer's id matches neither the old id nor the new one.
    // - The admission reset: a record joins the free list through a return that
    //   checked HasNoOwnerOperations (TryReturnCachedLease,
    //   ExitCachedOperationAndReturn) or an aborted initializer, which no
    //   operation can enter; afterwards an owner operation needs Lifecycle
    //   Active and a matching id, so the count is still zero. A stale copy on
    //   another thread racing a return and a rent between its two checks is the
    //   contrived case Reset's comment already accepts.
    // StorageBytes stays: returns, folds and transfers read it, and a free
    // record's length need not equal the new one.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ResetFree(long id, int length, nuint storageBytes, NativeAllocationLifecycle lifecycle)
    {
        Length = length;
        StorageBytes = storageBytes;
        Lifecycle = lifecycle;
        InitializedLength = 0;
        Volatile.Write(ref _id, id);
    }

    internal void Reset(
        long id,
        NativeSlab? slab,
        NativeBumpSegment? bumpSegment,
        nuint offsetBytes,
        int length,
        int capacity,
        nuint storageBytes,
        NativeReferenceRootTable? referenceRoots,
        bool scoped,
        long scopeEpoch)
    {
        Volatile.Write(ref _id, 0);
        Slab = slab;
        CachedAddress = slab is null ? 0 : slab.Segment.Pointer + (nint)offsetBytes;
        BumpSegment = bumpSegment;
        OffsetBytes = offsetBytes;
        Length = length;
        Capacity = capacity;
        StorageBytes = storageBytes;
        ReferenceRoots = referenceRoots;
        IsScoped = scoped;
        Volatile.Write(ref _scopeEpoch, scopeEpoch);
        Lifecycle = NativeAllocationLifecycle.Active;
        // A blind reset. A stale copy of the record's previous lease that the
        // closed admission refuses takes its increment back right after making
        // it. If the record is returned and rented again in between, this reset
        // erases the increment, the decrement wraps the count, and the new
        // lease's operations and its return are then refused. That takes a
        // returned lease used on another thread and a preemption between two
        // adjacent instructions, and it shares no memory; clearing only the
        // closed bit here would put an atomic on every rent.
        NativeOperationAdmission.Reset(ref _operationAdmission);
        InitializedLength = 0;
        Volatile.Write(ref _id, id);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryEnterOperation() =>
        NativeOperationAdmission.TryEnter(ref _operationAdmission);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ExitOperation() =>
        NativeOperationAdmission.Exit(ref _operationAdmission);

    internal int CloseOperationAdmission() =>
        NativeOperationAdmission.Close(ref _operationAdmission);

    internal void OpenOperationAdmission() =>
        NativeOperationAdmission.Open(ref _operationAdmission);

    internal T GetValue<T>(int index)
    {
        if (ReferenceRoots is not null)
        {
            return ReferenceRoots.Get<T>(
                Segment ?? throw new InvalidOperationException("A reference allocation has no native segment."),
                NativeReferenceRootTable.ComputeSlotOffset(
                    OffsetBytes,
                    index,
                    checked((int)(StorageBytes / (nuint)IntPtr.Size))));
        }

        if (Length == 0 || Segment is null)
        {
            // UGG override: UGG4003
            // Why: An allocation without elements or storage has nothing to read, so the element type's default is returned.
            return default!;
        }

        unsafe
        {
            byte* pointer = (byte*)Segment.Pointer + checked((nint)OffsetBytes);
            // UGG override: UGG4002
            // Why: The allocation is untyped native memory, so the element is read from its address as the type the caller asks for.
            return Unsafe.Read<T>(pointer + checked(index * Unsafe.SizeOf<T>()));
        }
    }

    internal Span<T> AsSpan<T>()
    {
        if (NativeTypeLayout.ContainsReferences<T>())
        {
            throw new NotSupportedException("A direct span view is available only for value storage without managed references.");
        }

        if (Length == 0)
        {
            return Span<T>.Empty;
        }

        NativeSegment segment = Segment ?? throw new InvalidOperationException("The allocation has no native segment.");
        unsafe
        {
            // UGG override: UGG4002
            // Why: The allocation records only an address, so it is viewed here as the element type the caller asks for.
            ref T first = ref Unsafe.AsRef<T>((void*)((byte*)segment.Pointer + checked((nint)OffsetBytes)));
            return MemoryMarshal.CreateSpan(ref first, Length);
        }
    }

    internal Span<T> AsCapacitySpan<T>()
    {
        if (NativeTypeLayout.ContainsReferences<T>())
        {
            throw new NotSupportedException(
                "A direct capacity span requires value storage without managed references.");
        }

        if (Capacity == 0)
        {
            return Span<T>.Empty;
        }

        NativeSegment segment = Segment
            ?? throw new InvalidOperationException(
                "The allocation has no native segment.");
        unsafe
        {
            // UGG override: UGG4002
            // Why: The allocation records only an address, so it is viewed here as the element type the caller asks for.
            ref T first = ref Unsafe.AsRef<T>(
                (void*)((byte*)segment.Pointer
                    + checked((nint)OffsetBytes)));
            return MemoryMarshal.CreateSpan(ref first, Capacity);
        }
    }

    internal void SetValue<T>(int index, T value)
    {
        if (ReferenceRoots is not null)
        {
            ReferenceRoots.Set(
                Segment ?? throw new InvalidOperationException("A reference allocation has no native segment."),
                NativeReferenceRootTable.ComputeSlotOffset(
                    OffsetBytes,
                    index,
                    checked((int)(StorageBytes / (nuint)IntPtr.Size))),
                value);
            return;
        }

        // UGG override: UGG3105
        // Why: An allocation without elements or storage has nowhere to write, so the value is not stored.
        if (Length == 0 || Segment is null)
        {
            return;
        }

        unsafe
        {
            byte* pointer = (byte*)Segment.Pointer + checked((nint)OffsetBytes);
            Unsafe.Write(pointer + checked(index * Unsafe.SizeOf<T>()), value);
        }
    }

    internal void SetInitialValue<T>(int index, T value)
    {
        if (ReferenceRoots is not null)
        {
            ReferenceRoots.SetInitial(
                Segment ?? throw new InvalidOperationException("A reference allocation has no native segment."),
                NativeReferenceRootTable.ComputeSlotOffset(
                    OffsetBytes,
                    index,
                    checked((int)(StorageBytes / (nuint)IntPtr.Size))),
                value);
            return;
        }

        SetValue(index, value);
    }

    internal void ClearInitializedReferences()
    {
        if (ReferenceRoots is null
            || Segment is null
            || InitializedLength == 0)
        {
            return;
        }

        ReferenceRoots.ClearRange(
            Segment,
            OffsetBytes,
            InitializedLength);
    }

    internal void ClearValues(bool reservedRootCapacity = false)
    {
        if (ReferenceRoots is not null && Segment is not null && StorageBytes != 0)
        {
            int slotCount = checked((int)(StorageBytes / (nuint)IntPtr.Size));
            if (reservedRootCapacity)
            {
                ReferenceRoots.ClearRangeReserved(Segment, OffsetBytes, slotCount);
            }
            else
            {
                ReferenceRoots.ClearRange(Segment, OffsetBytes, slotCount);
            }

            return;
        }

        if (StorageBytes == 0 || Segment is null)
        {
            return;
        }

        unsafe
        {
            NativeStorageClear.Clear(
                (IntPtr)((byte*)Segment.Pointer + checked((nint)OffsetBytes)),
                StorageBytes);
        }
    }

    internal void Fill<T>(T value)
    {
        FillFrom(0, value);
    }

    internal void FillFrom<T>(int start, T value)
    {
        if (start == Length)
        {
            return;
        }

        if (ReferenceRoots is null)
        {
            AsSpan<T>()[start..].Fill(value);
            return;
        }

        for (int index = start; index < Length; index++)
        {
            SetValue(index, value);
        }
    }

    internal void CopyFrom<T>(ReadOnlySpan<T> source)
    {
        CopyFrom(0, source);
    }

    internal void CopyFrom<T>(
        int start,
        ReadOnlySpan<T> source)
    {
        // UGG override: UGG3105
        // Why: An empty source copies nothing, so the storage is left untouched.
        if (source.IsEmpty)
        {
            return;
        }

        if (ReferenceRoots is null)
        {
            Span<T> copyTarget = AsSpan<T>()[start..];
            source.CopyTo(copyTarget);
            NativeMemoryAccounting.RecordCopiedRange(source, copyTarget);
            return;
        }

        for (int index = 0; index < source.Length; index++)
        {
            SetValue(start + index, source[index]);
        }
    }

    internal void CopyTo<T>(Span<T> destination)
    {
        if (ReferenceRoots is null)
        {
            ReadOnlySpan<T> copySource = AsSpan<T>()[..Length];
            copySource.CopyTo(destination);
            NativeMemoryAccounting.RecordCopiedRange(copySource, destination);
            return;
        }
        for (int index = 0; index < Length; index++)
        {
            destination[index] = GetValue<T>(index);
        }
    }
}

[StructLayout(LayoutKind.Explicit, Size = 64)]
internal struct NativeArenaTransferBatchSlot
{
    [FieldOffset(0)]
    internal long State;
}

internal enum NativeArenaTransferBatchTransition
{
    Success,
    Stale,
    InUse
}

internal readonly record struct NativeArenaTransferBatchReservation(
    NativeArenaTransferBatchState State,
    int SlotIndex,
    long Authority,
    IntPtr Pointer,
    int Length);

internal sealed class NativeArenaTransferBatchState
{
    private const long LifecycleMask = 3;
    private const int OperationShift = 22;
    private const long OperationUnit = 1L << OperationShift;
    private const long OperationMask = 0x3FFL << OperationShift;
    private const long MutableMask = LifecycleMask | OperationMask;
    private readonly NativeArenaTransferBatchSlot[] _slots;
    private readonly IntPtr _basePointer;
    private readonly nuint _stride;
    private int _valid = 1;

    internal NativeArenaTransferBatchState(
        NativeOwnerKernel owner,
        NativeGeneration generation,
        NativeBumpSegment? segment,
        IntPtr basePointer,
        NativeArenaTransferBatchSlot[] slots,
        int length,
        nuint storageBytes,
        nuint stride)
    {
        Owner = owner;
        Generation = generation;
        Segment = segment;
        _basePointer = basePointer;
        Length = length;
        StorageBytes = storageBytes;
        _stride = stride;
        _slots = slots;
        for (int index = 0; index < slots.Length; index++)
        {
            _slots[index].State = PackState(
                index,
                version: 0,
                NativeAllocationLifecycle.Returned);
        }
    }

    internal NativeOwnerKernel Owner { get; }

    internal NativeGeneration Generation { get; }

    internal NativeBumpSegment? Segment { get; }

    internal int Count => _slots.Length;

    internal int Length { get; }

    internal nuint StorageBytes { get; }

    internal bool IsValid => Volatile.Read(ref _valid) != 0;

    internal bool HasInitializer
    {
        get
        {
            foreach (ref NativeArenaTransferBatchSlot indexValue in _slots.AsSpan())
            {
                if (ReadLifecycle(ref indexValue)
                    == NativeAllocationLifecycle.Initializing)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal int OperationCount
    {
        get
        {
            int count = 0;
            foreach (ref NativeArenaTransferBatchSlot indexValue in _slots.AsSpan())
            {
                count = checked(
                    count + GetOperationCount(
                        Volatile.Read(ref indexValue.State)));
            }

            return count;
        }
    }

    internal bool HasOperation => OperationCount != 0;

    internal int CountActiveRecords()
    {
        int count = 0;
        foreach (ref NativeArenaTransferBatchSlot indexValue in _slots.AsSpan())
        {
            if (ReadLifecycle(ref indexValue)
                != NativeAllocationLifecycle.Returned)
            {
                count++;
            }
        }

        return count;
    }

    internal int CountInitializersForObservation()
    {
        int count = 0;
        foreach (ref NativeArenaTransferBatchSlot slot in _slots.AsSpan())
        {
            if (ReadLifecycle(ref slot) == NativeAllocationLifecycle.Initializing)
            {
                count = checked(count + 1);
            }
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryBeginInitialization(
        int slotIndex,
        out long authority)
    {
        ref NativeArenaTransferBatchSlot slot =
            ref GetSlot(slotIndex);
        long observed = Volatile.Read(ref slot.State);
        if (GetLifecycle(observed)
                != NativeAllocationLifecycle.Returned)
        {
            authority = GetAuthority(observed);
            return false;
        }

        authority = AdvanceAuthority(slotIndex, observed);
        long initializing = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Initializing);
        Volatile.Write(ref slot.State, initializing);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryPublishInitialization(
        int slotIndex,
        long authority)
    {
        ref NativeArenaTransferBatchSlot slot =
            ref GetSlot(slotIndex);
        long initializing = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Initializing);
        if (!IsValid
            || Volatile.Read(ref slot.State) != initializing)
        {
            AbortInitialization(slotIndex, authority);
            return false;
        }

        long active = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Active);
        Volatile.Write(ref slot.State, active);
        if (IsValid)
        {
            return true;
        }

        Interlocked.CompareExchange(
            ref slot.State,
            AddLifecycle(
                authority,
                NativeAllocationLifecycle.Returned),
            active);
        return false;
    }

    internal void AbortInitialization(
        int slotIndex,
        long authority)
    {
        ref NativeArenaTransferBatchSlot slot =
            ref GetSlot(slotIndex);
        Interlocked.CompareExchange(
            ref slot.State,
            AddLifecycle(
                authority,
                NativeAllocationLifecycle.Returned),
            AddLifecycle(
                authority,
                NativeAllocationLifecycle.Initializing));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryEnterOperation(
        int slotIndex,
        long authority)
    {
        ref long state = ref GetSlot(slotIndex).State;
        long active = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Active);
        long entered = Interlocked.Add(
            ref state,
            OperationUnit);
        int operationCount = GetOperationCount(entered);
        if (operationCount == 0)
        {
            Interlocked.Add(ref state, -OperationUnit);
            throw new InvalidOperationException(
                "The fixed transfer slot operation count reached its limit.");
        }

        if (ClearOperationCount(entered) == active)
        {
            return true;
        }

        _ = ExitOperation(slotIndex);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ExitOperation(int slotIndex)
    {
        ref long state = ref GetSlot(slotIndex).State;
        long exited = Interlocked.Add(
            ref state,
            -OperationUnit);
        int count = GetOperationCount(exited);
        if (count == 0x3FF)
        {
            Interlocked.Add(ref state, OperationUnit);
            throw new InvalidOperationException(
                "The fixed transfer slot operation count is already zero.");
        }

        return count;
    }

    internal NativeArenaTransferBatchTransition TryMove(
        int slotIndex,
        long authority,
        out long nextAuthority)
    {
        ref NativeArenaTransferBatchSlot slot =
            ref GetSlot(slotIndex);
        long active = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Active);
        nextAuthority = authority;
        long observed = Volatile.Read(ref slot.State);
        if (ClearOperationCount(observed) != active)
        {
            return NativeArenaTransferBatchTransition.Stale;
        }

        if (GetOperationCount(observed) != 0)
        {
            return NativeArenaTransferBatchTransition.InUse;
        }

        nextAuthority = AdvanceAuthority(slotIndex, authority);
        if (Interlocked.CompareExchange(
                ref slot.State,
                AddLifecycle(
                    nextAuthority,
                    NativeAllocationLifecycle.Active),
                active) == active)
        {
            return NativeArenaTransferBatchTransition.Success;
        }

        observed = Volatile.Read(ref slot.State);
        if (ClearOperationCount(observed) == active
            && GetOperationCount(observed) != 0)
        {
            return NativeArenaTransferBatchTransition.InUse;
        }

        return NativeArenaTransferBatchTransition.Stale;
    }

    internal NativeArenaTransferBatchTransition TryReturn(
        int slotIndex,
        long authority)
    {
        ref NativeArenaTransferBatchSlot slot =
            ref GetSlot(slotIndex);
        long active = AddLifecycle(
            authority,
            NativeAllocationLifecycle.Active);
        long observed = Volatile.Read(ref slot.State);
        if (ClearOperationCount(observed) != active)
        {
            return NativeArenaTransferBatchTransition.Stale;
        }

        if (GetOperationCount(observed) != 0)
        {
            return NativeArenaTransferBatchTransition.InUse;
        }

        if (Interlocked.CompareExchange(
                ref slot.State,
                AddLifecycle(
                    authority,
                    NativeAllocationLifecycle.Returned),
                active) == active)
        {
            NativeOwnerKernel.RecordPayloadReturn(Generation, checked((long)StorageBytes), scoped: false);
            return NativeArenaTransferBatchTransition.Success;
        }

        observed = Volatile.Read(ref slot.State);
        if (ClearOperationCount(observed) == active
            && GetOperationCount(observed) != 0)
        {
            return NativeArenaTransferBatchTransition.InUse;
        }

        return NativeArenaTransferBatchTransition.Stale;
    }

    internal int ActiveOperations(int slotIndex) =>
        GetOperationCount(
            Volatile.Read(ref GetSlot(slotIndex).State));

    internal long Authority(int slotIndex) =>
        GetAuthority(Volatile.Read(ref GetSlot(slotIndex).State));

    internal IntPtr GetPointer(int slotIndex)
    {
        _ = GetSlot(slotIndex);
        return StorageBytes == 0
            ? IntPtr.Zero
            : NativeOwnerKernel.AddArenaTransferPointer(
                _basePointer,
                checked(_stride * (nuint)(uint)slotIndex));
    }

    internal void Invalidate()
    {
        Volatile.Write(ref _valid, 0);
        foreach (ref NativeArenaTransferBatchSlot indexValue in _slots.AsSpan())
        {
            ref NativeArenaTransferBatchSlot slot =
                ref indexValue;
            while (true)
            {
                long observed = Volatile.Read(ref slot.State);
                long returned = (observed & ~LifecycleMask)
                    | (long)NativeAllocationLifecycle.Returned;
                if (observed == returned
                    || Interlocked.CompareExchange(
                        ref slot.State,
                        returned,
                        observed) == observed)
                {
                    break;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref NativeArenaTransferBatchSlot GetSlot(int slotIndex)
    {
        if ((uint)slotIndex >= (uint)_slots.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        return ref _slots[slotIndex];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSlotActive(
        ref NativeArenaTransferBatchSlot slot,
        long authority) =>
        IsValid
        && ClearOperationCount(Volatile.Read(ref slot.State))
            == AddLifecycle(
                authority,
                NativeAllocationLifecycle.Active);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeAllocationLifecycle ReadLifecycle(
        ref NativeArenaTransferBatchSlot slot) =>
        GetLifecycle(Volatile.Read(ref slot.State));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeAllocationLifecycle GetLifecycle(long state) =>
        (NativeAllocationLifecycle)(state & LifecycleMask);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long GetAuthority(long state) =>
        state & ~MutableMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ClearOperationCount(long state) =>
        state & ~OperationMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetOperationCount(long state) =>
        (int)((state & OperationMask) >> OperationShift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long AddLifecycle(
        long authority,
        NativeAllocationLifecycle lifecycle) =>
        authority | (long)lifecycle;

    private static long PackState(
        int slotIndex,
        int version,
        NativeAllocationLifecycle lifecycle)
    {
        uint storedIndex = checked((uint)(slotIndex + 1));
        if (storedIndex > 0x000FFFFFU)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        long authority = long.MinValue
            | ((long)(uint)version << 32)
            | ((long)storedIndex << 2);
        return AddLifecycle(authority, lifecycle);
    }

    private static long AdvanceAuthority(
        int slotIndex,
        long authority)
    {
        uint packedVersion = authority == 0
            ? 0
            : unchecked((uint)((ulong)authority >> 32));
        // UGG override: UGG7001
        // Why: The lower 31 bits hold the version.
        int currentVersion = unchecked(
            (int)(packedVersion & 0x7FFFFFFFU));
        int version = checked(currentVersion + 1);
        return GetAuthority(PackState(
            slotIndex,
            version,
            NativeAllocationLifecycle.Initializing));
    }
}

internal sealed class NativeGenerationOwner : INativeFinalizationTarget
{
    private readonly Lock _gate = new();
    private List<NativeSegment>? _segments = [];
    private long _payloadCapacityBytes;
    private int _released;
    private int _detached;
    private readonly long _metricsEpoch;
    private NativeMemoryBudget? _traceBudget;
    private readonly long _ownerId;

    internal NativeGenerationOwner(long generation, NativeMemoryBudget? budget, long ownerId)
    {
        Generation = generation;
        _metricsEpoch = NativeMemoryAccounting.CurrentMetricsEpoch;
        _traceBudget = budget is { TraceEnabled: true } ? budget : null;
        _ownerId = ownerId;
        // A generation per release: its emergency finalizer is a guard from
        // the thread, not a finalizable allocation; see NativeFinalizationGuard.
        _guard = NativeFinalizationGuard.Rent(NativeThreadState.Current, this);
    }

    private NativeFinalizationGuard? _guard;

    internal long Generation { get; }

    internal long MetricsEpoch => _metricsEpoch;

    internal void AddSegment(NativeSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        lock (_gate)
        {
            if (Volatile.Read(ref _released) != 0 || _segments is null)
            {
                segment.FreeNow();
                throw new InvalidOperationException("The native generation owner has already been released.");
            }

            // Publication gauges are bounded by these disjoint reserved ranges.
            // Reject unrepresentable owned/borrowed aggregate capacity before
            // any initializer can consume it, without a hot reservation ledger.
            long capacityBytes = checked(_payloadCapacityBytes + checked((long)segment.ByteLength));
            _segments.Add(segment);
            _payloadCapacityBytes = capacityBytes;
        }
    }

    internal void PrepareAddSegmentCapacity(int additionalSegments)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(additionalSegments);
        lock (_gate)
        {
            if (Volatile.Read(ref _released) != 0 || _segments is null)
            {
                throw new InvalidOperationException("The native generation owner has already been released.");
            }

            _segments.EnsureCapacity(checked(_segments.Count + additionalSegments));
        }
    }

    internal int SegmentListCapacityForTest()
    {
        lock (_gate)
        {
            return _segments?.Capacity ?? 0;
        }
    }

    internal void RemoveSegment(NativeSegment segment)
    {
        lock (_gate)
        {
            if (_segments?.Remove(segment) == true)
            {
                _payloadCapacityBytes -= checked((long)segment.ByteLength);
            }
        }
    }

    internal void Detach()
    {
        if (Volatile.Read(ref _released) != 0 || Interlocked.Exchange(ref _detached, 1) != 0)
        {
            return;
        }

        nuint detachedBytes = 0;
        NativeMemoryBudget? traceBudget;
        lock (_gate)
        {
            if (_segments is null)
            {
                return;
            }

            traceBudget = _traceBudget;

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeSegment segment in _segments)
            {
                if (segment.MarkDetached())
                {
                    if (traceBudget is not null)
                    {
                        detachedBytes += segment.AllocationByteLength;
                    }
                    NativeMemoryAccounting.RecordDetachedBytes(
                        segment.AllocationByteLength,
                        segment.MetricsEpoch);
                }
            }
#pragma warning restore HLQ012
        }

        NativeMemoryAccounting.RecordDetachedGeneration(_metricsEpoch);
        traceBudget?.RecordGenerationTransition(
            NativeMemoryTraceKind.GenerationDetached, _ownerId, Generation, detachedBytes);
    }

    internal void ReleaseToNative() => Release(fromFinalizer: false);

    // A guard that is being finalized is no longer registered: it is never
    // handed back for another owner.
    void INativeFinalizationTarget.FinalizeNativeStorage() => Release(fromFinalizer: true);

    private void Release(bool fromFinalizer)
    {
        nuint releasedBytes = 0;
        NativeMemoryBudget? traceBudget;
        lock (_gate)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            List<NativeSegment>? segments = _segments;
            _segments = null;
            _payloadCapacityBytes = 0;
            traceBudget = _traceBudget;
            _traceBudget = null;
            if (segments is not null)
            {
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
                foreach (NativeSegment segment in segments)
                {
                    if (traceBudget is not null && segment.Pointer != IntPtr.Zero)
                    {
                        releasedBytes += segment.AllocationByteLength;
                    }
                    segment.FreeNow();
                }
#pragma warning restore HLQ012
            }
        }

        traceBudget?.RecordGenerationTransition(
            NativeMemoryTraceKind.GenerationReleased, _ownerId, Generation, releasedBytes);
        NativeFinalizationGuard? guard = _guard;
        _guard = null;
        if (!fromFinalizer)
        {
            guard?.Release(NativeThreadState.Current);
        }
    }
}

internal sealed class NativeAllocationTable :
    IEnumerable<NativeAllocation>
{
    private long _singleKey;
    private NativeAllocation? _singleValue;
    private Dictionary<long, NativeAllocation>? _many;

    // UGG override: UGG7001
    // Why: A single value is kept without a dictionary, so the count is then zero or one.
    internal int Count => _many?.Count
        ?? (_singleValue is null ? 0 : 1);

    internal NativeAllocationTable Values => this;

    internal void EnsureCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        if (_many is not null)
        {
            _many.EnsureCapacity(capacity);
            return;
        }

        // UGG override: UGG7001
        // Why: One value fits in the single fields, so a capacity of zero or one needs no dictionary.
        if (capacity <= 1)
        {
            return;
        }

        var many = new Dictionary<long, NativeAllocation>(capacity);
        if (_singleValue is not null)
        {
            many.Add(_singleKey, _singleValue);
            _singleKey = 0;
            _singleValue = null;
        }

        _many = many;
    }

    internal void Add(
        long key,
        NativeAllocation value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_many is not null)
        {
            _many.Add(key, value);
            return;
        }

        if (_singleValue is null)
        {
            _singleKey = key;
            _singleValue = value;
            return;
        }

        if (_singleKey == key)
        {
            throw new ArgumentException(
                "An allocation with the same ID is already active.",
                nameof(key));
        }

        EnsureCapacity(2);
        // UGG override: UGG4003
        // Why: Ensuring room for two entries just above creates the dictionary when it is missing.
        _many!.Add(key, value);
    }

    internal bool TryGetValue(
        long key,
        out NativeAllocation value)
    {
        if (_many is not null)
        {
            bool found = _many.TryGetValue(
                key,
                out NativeAllocation? foundValue);
            // UGG override: UGG4003
            // Why: This value is null whenever the key is missing, so no exception may be thrown here.
            value = foundValue!;
            return found;
        }

        if (_singleValue is not null
            && _singleKey == key)
        {
            value = _singleValue;
            return true;
        }

        // UGG override: UGG4003
        // Why: The key was not found, so the method returns false and the output value must not be used.
        value = null!;
        return false;
    }

    internal bool Remove(long key)
    {
        if (_many is null)
        {
            if (_singleValue is null
                || _singleKey != key)
            {
                return false;
            }

            _singleKey = 0;
            _singleValue = null;
            return true;
        }

        bool removed = _many.Remove(key);
        if (!removed)
        {
            return false;
        }

        // UGG override: UGG7001
        // Why: With more than one value left the dictionary stays; otherwise the single fields take over.
        if (_many.Count > 1)
        {
            return true;
        }

        if (_many.Count == 1)
        {
            foreach ((long remainingKey, NativeAllocation remainingValue)
                in _many)
            {
                _singleKey = remainingKey;
                _singleValue = remainingValue;
            }
        }

        _many = null;
        return true;
    }

    internal void Clear()
    {
        _many = null;
        _singleKey = 0;
        _singleValue = null;
    }

    public Enumerator GetEnumerator() =>
        new(_singleValue, _many);

    IEnumerator<NativeAllocation>
        IEnumerable<NativeAllocation>.GetEnumerator() =>
        GetEnumerator();

    System.Collections.IEnumerator
        System.Collections.IEnumerable.GetEnumerator() =>
        GetEnumerator();

    internal struct Enumerator : IEnumerator<NativeAllocation>
    {
        private readonly NativeAllocation? _single;
        private Dictionary<long, NativeAllocation>.Enumerator _many;
        private readonly bool _hasMany;
        private bool _singleRead;

        internal Enumerator(
            NativeAllocation? single,
            Dictionary<long, NativeAllocation>? many)
        {
            _single = single;
            _many = many?.GetEnumerator() ?? default;
            _hasMany = many is not null;
            _singleRead = false;
            // UGG override: UGG4003
            // Why: The enumerator has no current value before the first MoveNext call.
            Current = null!;
        }

        public NativeAllocation Current { get; private set; }

        object System.Collections.IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_hasMany)
            {
                if (!_many.MoveNext())
                {
                    // UGG override: UGG4003
                    // Why: The enumeration has ended, so there is no current value to keep referenced.
                    Current = null!;
                    return false;
                }

                Current = _many.Current.Value;
                return true;
            }

            if (_singleRead || _single is null)
            {
                // UGG override: UGG4003
                // Why: The enumeration has ended, so there is no current value to keep referenced.
                Current = null!;
                return false;
            }

            _singleRead = true;
            Current = _single;
            return true;
        }

        public void Reset() =>
            throw new NotSupportedException();

        public void Dispose()
        {
            if (_hasMany)
            {
                _many.Dispose();
            }
        }
    }
}

internal sealed class NativeGeneration
{
    private long _scopeEpoch;
    private int _memoryDetached;
    private int _initializationsInProgress;
    // The threads with a single locked-path initializer in progress, and whether
    // it is scoped: a nested initializer on such a thread is refused, other
    // threads' are admitted. Changed under the owner lock.
    private List<(int Thread, bool Scoped)>? _lockedInitializers;
    private NativeArenaTransferBatchState[]
        _arenaTransferBatchSnapshot = [];

    internal NativeGeneration(long number, NativeMemoryBudget? budget, NativeOwnerKernel kernel)
    {
        Number = number;
        Kernel = kernel;
        Owner = new NativeGenerationOwner(number, budget, kernel.Id);
    }

    // The kernel whose generation this is: a lease handle reaches it from its
    // record on the paths that are not the cached fast path.
    internal NativeOwnerKernel Kernel { get; }

    internal long Number { get; }

    internal NativeGenerationOwner Owner { get; }

    internal NativeAllocationTable Allocations { get; } = new();

    // Ordinary leases reuse these records after an individual return.
    internal List<NativeAllocation> ReusableAllocations { get; } = [];

    internal NativeReferenceRootTable ReferenceRoots { get; } = new();

    internal List<NativeSlab> Slabs { get; } = [];

    internal NativeAvailableSlabs AvailableSlabs { get; } = new();

    internal NativeAllocation? HotPoolAllocation { get; set; }

    internal List<NativeBumpSegment> BumpSegments { get; } = [];

    internal int OrdinaryBumpTraversalIndex { get; set; }

    internal int ScopedBumpTraversalIndex { get; set; } = -1;

    private int _operationAdmission;

    internal int ActiveOperations =>
        NativeOperationAdmission.Count(ref _operationAdmission);

    internal int LeaseReturnsInProgress { get; set; }

    internal int InitializationsInProgress
    {
        get => Volatile.Read(
            ref _initializationsInProgress);
        set => Volatile.Write(
            ref _initializationsInProgress,
            value);
    }

    internal void BeginInitialization() =>
        Interlocked.Increment(
            ref _initializationsInProgress);

    internal void AddInitializations(int count) =>
        Interlocked.Add(ref _initializationsInProgress, count);

    internal void AddOperations(int count) =>
        Interlocked.Add(ref _operationAdmission, count);

    internal void EndInitialization()
    {
        int remaining = Interlocked.Decrement(
            ref _initializationsInProgress);
        if (remaining < 0)
        {
            Interlocked.Increment(
                ref _initializationsInProgress);
            throw new InvalidOperationException(
                "The generation has no active initializer to complete.");
        }
    }

    internal List<NativeArenaTransferBatchState>
        ArenaTransferBatches
    { get; } = [];

    internal NativeArenaTransferBatchState[] ArenaTransferBatchSnapshot =>
        Volatile.Read(ref _arenaTransferBatchSnapshot);

    internal void PublishArenaTransferBatches(
        NativeArenaTransferBatchState[] batches) =>
        Volatile.Write(ref _arenaTransferBatchSnapshot, batches);

    internal long InitializedPayloadBytes;

    internal long ScopedInitializedPayloadBytes;

    internal bool FastArenaScopedActive { get; set; }

    internal int ArenaInitializationsInProgress;

    internal int LockedInitializers => _lockedInitializers?.Count ?? 0;

    internal int UnscopedLockedInitializers { get; private set; }

    internal bool HasLockedInitializer(int thread)
    {
        if (_lockedInitializers is { } initializers)
        {
            foreach (ref readonly (int Thread, bool Scoped) entry in CollectionsMarshal.AsSpan(initializers))
            {
                if (entry.Thread == thread)
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal void AddLockedInitializer(int thread, bool scoped)
    {
        (_lockedInitializers ??= []).Add((thread, scoped));
        if (!scoped)
        {
            UnscopedLockedInitializers++;
        }
    }

    internal void RemoveLockedInitializer(int thread)
    {
        // UGG override: UGG4003
        // Why: A reservation names a thread only after that thread was added to the list, and the list is never cleared to null.
        List<(int Thread, bool Scoped)> initializers = _lockedInitializers!;
        for (int index = 0; index < initializers.Count; index++)
        {
            if (initializers[index].Thread == thread)
            {
                if (!initializers[index].Scoped)
                {
                    UnscopedLockedInitializers--;
                }

                initializers.RemoveAt(index);
                return;
            }
        }
    }

    internal List<NativeAllocation>? ArenaCompositeAllocations { get; set; }

    internal long RetiredNativeBytes { get; set; }

    internal long ScopeEpoch
    {
        get => Volatile.Read(ref _scopeEpoch);
        set => Volatile.Write(ref _scopeEpoch, value);
    }

    // This bank keeps one record for each position in the largest scoped batch.
    internal List<NativeAllocation> ScopedAllocationBank { get; } = [];

    internal int ScopedRecordCount { get; set; }

    // Only reference roots and pool slabs need work during a scoped reset.
    internal List<NativeAllocation> ScopedCleanupPending { get; } = [];

    internal List<NativeBumpSegment> ScopedTouchedSegments { get; } = [];

    internal bool ScopedBaselineActive { get; set; }

    internal bool MemoryDetached
    {
        get => Volatile.Read(ref _memoryDetached) != 0;
        set => Volatile.Write(ref _memoryDetached, value ? 1 : 0);
    }

    // These arrays are prepared before the generation can become retired. Retired
    // cleanup must never allocate a snapshot while it is draining or quarantining.
    internal NativeSlab[] RetiredSlabs { get; set; } = [];

    internal NativeBumpSegment[] RetiredBumps { get; set; } = [];

    internal bool IsQuarantined { get; set; }

    internal int RetiredSegmentCount => checked(RetiredSlabs.Length + RetiredBumps.Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryEnterOperation() =>
        NativeOperationAdmission.TryEnter(ref _operationAdmission);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ExitOperation() =>
        NativeOperationAdmission.Exit(ref _operationAdmission);

    internal int CloseOperationAdmission() =>
        NativeOperationAdmission.Close(ref _operationAdmission);

    internal void OpenOperationAdmission() =>
        NativeOperationAdmission.Open(ref _operationAdmission);

    internal void AddSlabOrdered(NativeSlab slab)
    {
        int index = 0;
        while (index < Slabs.Count && Slabs[index].AllocationOrdinal < slab.AllocationOrdinal)
        {
            index++;
        }

        Slabs.Insert(index, slab);
    }

    internal void AddAvailableSlabOrdered(NativeSlab slab) => AvailableSlabs.Add(slab);

    internal int AddBumpOrdered(NativeBumpSegment segment)
    {
        int index = 0;
        while (index < BumpSegments.Count && BumpSegments[index].AllocationOrdinal < segment.AllocationOrdinal)
        {
            index++;
        }

        if (OrdinaryBumpTraversalIndex >= index)
        {
            OrdinaryBumpTraversalIndex++;
        }

        if (ScopedBumpTraversalIndex >= index)
        {
            ScopedBumpTraversalIndex++;
        }

        BumpSegments.Insert(index, segment);
        return index;
    }
}

internal ref struct NativeArenaLocalOperationToken
{
    private NativeOwnerKernel? _kernel;
    private readonly NativeGeneration _generation;

    internal NativeArenaLocalOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation)
    {
        _kernel = kernel;
        _generation = generation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        NativeOwnerKernel? kernel = _kernel;
        if (kernel is null)
        {
            return;
        }

        _kernel = null;
        kernel.ExitArenaFastLocalOperation(
            _generation,
            "ArenaLease");
    }
}

internal ref struct NativeOperationToken
{
    private NativeOwnerKernel? _kernel;
    private readonly NativeGeneration _generationState;
    private readonly NativeGenerationOwner _generationOwner;
    private readonly NativeAllocation _allocation;
    private readonly bool _allocationEntered;
    private readonly bool _generationEntered;
    private readonly string _operation;
    private readonly NativePoolThreadCache? _cache;
    private readonly int _cacheEpoch;
    private readonly bool _recordEntered;

    internal NativeOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation,
        NativeAllocation allocation,
        bool allocationEntered,
        string operation,
        bool generationEntered = true)
    {
        _kernel = kernel;
        _generationState = generation;
        _generationOwner = generation.Owner;
        _allocation = allocation;
        _allocationEntered = allocationEntered;
        _generationEntered = generationEntered;
        _operation = operation;
        _cache = null;
        _cacheEpoch = 0;
        _recordEntered = false;
    }

    // An operation counted in a thread's cache. A cached lease also counts it
    // on its record; a transferable lease's control admission stands for that.
    internal NativeOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation,
        NativeAllocation allocation,
        NativePoolThreadCache cache,
        int cacheEpoch,
        bool recordEntered,
        string operation)
    {
        _kernel = kernel;
        _generationState = generation;
        _generationOwner = generation.Owner;
        _allocation = allocation;
        _allocationEntered = recordEntered;
        _generationEntered = true;
        _operation = operation;
        _cache = cache;
        _cacheEpoch = cacheEpoch;
        _recordEntered = recordEntered;
    }

    internal NativeLeaseView<T> GetView<T>() => new(_allocation);

    internal NativeLeaseView<T> GetView<T>(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length > _allocation.Length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                length,
                "The prefix length exceeds the lease length.");
        }

        return new NativeLeaseView<T>(_allocation, length);
    }

    internal T GetValue<T>(int index) => _allocation.GetValue<T>(index);

    internal void SetValue<T>(int index, T value) => _allocation.SetValue(index, value);

    internal void MoveToSharingCustody(out bool allocationEntered, out bool generationEntered)
    {
        if (_kernel is null) throw new InvalidOperationException("The operation token has already ended.");
        // Sharing pins fold every thread cache first, so their tokens hold real admissions.
        if (_cache is not null) throw new InvalidOperationException("A thread-cached operation cannot move to sharing custody.");
        allocationEntered = _allocationEntered;
        generationEntered = _generationEntered;
        _kernel = null;
    }

    public void Dispose()
    {
        NativeOwnerKernel? kernel = _kernel;
        if (kernel is null)
        {
            return;
        }

        _kernel = null;
        if (_cache is not null)
        {
            kernel.ExitCachedOperation(_generationState, _allocation, _cache, _cacheEpoch, _recordEntered);
            return;
        }

        kernel.ExitOperation(
            _generationState,
            _allocation,
            _allocationEntered,
            _generationEntered,
            _operation);
        GC.KeepAlive(_generationOwner);
    }
}

internal ref struct NativeArenaOperationToken
{
    private NativeOperationToken _legacy;
    private NativeOwnerKernel? _kernel;
    private readonly NativeGeneration? _generationState;
    private readonly NativeGenerationOwner? _generationOwner;
    private readonly IntPtr _pointer;
    private readonly int _length;
    private readonly bool _localOperation;
    private readonly string? _operation;
    private readonly NativePoolThreadCache? _cache;
    private readonly int _cacheEpoch;

    internal NativeArenaOperationToken(
        NativeOperationToken legacy)
    {
        _legacy = legacy;
        _kernel = null;
        _generationState = null;
        _generationOwner = null;
        _pointer = IntPtr.Zero;
        _length = 0;
        _localOperation = false;
        _operation = null;
        _cache = null;
        _cacheEpoch = 0;
    }

    // An operation counted in the scratching thread's cache.
    internal NativeArenaOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation,
        IntPtr pointer,
        int length,
        NativePoolThreadCache cache,
        int cacheEpoch,
        string operation)
    {
        _legacy = default;
        _kernel = kernel;
        _generationState = generation;
        _generationOwner = generation.Owner;
        _pointer = pointer;
        _length = length;
        _localOperation = false;
        _operation = operation;
        _cache = cache;
        _cacheEpoch = cacheEpoch;
    }

    internal NativeArenaOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation,
        IntPtr pointer,
        int length,
        bool localOperation,
        string operation)
    {
        _legacy = default;
        _kernel = kernel;
        _generationState = generation;
        _generationOwner = generation.Owner;
        _pointer = pointer;
        _length = length;
        _localOperation = localOperation;
        _operation = operation;
        _cache = null;
        _cacheEpoch = 0;
    }

    internal NativeLeaseView<T> GetView<T>() =>
        _generationState is null
            ? _legacy.GetView<T>()
            : new NativeLeaseView<T>(
                _pointer,
                _length);

    internal T GetValue<T>(int index) =>
        _generationState is null
            ? _legacy.GetValue<T>(index)
            : GetView<T>()[index];

    internal void SetValue<T>(int index, T value)
    {
        if (_generationState is null)
        {
            _legacy.SetValue(index, value);
            return;
        }

        GetView<T>()[index] = value;
    }

    public void Dispose()
    {
        NativeGeneration? generation = _generationState;
        if (generation is null)
        {
            _legacy.Dispose();
            return;
        }

        NativeOwnerKernel? kernel = _kernel;
        if (kernel is null)
        {
            return;
        }

        _kernel = null;
        if (_cache is not null)
        {
            kernel.ExitCacheCountedOperation(generation, _cache, _cacheEpoch);
        }
        else if (_localOperation)
        {
            // UGG override: UGG4003
            // Why: A token that has a generation was built by a constructor that also stores the operation name.
            kernel.ExitArenaFastLocalOperation(
                generation,
                _operation!);
        }
        else
        {
            // UGG override: UGG4003
            // Why: A token that has a generation was built by a constructor that also stores the operation name.
            kernel.ExitArenaFastOperation(
                generation,
                _operation!);
        }

        GC.KeepAlive(_generationOwner);
    }
}

[InlineArray(8)]
internal struct NativeCompositeAllocationBuffer
{
    // UGG override: UGG7001
    // Why: The buffer has eight elements, as its attribute above says.
    internal const int Capacity = 8;
    private NativeAllocation? _element0;
}

internal ref struct NativeCompositeOperationToken
{
    private NativeOwnerKernel? _kernel;
    private readonly NativeGeneration _generationState;
    private readonly NativeGenerationOwner _generationOwner;
    private NativeCompositeAllocationBuffer _allocations;
    private readonly int _count;
    private readonly bool _allocationsEntered;

    internal NativeCompositeOperationToken(
        NativeOwnerKernel kernel,
        NativeGeneration generation,
        NativeCompositeAllocationBuffer allocations,
        int count,
        bool allocationsEntered)
    {
        _kernel = kernel;
        _generationState = generation;
        _generationOwner = generation.Owner;
        _allocations = allocations;
        _count = count;
        _allocationsEntered = allocationsEntered;
    }

    internal NativeLeaseView<T> GetView<T>(int index)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return new NativeLeaseView<T>(
            _allocations[index]
                ?? throw new InvalidOperationException("The composite native operation has no allocation at this index."));
    }

    public void Dispose()
    {
        NativeOwnerKernel? kernel = _kernel;
        if (kernel is null)
        {
            return;
        }

        _kernel = null;
        kernel.ExitCompositeOperation(
            _generationState,
            ref _allocations,
            _count,
            _allocationsEntered);
        GC.KeepAlive(_generationOwner);
    }
}

internal readonly record struct NativeMultiOwnerOperationEntry(
    NativeOwnerKernel Kernel,
    NativeGeneration Generation,
    NativeAllocation Allocation,
    long GenerationNumber,
    long AllocationId);

[InlineArray(NativeCompositeAllocationBuffer.Capacity)]
internal struct NativeMultiOwnerOperationEntryBuffer
{
    private NativeMultiOwnerOperationEntry _element0;
}

[InlineArray(NativeCompositeAllocationBuffer.Capacity)]
internal struct NativeMultiOwnerOperationMap
{
    private byte _element0;
}

internal ref struct NativeMultiOwnerOperationToken
{
    // Each active token is disposed by the indexed switch in Dispose().
#pragma warning disable CA2213
    private NativeCompositeOperationToken _group0;
    private NativeCompositeOperationToken _group1;
    private NativeCompositeOperationToken _group2;
    private NativeCompositeOperationToken _group3;
    private NativeCompositeOperationToken _group4;
    private NativeCompositeOperationToken _group5;
    private NativeCompositeOperationToken _group6;
    private NativeCompositeOperationToken _group7;
#pragma warning restore CA2213
    private NativeMultiOwnerOperationMap _groupByEntry;
    private NativeMultiOwnerOperationMap _indexByEntry;
    private int _groupCount;
    private int _entryCount;

    internal NativeMultiOwnerOperationToken(
        ref NativeMultiOwnerOperationEntryBuffer entries,
        int count,
        string operation)
    {
        this = default;
        if ((uint)(count - 1)
            >= NativeCompositeAllocationBuffer.Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _entryCount = count;
        int assignedMask = 0;
        Span<long> allocationIds =
            stackalloc long[
                NativeCompositeAllocationBuffer.Capacity];
        try
        {
            // UGG override: UGG7001
            // Why: One bit for each entry; the loop ends when every entry has been placed in a group.
            while (assignedMask != (1 << count) - 1)
            {
                int firstIndex = 0;
                while ((assignedMask & (1 << firstIndex)) != 0)
                {
                    firstIndex++;
                }

                NativeMultiOwnerOperationEntry first =
                    entries[firstIndex];
                NativeCompositeAllocationBuffer allocations =
                    default;
                int allocationCount = 0;
                for (int index = firstIndex;
                    index < count;
                    index++)
                {
                    if ((assignedMask & (1 << index)) != 0)
                    {
                        continue;
                    }

                    NativeMultiOwnerOperationEntry candidate =
                        entries[index];
                    if (!ReferenceEquals(
                            first.Kernel,
                            candidate.Kernel)
                        || !ReferenceEquals(
                            first.Generation,
                            candidate.Generation)
                        || first.GenerationNumber
                            != candidate.GenerationNumber)
                    {
                        continue;
                    }

                    allocations[allocationCount] =
                        candidate.Allocation;
                    allocationIds[allocationCount] =
                        candidate.AllocationId;
                    _groupByEntry[index] =
                        checked((byte)_groupCount);
                    _indexByEntry[index] =
                        checked((byte)allocationCount);
                    allocationCount++;
                    assignedMask |= 1 << index;
                }

                NativeCompositeOperationToken token =
                    first.Kernel.EnterCompositeOperation(
                        first.Generation,
                        allocations,
                        first.GenerationNumber,
                        allocationIds[..allocationCount],
                        operation);
                // UGG override: UGG7001
                // Why: Each group number has its own token field, and at most eight groups can exist.
                switch (_groupCount)
                {
                    case 0: _group0 = token; break;
                    case 1: _group1 = token; break;
                    case 2: _group2 = token; break;
                    case 3: _group3 = token; break;
                    case 4: _group4 = token; break;
                    case 5: _group5 = token; break;
                    case 6: _group6 = token; break;
                    case 7: _group7 = token; break;
                    default:
                        throw new ArgumentOutOfRangeException(
                            nameof(count));
                }

                _groupCount++;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal NativeLeaseView<T> GetView<T>(int entryIndex)
    {
        if ((uint)entryIndex >= (uint)_entryCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(entryIndex));
        }

        int allocationIndex = _indexByEntry[entryIndex];
        // UGG override: UGG7001
        // Why: The entry's group number picks the token field that entered that group.
        return _groupByEntry[entryIndex] switch
        {
            0 => _group0.GetView<T>(allocationIndex),
            1 => _group1.GetView<T>(allocationIndex),
            2 => _group2.GetView<T>(allocationIndex),
            3 => _group3.GetView<T>(allocationIndex),
            4 => _group4.GetView<T>(allocationIndex),
            5 => _group5.GetView<T>(allocationIndex),
            6 => _group6.GetView<T>(allocationIndex),
            7 => _group7.GetView<T>(allocationIndex),
            _ => throw new InvalidOperationException(
                "The native operation group is not valid.")
        };
    }

    public void Dispose()
    {
        while (_groupCount > 0)
        {
            _groupCount--;
            // UGG override: UGG7001
            // Why: Each group number has its own token field, which is disposed when the countdown reaches that number.
            switch (_groupCount)
            {
                case 0: _group0.Dispose(); break;
                case 1: _group1.Dispose(); break;
                case 2: _group2.Dispose(); break;
                case 3: _group3.Dispose(); break;
                case 4: _group4.Dispose(); break;
                case 5: _group5.Dispose(); break;
                case 6: _group6.Dispose(); break;
                case 7: _group7.Dispose(); break;
            }
        }

        _entryCount = 0;
    }
}

internal sealed partial class NativeOwnerKernel
{
    internal long Id { get; } = NativeOwnerIdentity.Next();

    // This pool's slot in every thread's cache table, -1 once given back;
    // see NativePoolThreadCaches.
    private int _cacheSlot = NativePoolThreadCaches.AllocateSlot();

    internal int CacheSlot => _cacheSlot;

    private void ReleaseCacheSlot()
    {
        int slot = Interlocked.Exchange(ref _cacheSlot, -1);
        if (slot >= 0)
        {
            NativePoolThreadCaches.ReleaseSlot(slot);
        }
    }
    internal NativeMemoryBudget? BudgetForSharing => _budget;
    private NativeOwnerModel Model => _kind switch
    {
        NativeOwnerKind.Pool => NativeOwnerModel.SynchronizedPool,
        NativeOwnerKind.Region => NativeOwnerModel.SynchronizedRegion,
        _ => NativeOwnerModel.SynchronizedArena
    };
    // UGG override: UGG7001
    // Why: The smallest size of a new bump segment; growth usually doubles the last segment's size, and larger requests get more.
    private const nuint DefaultBumpSegmentBytes = 4096;
    private readonly Lock _gate = new();
    private readonly NativeOwnerKind _kind;
    private readonly string _ownerKind;
    private NativeMemoryBudget? _budget;
    private readonly int _storageElementSize;
    private readonly NativeOwnerBackingHistory _backingHistory;
    private readonly nuint _preLease;
    private readonly nuint _preAllocateBytes;
    private readonly bool _containsReferences;
    // A pool of values without references: its leases may use thread caches.
    private readonly bool _threadCacheEligible;
    // Thread caches by stack block; see FindOwnCache. Only a pool whose leases
    // use thread caches, or an arena whose threads use lanes, has one.
    private readonly NativePoolThreadCache?[]? _cacheByBlock;

    // The table a pool keeps its own reference to; see FindOwnCache.
    internal NativePoolThreadCache?[]? CacheByBlock => _cacheByBlock;
    private long _generation;
    private long _nextAllocationId;
    private long _nextSegmentOrdinal;
    private NativeGeneration? _current;
    private NativeOwnerLifecycle _lifecycle;
    private readonly List<NativeGeneration> _retiredGenerations = [];
    private readonly List<NativeGeneration> _quarantinedGenerations = [];
    private long _trimmedBytes;
    private long _trimCallCount;
    private long _freshSegmentAllocationCount;
    private bool _historyOverflowed;
    private long _peakInitializedPayloadBytes;
    private long _arenaFastSlowPathCount;
    private readonly int _arenaFastThreadId;
    // One word, so a reader sees either the initial block or another block of
    // _arenaFastThreadId (same assumption as NativeOwnerThread._block).
    private nuint _arenaFastBlock;
    private NativeGeneration? _arenaFastGeneration;
    private NativeBumpSegment? _arenaFastSegment;
    private nuint _arenaFastCursor;
    private NativeBumpSegment? _arenaFastRollbackPreviousSegment;
    private NativeBumpSegment? _arenaFastRollbackCreatedSegment;
    private nuint _arenaFastRollbackPreviousCursor;
    private NativeBumpSegment? _arenaFastScopedSegment;
    private NativeBumpSegment? _arenaFastScopedRollbackPreviousSegment;
    private NativeBumpSegment? _arenaFastScopedRollbackCreatedSegment;
    private bool _arenaFastScopedRollbackStartedSegment;
    private int _arenaFastInitializerActive;
    private int _arenaFastBoundaryClosing;
    private int _arenaFastOperationDepth;
    // The number of the generation the creating thread's local operation is
    // in, or NoArenaFastHazard: a number, so entering stores no reference and
    // runs no write barrier.
    private long _arenaFastHazardNumber = NoArenaFastHazard;
    // UGG override: UGG7001
    // Why: A marker for no generation; generation numbers are never negative.
    private const long NoArenaFastHazard = -1;
    private NativeBumpSegment? _arenaTransferCentralSegment;
    private long _arenaTransferSlowPathCount;
    private long _arenaTransferSlotCreationCount;

    internal NativeOwnerLifecycle Lifecycle
    {
        get
        {
            lock (_gate)
            {
                return _lifecycle;
            }
        }
    }

    internal NativeOwnerStatistics GetStatistics()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            var backing = _backingHistory.Capture();
            NativeGeneration? current = _current;
            if (current is null)
            {
                return new(
                    _lifecycle,
                    _generation,
                    0,
                    0,
                    SumRetiredBytesLocked(),
                    0,
                    0,
                    CountRetiredSegmentsLocked(),
                    _trimmedBytes,
                    _trimCallCount,
                    _freshSegmentAllocationCount)
                {
                    OwnerId = Id,
                    Model = Model,
                    HistoryOverflowed = _historyOverflowed,
                    OutstandingNativeBytes = backing.Outstanding,
                    DetachedNativeBytes = backing.Detached,
                    PeakOutstandingNativeBytes = backing.Peak,
                    InitializedPayloadBytes = 0,
                    PeakInitializedPayloadBytes = Volatile.Read(ref _peakInitializedPayloadBytes),
                    RetiredBorrowedBytes = SumRetiredBorrowedBytesLocked()
                };
            }

            long requestedBytes = Volatile.Read(ref current.InitializedPayloadBytes);

            long retainedBytes = 0;
            long usableCapacityBytes = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeSlab slab in current.Slabs)
            {
                retainedBytes = checked(retainedBytes + (long)slab.Segment.AllocationByteLength);
                usableCapacityBytes = checked(usableCapacityBytes + (long)slab.Capacity * _storageElementSize);
            }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeBumpSegment bump in current.BumpSegments)
            {
                retainedBytes = checked(retainedBytes + (long)bump.Segment.AllocationByteLength);
                if (bump.Segment.AllocationByteLength != 0)
                {
                    usableCapacityBytes = checked(usableCapacityBytes + (long)bump.Segment.ByteLength);
                }
            }
#pragma warning restore HLQ012

            int availableSegmentCount = current.AvailableSlabs.Count;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeBumpSegment bump in current.BumpSegments)
            {
                if (bump.IsCompletelyIdle)
                {
                    availableSegmentCount++;
                }
            }
#pragma warning restore HLQ012

            return new(
                _lifecycle,
                current.Number,
                requestedBytes,
                retainedBytes,
                SumRetiredBytesLocked(),
                current.Slabs.Count + current.BumpSegments.Count,
                availableSegmentCount,
                CountRetiredSegmentsLocked(),
                _trimmedBytes,
                _trimCallCount,
                _freshSegmentAllocationCount)
            {
                OwnerId = Id,
                Model = Model,
                HistoryOverflowed = _historyOverflowed,
                OutstandingNativeBytes = backing.Outstanding,
                DetachedNativeBytes = backing.Detached,
                PeakOutstandingNativeBytes = backing.Peak,
                InitializedPayloadBytes = requestedBytes,
                PeakInitializedPayloadBytes = Volatile.Read(ref _peakInitializedPayloadBytes),
                UsableCapacityBytes = usableCapacityBytes,
                BorrowedBytes = GetGenerationBorrowedBytes(current),
                RetiredBorrowedBytes = SumRetiredBorrowedBytesLocked()
            };
        }
    }

    internal NativeOwnerDiagnosticSnapshot GetDiagnosticSnapshot()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            var backing = _backingHistory.Capture();
            NativeGeneration? current = _current;
            int activeRecords = 0;
            int scopedRecords = current?.ScopedRecordCount ?? 0;
            if (current is not null)
            {
                foreach (NativeAllocation allocation
                    in current.Allocations.Values)
                {
                    if (IsCurrentAllocation(current, allocation))
                    {
                        activeRecords++;
                    }
                }

                if (_kind == NativeOwnerKind.Arena)
                {
                    activeRecords = checked(
                        activeRecords
                        + CountArenaTransferRecords(current)
                        + (current.FastArenaScopedActive ? 1 : 0));
                    scopedRecords = checked(
                        scopedRecords + (current.FastArenaScopedActive ? 1 : 0));
                    if (current.ArenaCompositeAllocations is { } materialized)
                    {
                        foreach (ref readonly NativeAllocation allocation in CollectionsMarshal.AsSpan(materialized))
                        {
                            if (IsCurrentAllocation(current, allocation))
                            {
                                activeRecords = checked(activeRecords + 1);
                                scopedRecords = checked(scopedRecords + (allocation.IsScoped ? 1 : 0));
                            }
                        }
                    }
                }
            }

            int availableSegmentCount =
                current?.AvailableSlabs.Count ?? 0;
            if (current is not null)
            {
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
                foreach (NativeBumpSegment bump
                    in current.BumpSegments)
                {
                    if (bump.IsCompletelyIdle)
                    {
                        availableSegmentCount++;
                    }
                }
#pragma warning restore HLQ012
            }

            int quarantinedSegments = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeGeneration generation
                in _quarantinedGenerations)
            {
                quarantinedSegments = checked(
                    quarantinedSegments
                    + generation.RetiredSegmentCount);
            }
#pragma warning restore HLQ012

            return new NativeOwnerDiagnosticSnapshot(
                _lifecycle,
                current?.Number ?? _generation,
                current?.ScopeEpoch ?? 0,
                NativeMemoryAccounting.CurrentMetricsEpoch,
                activeRecords,
                scopedRecords,
                current?.ReferenceRoots.Count ?? 0,
                GetBumpTraversalIndex(current, _arenaFastSegment, scoped: false),
                GetBumpTraversalIndex(current, _arenaFastScopedSegment, scoped: true),
                current is null
                    ? 0
                    : checked(
                        current.Slabs.Count
                        + current.BumpSegments.Count),
                availableSegmentCount,
                _retiredGenerations.Count,
                CountRetiredSegmentsLocked(),
                SumRetiredBytesLocked(),
                _quarantinedGenerations.Count,
                quarantinedSegments,
                current?.IsQuarantined == true)
            {
                OwnerId = Id,
                Model = Model,
                HistoryOverflowed = _historyOverflowed,
                OutstandingNativeBytes = backing.Outstanding,
                DetachedNativeBytes = backing.Detached,
                PeakOutstandingNativeBytes = backing.Peak,
                InitializedPayloadBytes = current is null ? 0 : Volatile.Read(ref current.InitializedPayloadBytes),
                PeakInitializedPayloadBytes = Volatile.Read(ref _peakInitializedPayloadBytes)
            };
        }
    }

    private static int GetBumpTraversalIndex(
        NativeGeneration? generation,
        NativeBumpSegment? fastSegment,
        bool scoped)
    {
        if (generation is null)
        {
            return -1;
        }

        if (fastSegment is not null)
        {
            int index = generation.BumpSegments.IndexOf(fastSegment);
            if (index >= 0)
            {
                return index;
            }
        }

        return scoped
            ? generation.ScopedBumpTraversalIndex
            : generation.OrdinaryBumpTraversalIndex;
    }

    private long SumRetiredBytesLocked()
    {
        long total = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            total = checked(total + generation.RetiredNativeBytes);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            // The drain-only process counter is cleared on quarantine. Its
            // storage still exists in these banks and remains owner-retired.
            foreach (ref readonly NativeSlab slab in generation.RetiredSlabs.AsSpan())
            {
                total = checked(total + (long)slab.Segment.AllocationByteLength);
            }

            foreach (ref readonly NativeBumpSegment bump in generation.RetiredBumps.AsSpan())
            {
                total = checked(total + (long)bump.Segment.AllocationByteLength);
            }
        }
#pragma warning restore HLQ012

        return total;
    }

    private long SumRetiredBorrowedBytesLocked()
    {
        long total = 0;
        foreach (ref readonly NativeGeneration generation in CollectionsMarshal.AsSpan(_retiredGenerations))
        {
            total = checked(total + GetGenerationBorrowedBytes(generation, retired: true));
        }
        foreach (ref readonly NativeGeneration generation in CollectionsMarshal.AsSpan(_quarantinedGenerations))
        {
            total = checked(total + GetGenerationBorrowedBytes(generation, retired: true));
        }
        return total;
    }

    private static long GetGenerationBorrowedBytes(NativeGeneration generation, bool retired = false)
    {
        long total = 0;
        ReadOnlySpan<NativeBumpSegment> bumps = retired
            ? generation.RetiredBumps.AsSpan()
            : CollectionsMarshal.AsSpan(generation.BumpSegments);
        foreach (ref readonly NativeBumpSegment bump in bumps)
        {
            if (bump.Segment.AllocationByteLength == 0)
            {
                total = checked(total + (long)bump.Segment.ByteLength);
            }
        }
        return total;
    }

    private int CountRetiredSegmentsLocked()
    {
        int total = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            total = checked(total + generation.RetiredSegmentCount);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            total = checked(total + generation.RetiredSegmentCount);
        }
#pragma warning restore HLQ012

        return total;
    }

    internal int CurrentAllocationRecordCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? current = _current;
            if (current is null)
            {
                return 0;
            }

            int count = 0;
            foreach (NativeAllocation allocation in current.Allocations.Values)
            {
                if (IsCurrentAllocation(current, allocation))
                {
                    count++;
                }
            }

            if (_kind == NativeOwnerKind.Arena)
            {
                count = checked(
                    count
                    + CountArenaTransferRecords(current)
                    + (current.ArenaCompositeAllocations?.Count
                        ?? 0));
            }

            return count;
        }
    }

    internal int CurrentInitializationCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? generation = _current;
            if (generation is null)
            {
                return 0;
            }

            int count = generation.InitializationsInProgress;
            if (_kind == NativeOwnerKind.Arena)
            {
                foreach (NativeArenaTransferBatchState batch in generation.ArenaTransferBatchSnapshot)
                {
                    count = checked(count + batch.CountInitializersForObservation());
                }

                if (Volatile.Read(ref _arenaFastInitializerActive) != 0
                    && ReferenceEquals(_arenaFastGeneration ?? generation, generation))
                {
                    count = checked(count + 1);
                }
            }

            return count;
        }
    }

    internal int CurrentGenerationActiveOperationsForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? generation = _current;
            if (generation is null)
            {
                return 0;
            }

            int count = generation.ActiveOperations;
            if (_kind == NativeOwnerKind.Arena)
            {
                count = checked(count + CountArenaTransferOperations(generation));
                if (Volatile.Read(ref _arenaFastHazardNumber) == generation.Number)
                {
                    count = checked(count + Volatile.Read(ref _arenaFastOperationDepth));
                }
            }

            return count;
        }
    }

    internal int CurrentReferenceRootCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _current?.ReferenceRoots.Count ?? 0;
        }
    }

    internal int CurrentConcurrentReservationCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? generation = _current;
            if (generation is null)
            {
                return 0;
            }

            return CountArenaTransferRecords(generation);
        }
    }

    internal (
        long SlowPaths,
        long SlotCreations,
        int DictionaryRecords) ArenaTransferMetricsForTest()
    {
        lock (_gate)
        {
            return (
                _arenaTransferSlowPathCount,
                _arenaTransferSlotCreationCount,
                _current?.Allocations.Count ?? 0);
        }
    }

    internal (int Ordinary, int Scoped, int SegmentCount) CurrentBumpTraversalForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? generation = _current;
            return generation is null
                ? (0, -1, 0)
                : (generation.OrdinaryBumpTraversalIndex, generation.ScopedBumpTraversalIndex, generation.BumpSegments.Count);
        }
    }

    internal int QuarantinedSegmentCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            int count = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeGeneration generation in _quarantinedGenerations)
            {
                count = checked(count + generation.RetiredSegmentCount);
            }
#pragma warning restore HLQ012

            return count;
        }
    }

    internal int QuarantinedGenerationCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _quarantinedGenerations.Count;
        }
    }

    internal int RetiredGenerationCountForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _retiredGenerations.Count;
        }
    }

    internal int QuarantineCapacityForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _quarantinedGenerations.Capacity;
        }
    }

    internal (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration? generation = _current;
            return generation is null
                ? (0, 0, 0, 0)
                : (
                    generation.Slabs.Capacity,
                    generation.AvailableSlabs.Capacity,
                    generation.BumpSegments.Capacity,
                    generation.Owner.SegmentListCapacityForTest());
        }
    }

    internal long CurrentScopeEpochForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _current?.ScopeEpoch ?? 0;
        }
    }

    internal long GenerationCounterForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            return _generation;
        }
    }

    internal void SetScopeEpochForTest(long value)
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration generation = EnsureActiveLocked("SetScopeEpochForTest", 0, 0);
            generation.ScopeEpoch = value;
            foreach (NativeAllocation allocation in generation.Allocations.Values)
            {
                if (allocation.IsScoped
                    && allocation.Lifecycle == NativeAllocationLifecycle.Active)
                {
                    allocation.SetScopeEpochForTest(value);
                }
            }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeBumpSegment segment in generation.ScopedTouchedSegments)
            {
                if (segment.PendingScopeEpoch >= 0)
                {
                    segment.PendingScopeEpoch = value;
                }
            }
#pragma warning restore HLQ012
        }
    }

    internal void SetGenerationCounterForTest(long value)
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            _generation = value;
        }
    }

    internal long[] CurrentSegmentOrdinalsForTest()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (_current is null)
            {
                return [];
            }

            if (_kind == NativeOwnerKind.Pool)
            {
                return _current.Slabs.Select(slab => slab.AllocationOrdinal).ToArray();
            }

            return _current.BumpSegments.Select(segment => segment.AllocationOrdinal).ToArray();
        }
    }

    private NativeOwnerKernel(
        NativeOwnerKind kind,
        string ownerKind,
        int storageElementSize,
        nuint preLease,
        nuint preAllocateBytes,
        bool containsReferences,
        bool doNotLeaseOnDeclaration,
        NativeMemoryBudget? budget = null)
    {
        _kind = kind;
        _backingHistory = new(Id);
        _ownerKind = ownerKind;
        _budget = budget;
        _storageElementSize = storageElementSize;
        _preLease = preLease;
        _preAllocateBytes = preAllocateBytes;
        _containsReferences = containsReferences;
        _threadCacheEligible = kind == NativeOwnerKind.Pool && !containsReferences;
        _cacheByBlock = _threadCacheEligible || kind == NativeOwnerKind.Arena ? new NativePoolThreadCache?[CacheBlockTableSize] : null;
        _arenaFastThreadId =
            kind == NativeOwnerKind.Arena
                ? Environment.CurrentManagedThreadId
                : 0;
        _arenaFastBlock =
            kind == NativeOwnerKind.Arena
                ? NativeOwnerThread.CurrentBlock()
                : 0;
        _lifecycle = doNotLeaseOnDeclaration ? NativeOwnerLifecycle.Unleased : NativeOwnerLifecycle.Active;

        if (doNotLeaseOnDeclaration)
        {
            return;
        }

        NativeGeneration generation = new(0, _budget, this);
        _current = generation;
        try
        {
            ReserveInitialStorageLocked(generation, "initial reservation", _lifecycle);
        }
        catch
        {
            generation.Owner.ReleaseToNative();
            _current = null;
            throw;
        }
    }

    internal static NativeOwnerKernel CreatePool(
        int preLease,
        nuint preAllocateBytes,
        int storageElementSize,
        string ownerKind,
        NativeMemoryReturn returnMemoryOnDispose,
        bool containsReferences,
        bool doNotLeaseOnDeclaration,
        NativeMemoryBudget? budget = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(preLease);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(storageElementSize);
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        return new NativeOwnerKernel(
            NativeOwnerKind.Pool,
            ownerKind,
            storageElementSize,
            (nuint)preLease,
            preAllocateBytes,
            containsReferences,
            doNotLeaseOnDeclaration,
            budget);
    }

    internal static NativeOwnerKernel CreateRegion(
        nuint preAllocateBytes,
        string ownerKind,
        NativeMemoryReturn returnMemoryOnDispose,
        bool containsReferences,
        bool doNotLeaseOnDeclaration,
        NativeMemoryBudget? budget = null)
    {
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        return new NativeOwnerKernel(
            NativeOwnerKind.Region,
            ownerKind,
            storageElementSize: 0,
            preLease: 0,
            preAllocateBytes: preAllocateBytes,
            containsReferences: containsReferences,
            doNotLeaseOnDeclaration: doNotLeaseOnDeclaration,
            budget: budget);
    }

    internal static NativeOwnerKernel CreateArena(
        nuint preAllocateBytes,
        string ownerKind,
        NativeMemoryReturn returnMemoryOnDispose,
        bool doNotLeaseOnDeclaration,
        NativeMemoryBudget? budget = null)
    {
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        return new NativeOwnerKernel(
            NativeOwnerKind.Arena,
            ownerKind,
            storageElementSize: 0,
            preLease: 0,
            preAllocateBytes: preAllocateBytes,
            containsReferences: false,
            doNotLeaseOnDeclaration: doNotLeaseOnDeclaration,
            budget: budget);
    }

    internal long ArenaFastSlowPathCountForTest()
    {
        lock (_gate)
        {
            return _arenaFastSlowPathCount;
        }
    }

    internal bool IsArenaFastThread
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _kind == NativeOwnerKind.Arena && IsArenaFastThreadCore();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsArenaFastThreadCore()
    {
        nuint block = NativeOwnerThread.CurrentBlock();
        return block == _arenaFastBlock || IsArenaFastThreadSlow(block);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsArenaFastThreadSlow(nuint block)
    {
        // UGG override: UGG3105
        // Why: The answer of the check itself: the caller is not the arena's fast thread.
        if (NativeThreadIdentity.Current != _arenaFastThreadId)
        {
            return false;
        }

        _arenaFastBlock = block;
        return true;
    }

    internal bool CanUseArenaFastLocalOperation =>
        IsArenaFastThread
        && !NativeMemoryTestHooks.OperationHooksEnabled;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BeginArenaFastBoundary()
    {
        if (_kind == NativeOwnerKind.Arena)
        {
            Volatile.Write(
                ref _arenaFastBoundaryClosing,
                1);
            // The owner's fast enter stores the hazard, then loads this flag;
            // this side stores the flag, then loads the hazard (Volatile orders
            // neither store before load). Without a fence on the owner's side
            // both can miss the other. A foreign closer makes the owner's
            // buffered hazard store visible here: either the closer sees the
            // hazard, or the owner's later load sees the flag. The owner's own
            // close needs none.
            if (!IsArenaFastThreadCore())
            {
                Interlocked.MemoryBarrierProcessWide();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EndArenaFastBoundary()
    {
        if (_kind == NativeOwnerKind.Arena)
        {
            Volatile.Write(
                ref _arenaFastBoundaryClosing,
                0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // A thread other than a synchronized arena's owner, which never places a
    // scoped range in the owner's lane segments (see FindBumpSpaceLocked).
    private bool IsOutsideArenaLane(int thread) =>
        _kind == NativeOwnerKind.Arena && thread != _arenaFastThreadId;

    private bool HasArenaFastInitializer()
    {
        if (_kind != NativeOwnerKind.Arena)
        {
            return false;
        }

        if (Volatile.Read(
                ref _arenaFastInitializerActive) != 0)
        {
            return true;
        }

        return HasArenaTransferInitializer(
            Volatile.Read(ref _current));
    }

    private static bool HasArenaTransferInitializer(
        NativeGeneration? generation)
    {
        if (generation is null)
        {
            return false;
        }

        foreach (NativeArenaTransferBatchState batch in
            generation.ArenaTransferBatchSnapshot)
        {
            if (batch.HasInitializer)
            {
                return true;
            }
        }

        return false;
    }

    private static int CountArenaTransferRecords(
        NativeGeneration generation)
    {
        int count = 0;
        foreach (NativeArenaTransferBatchState batch in
            generation.ArenaTransferBatchSnapshot)
        {
            count = checked(
                count + batch.CountActiveRecords());
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasArenaFastHazard(
        NativeGeneration generation) =>
        _kind == NativeOwnerKind.Arena
        && (Volatile.Read(ref _arenaFastHazardNumber) == generation.Number
            || HasArenaTransferOperation(generation));

    private static bool HasArenaTransferOperation(
        NativeGeneration generation) =>
        CountArenaTransferOperations(generation) != 0;

    private static int CountArenaTransferOperations(
        NativeGeneration generation)
    {
        int count = 0;
        foreach (NativeArenaTransferBatchState batch in
            generation.ArenaTransferBatchSnapshot)
        {
            count = checked(
                count + batch.OperationCount);
        }

        return count;
    }

    internal NativePoolLease RentInitialized<T>(
        int length,
        bool scoped,
        NativeLeaseInitializer<T> initializer,
        bool transferable = false)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        if (!scoped
            && length > 0
            && PoolCacheable<T>()
            && !NativeMemoryTestHooks.FaultInjectionPending
            && FindOwnCache() is NativePoolThreadCache cache
            && cache.Enter())
        {
            if (cache.NextId <= cache.LastId)
            {
                // A transferable rent takes a returned transferable record
                // first and initializes it where it is, on the transfer list.
                if (transferable && TakeReturnedTransfer(cache, length) is NativeAllocation returned)
                {
                    BeginCachedLease(cache, returned, length);
                    returned.TransferOwner = cache;
                    cache.Exit();
                    return InitializeReturnedTransfer(cache, returned, initializer);
                }

                if ((cache.TakeFree(length) ?? (cache.HasRecordRoom ? TakeRemoteFree(cache, length) : null))
                    is NativeAllocation allocation)
                {
                    BeginCachedLease(cache, allocation, length);
                    cache.Exit();
                    return InitializeCached(cache, allocation, initializer, transferable);
                }
            }

            cache.Exit();
        }

        return RentInitializedSlow(length, scoped, initializer, transferable);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativePoolLease RentInitializedSlow<T>(
        int length,
        bool scoped,
        NativeLeaseInitializer<T> initializer,
        bool transferable)
    {
        if (!scoped && length > 0 && PoolCacheable<T>())
        {
            if (!NativeMemoryTestHooks.FaultInjectionPending)
            {
                if (TakeCachedForRent(length, out NativePoolThreadCache? cache) is NativeAllocation cached)
                {
                    // UGG override: UGG4003
                    // Why: A record is returned only when this thread's cache was found or created, and that cache is handed back.
                    return InitializeCached(cache!, cached, initializer, transferable);
                }
            }
            else if (_threadCacheCount != 0)
            {
                // Injected faults test the locked path against the pool's exact state.
                lock (_gate)
                {
                    RevokeThreadCachesLocked();
                }
            }
        }

        (NativeGeneration Generation, NativeAllocation Allocation, NativePoolLease Lease)
            reservation = BeginPoolInitialization(length, scoped);
        int initializedLength = 0;
        try
        {
            NativeLeaseWriter<T> writer = new(
                reservation.Allocation,
                ref initializedLength);
            initializer(writer);
            reservation.Allocation.InitializedLength = initializedLength;
            CompleteInitialization(
                reservation.Generation,
                reservation.Allocation,
                scoped);
            return reservation.Lease;
        }
        catch
        {
            reservation.Allocation.InitializedLength = initializedLength;
            AbortPoolInitialization(
                reservation.Generation,
                reservation.Allocation);
            throw;
        }
    }

    private (
        NativeGeneration Generation,
        NativeAllocation Allocation,
        NativePoolLease Lease)
        BeginPoolInitialization(int length, bool scoped)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(scoped ? "LeaseScoped" : "Rent", 0, 0);
            if (_kind != NativeOwnerKind.Pool)
            {
                throw CreateStateException("Rent", "This owner does not expose typed pool leases.", 0);
            }

            if (!scoped
                && !_containsReferences
                && length > 0
                && TakeHotPoolAllocationLocked(
                    generation,
                    length)
                    is NativeAllocation hotAllocation)
            {
                return BeginHotPoolInitializationLocked(
                    generation,
                    hotAllocation,
                    length);
            }

            NativeSlab? slab = null;
            if (length > 0)
            {
                slab = TakeSmallestAvailableSlabLocked(
                    generation,
                    length);
                if (slab is null)
                {
                    generation.Slabs.EnsureCapacity(checked(generation.Slabs.Count + 1));
                    slab = AddPoolSlabLocked(generation, length, "pool growth", _lifecycle);
                    generation.AddSlabOrdered(slab);
                }
            }

            long allocationId = NextAllocationIdLocked();
            long epoch = scoped ? BeginScopedLocked(generation) : generation.ScopeEpoch;
            generation.Allocations.EnsureCapacity(checked(generation.Allocations.Count + 1));
            if (scoped)
            {
                generation.ScopedAllocationBank.EnsureCapacity(
                    checked(generation.ScopedAllocationBank.Count + 1));
                generation.ScopedCleanupPending.EnsureCapacity(
                    checked(generation.ScopedCleanupPending.Count + 1));
            }

            if (!scoped)
            {
                generation.ReusableAllocations.EnsureCapacity(
                    checked(generation.ReusableAllocations.Count + 1));
            }

            if (slab is not null)
            {
                generation.AvailableSlabs.EnsureCapacity(
                    checked(generation.AvailableSlabs.Count + 1));
            }

            nuint storageBytes = slab is null
                ? 0
                : checked(
                    (nuint)length
                    * (nuint)_storageElementSize);
            NativeAllocation allocation = RentAllocationLocked(
                generation,
                allocationId,
                slab,
                bumpSegment: null,
                offsetBytes: 0,
                length,
                slab?.Capacity ?? 0,
                storageBytes,
                referenceRoots: _containsReferences
                    ? generation.ReferenceRoots
                    : null,
                scoped,
                epoch);
            allocation.Lifecycle = NativeAllocationLifecycle.Initializing;
            generation.Allocations.Add(allocationId, allocation);
            if (scoped)
            {
                generation.ScopedRecordCount =
                    checked(generation.ScopedRecordCount + 1);
            }

            generation.BeginInitialization();
            if (NativeMemoryAccounting.DetailedCounters && slab is not null)
            {
                if (slab.HasBeenUsed)
                {
                    NativeMemoryAccounting.RecordReusedNativeSegment();
                }

                slab.HasBeenUsed = true;
            }

            return (
                generation,
                allocation,
                new NativePoolLease(
                    allocationId,
                    allocation));
        }
    }

    private (
        NativeGeneration Generation,
        NativeAllocation Allocation,
        NativePoolLease Lease)
        BeginHotPoolInitializationLocked(
            NativeGeneration generation,
            NativeAllocation allocation,
            int length)
    {
        NativeSlab slab = allocation.Slab
            ?? throw new InvalidOperationException(
                "A hot pool allocation requires one native slab.");
        long allocationId = NextAllocationIdLocked();
        nuint storageBytes = checked(
            (nuint)length
            * (nuint)_storageElementSize);
        allocation.Reset(
            allocationId,
            slab,
            bumpSegment: null,
            offsetBytes: 0,
            length,
            slab.Capacity,
            storageBytes,
            referenceRoots: null,
            scoped: false,
            generation.ScopeEpoch);
        allocation.Lifecycle =
            NativeAllocationLifecycle.Initializing;
        generation.Allocations.Add(
            allocationId,
            allocation);
        generation.BeginInitialization();
        NativeMemoryAccounting.RecordReusedNativeSegment();
        return (
            generation,
            allocation,
            new NativePoolLease(
                allocationId,
                allocation));
    }

    private void CompleteInitialization(
        NativeGeneration generation,
        NativeAllocation allocation,
        bool scoped)
    {
        if (allocation.InitializedLength != allocation.Length)
        {
            throw new InvalidOperationException(
                "The native lease initializer did not write all logical elements.");
        }

        if (!scoped
            && !_containsReferences
            && _kind == NativeOwnerKind.Pool
            && ReferenceEquals(
                Volatile.Read(ref _current),
                generation)
            && allocation.Lifecycle
                == NativeAllocationLifecycle.Initializing)
        {
            allocation.InitializedLength = 0;
            RecordInitialization(generation, checked((long)allocation.StorageBytes), scoped: false);
            allocation.Lifecycle =
                NativeAllocationLifecycle.Active;
            generation.EndInitialization();
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(generation, _current)
                || _lifecycle != NativeOwnerLifecycle.Active
                || allocation.Lifecycle
                    != NativeAllocationLifecycle.Initializing)
            {
                throw CreateStateException(
                    "Initialize",
                    "The owner changed before the initializer completed.",
                    allocation.Id);
            }

            allocation.Lifecycle = NativeAllocationLifecycle.Active;
            allocation.InitializedLength = 0;
            if (scoped
                && (allocation.ReferenceRoots is not null
                    || allocation.Slab is not null))
            {
                generation.ScopedCleanupPending.Add(allocation);
            }

            RecordInitialization(generation, checked((long)allocation.StorageBytes), scoped);
            generation.EndInitialization();
        }
    }

    private void RecordInitialization(NativeGeneration generation, long payloadBytes, bool scoped)
    {
        // UGG override: UGG3105
        // Why: A lease without payload bytes changes neither the initialized payload counters nor their peak.
        if (payloadBytes == 0)
        {
            return;
        }

        PublishThreadCachePeak(generation);
        if (scoped)
        {
            Interlocked.Add(ref generation.ScopedInitializedPayloadBytes, payloadBytes);
        }
        long current = Interlocked.Add(ref generation.InitializedPayloadBytes, payloadBytes);
        long observedPeak = Volatile.Read(ref _peakInitializedPayloadBytes);
        while (current > observedPeak)
        {
            long actualPeak = Interlocked.CompareExchange(ref _peakInitializedPayloadBytes, current, observedPeak);
            if (actualPeak == observedPeak)
            {
                break;
            }
            observedPeak = actualPeak;
        }
    }

    internal static void RecordPayloadReturn(NativeGeneration generation, long payloadBytes, bool scoped)
    {
        // UGG override: UGG3105
        // Why: A lease without payload bytes has nothing to subtract from the payload counters.
        if (payloadBytes == 0)
        {
            return;
        }
        Interlocked.Add(ref generation.InitializedPayloadBytes, -payloadBytes);
        if (scoped)
        {
            Interlocked.Add(ref generation.ScopedInitializedPayloadBytes, -payloadBytes);
        }
    }

    private void AbortPoolInitialization(
        NativeGeneration generation,
        NativeAllocation allocation)
    {
        lock (_gate)
        {
            if (allocation.Lifecycle
                != NativeAllocationLifecycle.Initializing)
            {
                return;
            }

            allocation.ClearInitializedReferences();
            allocation.Lifecycle = NativeAllocationLifecycle.Returned;
            allocation.InitializedLength = 0;
            generation.Allocations.Remove(allocation.Id);
            if (allocation.IsScoped)
            {
                ReleaseLastScopedRecordLocked(generation, allocation);
            }
            else
            {
                generation.ReusableAllocations.Add(allocation);
                // UGG override: UGG7001
                // Why: A count of one means this record is the only reusable one, so it can be kept for the next lease's quick path.
                generation.HotPoolAllocation =
                    generation.ReusableAllocations.Count == 1
                    && generation.AvailableSlabs.Count == 0
                    && allocation.Slab is not null
                        ? allocation
                        : null;
            }

            if (allocation.Slab is not null && allocation.Length > 0)
            {
                generation.AddAvailableSlabOrdered(allocation.Slab);
            }

            generation.EndInitialization();
        }
    }

    internal NativeRegionAllocation LeaseBumpInitialized<T>(
        int length,
        int elementSize,
        nuint alignment,
        bool scoped,
        bool containsReferences,
        NativeLeaseInitializer<T> initializer)
    {
        return LeaseBumpInitializedCore(
            length,
            elementSize,
            alignment,
            scoped,
            containsReferences,
            initializer);
    }

    // The creating thread's range filled with one value, or left unwritten,
    // without an initializer callback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe NativeArenaAllocation LeaseArenaBumpFilled<T>(
        int length,
        int elementSize,
        nuint alignment,
        T value,
        bool fill)
        where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        nuint byteLength = CalculateArenaByteLength(
            length,
            elementSize);
        NativeGeneration generation = BeginArenaBumpReservation(
            "Scratch");
        NativeArenaAllocation allocation =
            ReserveArenaBumpRangeSafe(
                generation,
                length,
                byteLength,
                alignment);
        try
        {
            _ = checked(Volatile.Read(ref generation.InitializedPayloadBytes) + checked((long)byteLength));
            if (fill)
            {
                // UGG override: UGG4002
                // Why: The reserved range is untyped native memory, so it is viewed as the element type here to fill it.
                new Span<T>((void*)allocation.Pointer, length).Fill(value);
            }

            RecordInitialization(generation, checked((long)byteLength), scoped: false);
        }
        catch
        {
            RollBackArenaBumpReservation(
                generation,
                allocation);
            throw;
        }
        finally
        {
            FinishArenaBumpInitialization();
        }

        return allocation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeArenaAllocation LeaseArenaBumpInitialized<T>(
        int length,
        int elementSize,
        nuint alignment,
        NativeLeaseInitializer<T> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        nuint byteLength = CalculateArenaByteLength(
            length,
            elementSize);
        NativeGeneration generation = BeginArenaBumpReservation(
            "Scratch");
        NativeArenaAllocation allocation =
            ReserveArenaBumpRangeSafe(
                generation,
                length,
                byteLength,
                alignment);
        InitializeArenaBumpRange(
            generation,
            allocation,
            length,
            byteLength,
            initializer);
        return allocation;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeArenaAllocation
        LeaseArenaScopedBumpInitialized<T>(
            int length,
            int elementSize,
            nuint alignment,
            NativeLeaseInitializer<T> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        nuint byteLength = CalculateArenaByteLength(
            length,
            elementSize);
        NativeGeneration generation = BeginArenaBumpReservation(
            "LeaseScoped");
        NativeArenaAllocation allocation =
            ReserveArenaScopedBumpRangeSafe(
                generation,
                length,
                byteLength,
                alignment);
        InitializeArenaScopedBumpRange(
            generation,
            allocation,
            length,
            byteLength,
            initializer);
        return allocation;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializeArenaScopedBumpRange<T>(
        NativeGeneration generation,
        NativeArenaAllocation allocation,
        int length,
        nuint byteLength,
        NativeLeaseInitializer<T> initializer)
    {
        int initializedLength = 0;
        try
        {
            _ = checked(Volatile.Read(ref generation.InitializedPayloadBytes) + checked((long)byteLength));
            NativeLeaseWriter<T> writer = new(
                allocation.Pointer,
                length,
                ref initializedLength);
            initializer(writer);
            if (initializedLength != length)
            {
                throw new InvalidOperationException(
                    "The native lease initializer did not write all logical elements.");
            }

            RecordInitialization(generation, checked((long)byteLength), scoped: true);
            generation.FastArenaScopedActive = true;
        }
        catch
        {
            RollBackArenaScopedBumpReservation(
                generation,
                allocation);
            throw;
        }
        finally
        {
            FinishArenaBumpInitialization();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializeArenaBumpRange<T>(
        NativeGeneration generation,
        NativeArenaAllocation allocation,
        int length,
        nuint byteLength,
        NativeLeaseInitializer<T> initializer)
    {
        int initializedLength = 0;
        try
        {
            _ = checked(Volatile.Read(ref generation.InitializedPayloadBytes) + checked((long)byteLength));
            NativeLeaseWriter<T> writer = new(
                allocation.Pointer,
                length,
                ref initializedLength);
            initializer(writer);
            if (initializedLength != length)
            {
                throw new InvalidOperationException(
                    "The native lease initializer did not write all logical elements.");
            }

            RecordInitialization(generation, checked((long)byteLength), scoped: false);
        }
        catch
        {
            RollBackArenaBumpReservation(
                generation,
                allocation);
            throw;
        }
        finally
        {
            FinishArenaBumpInitialization();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeArenaAllocation ReserveArenaBumpRangeSafe(
        NativeGeneration generation,
        int length,
        nuint byteLength,
        nuint alignment)
    {
        try
        {
            return ReserveArenaBumpRange(
                generation,
                length,
                byteLength,
                alignment);
        }
        catch
        {
            FinishArenaBumpInitialization();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeArenaAllocation
        ReserveArenaScopedBumpRangeSafe(
            NativeGeneration generation,
            int length,
            nuint byteLength,
            nuint alignment)
    {
        try
        {
            return ReserveArenaScopedBumpRange(
                generation,
                length,
                byteLength,
                alignment);
        }
        catch
        {
            RollBackArenaScopedBumpReservation(
                generation,
                default);
            FinishArenaBumpInitialization();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeGeneration BeginArenaBumpReservation(
        string operation)
    {
        if (Volatile.Read(
                ref _arenaFastInitializerActive)
            != 0)
        {
            ThrowArenaFastInitializerInUse(operation);
        }

        Volatile.Write(
            ref _arenaFastInitializerActive,
            1);
        NativeGeneration? generation = _arenaFastGeneration;
        if (Volatile.Read(
                ref _arenaFastBoundaryClosing)
                != 0
            || generation is null)
        {
            generation = EnterArenaInitializationSlowSafe(
                operation);
        }
        else if (!ReferenceEquals(
                Volatile.Read(ref _current),
                generation)
            || _lifecycle != NativeOwnerLifecycle.Active)
        {
            generation = EnterArenaInitializationSlowSafe(
                operation);
        }
        else if (Volatile.Read(
                ref generation.ArenaInitializationsInProgress)
            != 0)
        {
            generation = EnterArenaInitializationSlowSafe(
                operation);
        }

        return generation;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeGeneration EnterArenaInitializationSlowSafe(
        string operation)
    {
        try
        {
            return EnterArenaInitializationSlow(operation);
        }
        catch
        {
            FinishArenaBumpInitialization();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeGeneration EnterArenaInitializationSlow(
        string operation)
    {
        lock (_gate)
        {
            NativeOwnerHistory.Increment(ref _arenaFastSlowPathCount, ref _historyOverflowed);
            NativeGeneration generation = EnsureActiveLocked(
                operation, 0, 0);
            if (_kind != NativeOwnerKind.Arena)
            {
                throw CreateStateException(
                    operation,
                    "This owner does not have an Arena scratch lane.",
                    0);
            }

            if (Volatile.Read(
                    ref _arenaFastBoundaryClosing)
                != 0)
            {
                throw CreateInUseException(
                    operation,
                    generation.Number,
                    0,
                    generation.ActiveOperations,
                    "The Arena is in a lane-boundary transition.");
            }

            if (!ReferenceEquals(
                    _arenaFastGeneration,
                    generation))
            {
                _arenaFastGeneration = generation;
                _arenaFastSegment = null;
                _arenaFastCursor = 0;
                _arenaFastScopedSegment = null;
            }

            // Other threads' unscoped locked initializers do not stop the owner's
            // lane: none of them gives back a range placed before the lane's
            // (see AbortBumpInitialization). Any other one in progress does, as
            // does one this thread is running.
            int pending = generation.InitializationsInProgress;
            if (pending != 0
                && (pending != generation.UnscopedLockedInitializers
                    || generation.HasLockedInitializer(NativeThreadIdentity.Current)))
            {
                throw CreateInUseException(
                    operation,
                    generation.Number,
                    0,
                    generation.ActiveOperations,
                    "A different native lease initializer is already active.");
            }

            if (HasArenaTransferInitializer(generation))
            {
                throw CreateInUseException(
                    operation,
                    generation.Number,
                    0,
                    generation.ActiveOperations,
                    "An Arena transfer initializer is already active.");
            }

            return generation;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeArenaAllocation ReserveArenaBumpRange(
        NativeGeneration generation,
        int length,
        nuint byteLength,
        nuint alignment)
    {
        if (byteLength == 0)
        {
            return new NativeArenaAllocation(
                generation,
                IntPtr.Zero,
                _arenaFastCursor,
                length);
        }

        NativeBumpSegment? previousSegment =
            _arenaFastSegment;
        nuint previousCursor = _arenaFastCursor;
        NativeBumpSegment? createdSegment = null;
        NativeBumpSegment? segment = previousSegment;
        nuint aligned = segment is null
            ? 0
            : AlignArenaRange(
                _arenaFastCursor,
                segment.HighCursor,
                byteLength,
                alignment);
        // UGG override: UGG1003
        // Why: A lane without a segment, or without room for the aligned range, needs a new segment.
        if (segment is null
            || aligned > segment.HighCursor
            || byteLength
                > segment.HighCursor - aligned)
        {
            segment = GrowArenaBumpLane(
                generation,
                byteLength,
                alignment,
                out createdSegment);
            aligned = AlignArenaBumpCursor(
                _arenaFastCursor,
                alignment);
        }

        nuint originalCursor = _arenaFastCursor;
        nuint end = checked(aligned + byteLength);
        _arenaFastCursor = end;
        segment.LowCursor = end;
        if (createdSegment is not null)
        {
            _arenaFastRollbackPreviousSegment = previousSegment;
            _arenaFastRollbackCreatedSegment = createdSegment;
            _arenaFastRollbackPreviousCursor = previousCursor;
        }

        return new NativeArenaAllocation(
            generation,
            AddPointer(segment.Segment.Pointer, aligned),
            originalCursor,
            length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeArenaAllocation
        ReserveArenaScopedBumpRange(
            NativeGeneration generation,
            int length,
            nuint byteLength,
            nuint alignment)
    {
        if (!generation.FastArenaScopedActive)
        {
            if (!generation.ScopedBaselineActive)
            {
                generation.ScopedTouchedSegments.Clear();
                generation.ScopedBaselineActive = true;
            }

        }

        if (byteLength == 0)
        {
            return new NativeArenaAllocation(
                generation,
                IntPtr.Zero,
                OriginalCursor: 0,
                length,
                generation.ScopeEpoch);
        }

        NativeBumpSegment? previousSegment =
            _arenaFastScopedSegment;
        NativeBumpSegment? createdSegment = null;
        NativeBumpSegment? segment = previousSegment;
        nuint offset = 0;
        if (segment is null
            || !TryCalculateArenaScopedOffset(
                segment,
                byteLength,
                alignment,
                out offset))
        {
            segment = GrowArenaScopedBumpLane(
                generation,
                byteLength,
                alignment,
                out createdSegment);
            if (!TryCalculateArenaScopedOffset(
                    segment,
                    byteLength,
                    alignment,
                    out offset))
            {
                throw new InvalidOperationException(
                    "The Arena scoped lane growth did not provide sufficient storage.");
            }
        }

        nuint originalCursor = segment.HighCursor;
        if (createdSegment is not null)
        {
            _arenaFastScopedRollbackPreviousSegment =
                previousSegment;
            _arenaFastScopedRollbackCreatedSegment =
                createdSegment;
        }
        if (segment.PendingScopeEpoch
            != generation.ScopeEpoch)
        {
            generation.ScopedTouchedSegments.EnsureCapacity(
                checked(
                    generation.ScopedTouchedSegments.Count
                    + 1));
            generation.ScopedTouchedSegments.Add(segment);
            segment.BeginPendingScopeRange(
                generation.ScopeEpoch,
                offset,
                originalCursor);
            _arenaFastScopedRollbackStartedSegment = true;
        }

        segment.HighCursor = offset;
        return new NativeArenaAllocation(
            generation,
            AddPointer(segment.Segment.Pointer, offset),
            originalCursor,
            length,
            generation.ScopeEpoch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCalculateArenaScopedOffset(
        NativeBumpSegment segment,
        nuint byteLength,
        nuint alignment,
        out nuint offset)
    {
        offset = 0;
        if (segment.IsArenaTransferSegment
            || segment.HighCursor < segment.LowCursor
            || byteLength
                > segment.HighCursor - segment.LowCursor)
        {
            return false;
        }

        offset = AlignDown(
            segment.HighCursor - byteLength,
            alignment);
        return offset >= segment.LowCursor
            && byteLength
                <= segment.HighCursor - offset;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeBumpSegment GrowArenaBumpLane(
        NativeGeneration generation,
        nuint byteLength,
        nuint alignment,
        out NativeBumpSegment? createdSegment)
    {
        lock (_gate)
        {
            NativeOwnerHistory.Increment(ref _arenaFastSlowPathCount, ref _historyOverflowed);
            if (!ReferenceEquals(generation, _current)
                || _lifecycle != NativeOwnerLifecycle.Active)
            {
                throw CreateStateException(
                    "Scratch",
                    "The Arena changed before its scratch range grew.",
                    0);
            }

            nuint requiredBytes =
                RequiredFreshBumpBytes(
                    byteLength,
                    alignment);
            NativeBumpSegment? scoped =
                _arenaFastScopedSegment;
            if (scoped is not null
                && scoped.HighCursor >= scoped.LowCursor)
            {
                nuint scopedCursor = AlignArenaBumpCursor(
                    scoped.LowCursor,
                    alignment);
                if (scopedCursor <= scoped.HighCursor
                    && byteLength
                        <= scoped.HighCursor - scopedCursor)
                {
                    _arenaFastSegment = scoped;
                    _arenaFastCursor = scoped.LowCursor;
                    createdSegment = null;
                    return scoped;
                }
            }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeBumpSegment candidate in
                generation.BumpSegments)
            {
                if (candidate.IsArenaFastSegment
                    || candidate.IsArenaTransferSegment
                    || candidate.HighCursor
                        < candidate.LowCursor)
                {
                    continue;
                }

                nuint candidateCursor =
                    AlignArenaBumpCursor(
                        candidate.LowCursor,
                        alignment);
                if (candidateCursor > candidate.HighCursor
                    || byteLength
                        > candidate.HighCursor - candidateCursor)
                {
                    continue;
                }

                candidate.IsArenaFastSegment = true;
                _arenaFastSegment = candidate;
                _arenaFastCursor = candidate.LowCursor;
                createdSegment = null;
                return candidate;
            }
#pragma warning restore HLQ012

            nuint segmentBytes = ChooseBumpSegmentBytes(
                generation,
                requiredBytes);
            NativeBumpSegment bump = AllocateBumpSegmentLocked(
                generation, segmentBytes, requiredBytes, "arena lane growth", _lifecycle);
            NativeSegment segment = bump.Segment;
            bump.IsArenaFastSegment = true;
            try
            {
                AppendBumpSegmentLocked(generation, bump);
                generation.Owner.AddSegment(segment);
                NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
                _arenaFastSegment = bump;
                _arenaFastCursor = 0;
                createdSegment = bump;
                return bump;
            }
            catch
            {
                generation.BumpSegments.Remove(bump);
                generation.Owner.RemoveSegment(segment);
                segment.FreeNow();
                ResetBumpTraversal(generation);
                throw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeBumpSegment GrowArenaScopedBumpLane(
        NativeGeneration generation,
        nuint byteLength,
        nuint alignment,
        out NativeBumpSegment? createdSegment)
    {
        lock (_gate)
        {
            NativeOwnerHistory.Increment(ref _arenaFastSlowPathCount, ref _historyOverflowed);
            if (!ReferenceEquals(generation, _current)
                || _lifecycle != NativeOwnerLifecycle.Active)
            {
                throw CreateStateException(
                    "LeaseScoped",
                    "The Arena changed before its scoped range grew.",
                    0);
            }

            NativeBumpSegment? ordinary =
                _arenaFastSegment;
            if (ordinary is not null
                && TryCalculateArenaScopedOffset(
                    ordinary,
                    byteLength,
                    alignment,
                    out _))
            {
                ordinary.IsArenaFastSegment = true;
                _arenaFastScopedSegment = ordinary;
                createdSegment = null;
                return ordinary;
            }

            for (int index =
                    generation.BumpSegments.Count - 1;
                index >= 0;
                index--)
            {
                NativeBumpSegment candidate =
                    generation.BumpSegments[index];
                if (!TryCalculateArenaScopedOffset(
                        candidate,
                        byteLength,
                        alignment,
                        out _))
                {
                    continue;
                }

                candidate.IsArenaFastSegment = true;
                _arenaFastScopedSegment = candidate;
                createdSegment = null;
                return candidate;
            }

            nuint requiredBytes =
                RequiredFreshBumpBytes(
                    byteLength,
                    alignment);
            nuint segmentBytes = ChooseBumpSegmentBytes(
                generation,
                requiredBytes);
            NativeBumpSegment bump = AllocateBumpSegmentLocked(
                generation, segmentBytes, requiredBytes, "arena scoped lane growth", _lifecycle);
            NativeSegment segment = bump.Segment;
            bump.IsArenaFastSegment = true;
            try
            {
                AppendBumpSegmentLocked(generation, bump);
                generation.Owner.AddSegment(segment);
                NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
                _arenaFastScopedSegment = bump;
                createdSegment = bump;
                return bump;
            }
            catch
            {
                generation.BumpSegments.Remove(bump);
                generation.Owner.RemoveSegment(segment);
                segment.FreeNow();
                ResetBumpTraversal(generation);
                throw;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RollBackArenaBumpReservation(
        NativeGeneration generation,
        NativeArenaAllocation allocation)
    {
        // UGG override: UGG3105
        // Why: Nothing was reserved, so there is nothing to roll back.
        if (allocation.Pointer == IntPtr.Zero)
        {
            return;
        }

        if (_arenaFastRollbackCreatedSegment is null)
        {
            _arenaFastCursor = allocation.OriginalCursor;
            // UGG override: UGG4003
            // Why: A reservation with a pointer leaves its segment here, and trimming is refused while the initializer runs.
            _arenaFastSegment!.LowCursor =
                allocation.OriginalCursor;
            return;
        }

        lock (_gate)
        {
            NativeBumpSegment created =
                _arenaFastRollbackCreatedSegment;
            generation.BumpSegments.Remove(created);
            generation.Owner.RemoveSegment(
                created.Segment);
            created.IsArenaFastSegment = false;
            created.Segment.FreeNow();
            _arenaFastSegment = _arenaFastRollbackPreviousSegment;
            _arenaFastCursor = _arenaFastRollbackPreviousCursor;
            ResetBumpTraversal(generation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RollBackArenaScopedBumpReservation(
        NativeGeneration generation,
        NativeArenaAllocation allocation)
    {
        _ = allocation;
        NativeBumpSegment? created =
            _arenaFastScopedRollbackCreatedSegment;
        if (_arenaFastScopedRollbackStartedSegment)
        {
            // UGG override: UGG4003
            // Why: This flag is set only after a range was placed in the scoped segment, which stays set while the initializer runs.
            NativeBumpSegment segment =
                _arenaFastScopedSegment!;
            int lastIndex =
                generation.ScopedTouchedSegments.Count - 1;
            if (lastIndex >= 0
                && ReferenceEquals(
                    generation.ScopedTouchedSegments[lastIndex],
                    segment))
            {
                generation.ScopedTouchedSegments.RemoveAt(
                    lastIndex);
            }

            segment.ClearPendingScopeRange();
        }

        if (created is not null)
        {
            lock (_gate)
            {
                generation.BumpSegments.Remove(created);
                generation.Owner.RemoveSegment(
                    created.Segment);
                created.IsArenaFastSegment = false;
                created.Segment.FreeNow();
                _arenaFastScopedSegment =
                    _arenaFastScopedRollbackPreviousSegment;
                ResetBumpTraversal(generation);
            }
        }
        else if (allocation.Pointer != IntPtr.Zero)
        {
            // UGG override: UGG4003
            // Why: A reservation with a pointer leaves its segment here, and trimming is refused while the initializer runs.
            _arenaFastScopedSegment!.HighCursor =
                allocation.OriginalCursor;
        }

        if (!generation.FastArenaScopedActive
            && generation.ScopedRecordCount == 0
            && generation.ScopedTouchedSegments.Count == 0)
        {
            generation.ScopedBaselineActive = false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void FinishArenaBumpInitialization()
    {
        if (_arenaFastRollbackCreatedSegment is not null)
        {
            _arenaFastRollbackPreviousSegment = null;
            _arenaFastRollbackCreatedSegment = null;
            _arenaFastRollbackPreviousCursor = 0;
        }

        if (_arenaFastScopedRollbackCreatedSegment is not null)
        {
            _arenaFastScopedRollbackPreviousSegment = null;
            _arenaFastScopedRollbackCreatedSegment = null;
        }

        if (_arenaFastScopedRollbackStartedSegment)
        {
            _arenaFastScopedRollbackStartedSegment = false;
        }

        Volatile.Write(
            ref _arenaFastInitializerActive,
            0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint CalculateArenaByteLength(
        int length,
        int elementSize)
    {
        uint unsignedLength = (uint)length;
        uint unsignedElementSize = (uint)elementSize;
        // UGG override: UGG7001
        // Why: Only in a 32-bit process can this product exceed the native size, so it is checked there.
        if (IntPtr.Size == 4)
        {
            ulong byteLength =
                (ulong)unsignedLength * unsignedElementSize;
            if (byteLength > uint.MaxValue)
            {
                ThrowArenaByteLengthOverflow();
            }
        }

        return (nuint)unsignedLength * unsignedElementSize;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowArenaByteLengthOverflow() =>
        throw new OverflowException(
            "The arena allocation byte count overflows native addressable storage.");

    // A range of 1 KiB or more takes a vector-aligned offset when it fits
    // below the limit (segments are cache-line aligned); otherwise the element
    // alignment decides, as for every range. See NativeVectorAlignment.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint AlignArenaRange(
        nuint cursor,
        nuint limit,
        nuint byteLength,
        nuint alignment)
    {
        if (byteLength >= NativeVectorAlignment.MinimumBytes)
        {
            nuint vector = AlignArenaBumpCursor(cursor, NativeVectorAlignment.For(byteLength, alignment));
            if (vector <= limit && byteLength <= limit - vector)
            {
                return vector;
            }
        }

        return AlignArenaBumpCursor(cursor, alignment);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint AlignArenaBumpCursor(
        nuint value,
        nuint alignment)
    {
        nuint mask = alignment - 1;
        return checked(value + mask) & ~mask;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void ThrowArenaFastInitializerInUse(
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation =
                EnsureActiveLocked(operation, 0, 0);
            throw CreateInUseException(
                operation,
                generation.Number,
                0,
                generation.ActiveOperations,
                "An Arena scratch initializer is already active on this lane.");
        }
    }

    private static unsafe IntPtr AddPointer(
        IntPtr pointer,
        nuint offset) =>
        (IntPtr)((byte*)pointer + checked((nint)offset));

    internal static IntPtr AddArenaTransferPointer(
        IntPtr pointer,
        nuint offset) =>
        AddPointer(pointer, offset);

    internal NativeArenaTransferBatchState CreateArenaTransferBatch(
        int slotCount,
        int length,
        int elementSize,
        nuint alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(slotCount);
        ValidateBumpInitializationArguments(
            length,
            elementSize,
            alignment);
        nuint storageBytes = CalculateByteLength(
            length,
            elementSize,
            "Arena transfer batch allocation");
        nuint stride = storageBytes == 0
            ? 0
            : AlignUp(storageBytes, alignment);
        nuint totalBytes = storageBytes == 0
            ? 0
            : checked(
                checked(stride * (nuint)(uint)(slotCount - 1))
                + storageBytes);
        NativeArenaTransferBatchSlot[] batchSlots =
            new NativeArenaTransferBatchSlot[slotCount];

        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                "CreateTransferBatch", 0, 0);
            if (_kind != NativeOwnerKind.Arena)
            {
                throw CreateStateException(
                    "CreateTransferBatch",
                    "Only NativeArena has fixed transfer batches.",
                    0);
            }

            BeginArenaFastBoundary();
            int activeOperations =
                generation.CloseOperationAdmission();
            try
            {
                if (activeOperations != 0
                    || generation.LeaseReturnsInProgress != 0
                    || generation.InitializationsInProgress != 0
                    || HasArenaFastInitializer()
                    || HasArenaFastHazard(generation))
                {
                    throw CreateInUseException(
                        "CreateTransferBatch",
                        generation.Number,
                        0,
                        activeOperations,
                        "The Arena has an active operation during batch setup.");
                }

                if (!ReferenceEquals(
                        _arenaFastGeneration,
                        generation))
                {
                    _arenaFastGeneration = generation;
                    _arenaFastSegment = null;
                    _arenaFastCursor = 0;
                    _arenaFastScopedSegment = null;
                }

                generation.ArenaTransferBatches.EnsureCapacity(
                    checked(
                        generation.ArenaTransferBatches.Count + 1));
                NativeArenaTransferBatchState[] published =
                    new NativeArenaTransferBatchState[
                        checked(
                            generation.ArenaTransferBatches.Count
                            + 1)];
                generation.ArenaTransferBatchSnapshot.CopyTo(
                    published,
                    0);
                NativeBumpSegment? segment = null;
                nuint batchOffset = 0;
                if (totalBytes != 0)
                {
                    segment = ReserveArenaTransferBatchStorageLocked(
                        generation,
                        totalBytes,
                        alignment,
                        out batchOffset);
                }

                // UGG override: UGG4003
                // Why: A positive byte total reserved this segment just above, and only a positive total reads its address.
                IntPtr basePointer = totalBytes == 0
                    ? IntPtr.Zero
                    : AddPointer(
                        segment!.Segment.Pointer,
                        batchOffset);
                NativeArenaTransferBatchState batch = new(
                    this,
                    generation,
                    segment,
                    basePointer,
                    batchSlots,
                    length,
                    storageBytes,
                    stride);
                published[^1] = batch;
                generation.ArenaTransferBatches.Add(batch);
                generation.PublishArenaTransferBatches(published);
                _arenaTransferSlotCreationCount = checked(
                    _arenaTransferSlotCreationCount + slotCount);
                return batch;
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    private NativeBumpSegment ReserveArenaTransferBatchStorageLocked(
        NativeGeneration generation,
        nuint totalBytes,
        nuint alignment,
        out nuint offset)
    {
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment candidate in
            generation.BumpSegments)
        {
            if (candidate.IsArenaFastSegment
                || (!candidate.IsArenaTransferSegment
                    && !candidate.IsCompletelyIdle))
            {
                continue;
            }

            nuint candidateOffset = AlignUp(
                candidate.LowCursor,
                alignment);
            if (candidateOffset > candidate.HighCursor
                || totalBytes
                    > candidate.HighCursor - candidateOffset)
            {
                continue;
            }

            candidate.LowCursor = checked(
                candidateOffset + totalBytes);
            candidate.IsArenaTransferSegment = true;
            _arenaTransferCentralSegment = candidate;
            offset = candidateOffset;
            return candidate;
        }
#pragma warning restore HLQ012

        nuint segmentBytes = Math.Max(
            RequiredFreshBumpBytes(totalBytes, alignment),
            DefaultBumpSegmentBytes);
        NativeBumpSegment created = AllocateBumpSegmentLocked(
            generation, segmentBytes, RequiredFreshBumpBytes(totalBytes, alignment),
            "arena transfer batch growth", _lifecycle);
        NativeSegment nativeSegment = created.Segment;
        created.IsArenaTransferSegment = true;
        try
        {
            AppendBumpSegmentLocked(generation, created);
            generation.Owner.AddSegment(nativeSegment);
            NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
            offset = AlignUp(created.LowCursor, alignment);
            created.LowCursor = checked(offset + totalBytes);
            _arenaTransferCentralSegment = created;
            return created;
        }
        catch
        {
            generation.BumpSegments.Remove(created);
            generation.Owner.RemoveSegment(nativeSegment);
            nativeSegment.FreeNow();
            ResetBumpTraversal(generation);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryBeginArenaTransferBatchInitialization(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        out NativeArenaTransferBatchReservation reservation)
    {
        reservation = default;
        if (!IsArenaTransferBatchFastPathOpen(batch)
            || !batch.TryBeginInitialization(
                slotIndex,
                out long authority))
        {
            return false;
        }

        if (!IsArenaTransferBatchFastPathOpen(batch))
        {
            batch.AbortInitialization(slotIndex, authority);
            return false;
        }

        reservation = new NativeArenaTransferBatchReservation(
            batch,
            slotIndex,
            authority,
            batch.GetPointer(slotIndex),
            batch.Length);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal NativeArenaTransferBatchReservation
        BeginArenaTransferBatchInitializationSlow<T>(
        NativeArenaTransferBatchState batch,
        int slotIndex)
        where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentOutOfRangeException.ThrowIfNegative(slotIndex);
        if (!ReferenceEquals(batch.Owner, this)
            || (uint)slotIndex >= (uint)batch.Count)
        {
            throw new ArgumentException(
                "The transfer batch does not belong to this Arena.",
                nameof(batch));
        }

        NativeGeneration generation =
            BeginArenaTransferBatchInitialization();
        long authority = 0;
        bool initializing = false;
        try
        {
            if (!ReferenceEquals(batch.Generation, generation))
            {
                throw CreateReturnedException(
                    "ScratchTransferable",
                    batch.Generation.Number,
                    _generation,
                    0,
                    "The transfer batch belongs to an inactive generation.");
            }

            if (!batch.TryBeginInitialization(
                    slotIndex,
                    out authority))
            {
                throw CreateInUseException(
                    "ScratchTransferable",
                    generation.Number,
                    batch.Authority(slotIndex),
                    batch.ActiveOperations(slotIndex),
                    "The fixed transfer slot is already active.");
            }

            initializing = true;
            if (!IsArenaTransferBatchOpen(batch))
            {
                throw CreateArenaTransferBatchUnavailable(
                    batch,
                    authority,
                    "ScratchTransferable");
            }

            IntPtr pointer = batch.GetPointer(slotIndex);
            return new NativeArenaTransferBatchReservation(
                batch,
                slotIndex,
                authority,
                pointer,
                batch.Length);
        }
        catch
        {
            if (initializing)
            {
                batch.AbortInitialization(
                    slotIndex,
                    authority);
            }

            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeArenaTransferBatchReservation
        PublishArenaTransferBatchInitialization(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority,
        IntPtr pointer,
        int length)
    {
        if (!IsArenaTransferBatchFastPathOpen(batch)
            || !batch.TryPublishInitialization(
                slotIndex,
                authority))
        {
            throw CreateArenaTransferBatchUnavailable(
                batch,
                authority,
                "ScratchTransferable");
        }

        RecordInitialization(batch.Generation, checked((long)batch.StorageBytes), scoped: false);
        return new NativeArenaTransferBatchReservation(
            batch,
            slotIndex,
            authority,
            pointer,
            length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "The batch transition remains an operation on its owner capability.")]
    internal void AbortArenaTransferBatchInitialization(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority) =>
        batch.AbortInitialization(slotIndex, authority);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeArenaTransferBatchOperationToken
        EnterArenaTransferBatchOperation(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority,
        string operation)
    {
        if (IsArenaTransferBatchFastPathOpen(batch)
            && batch.TryEnterOperation(
                slotIndex,
                authority))
        {
            if (IsArenaTransferBatchFastPathOpen(batch))
            {
                return new NativeArenaTransferBatchOperationToken(
                    this,
                    batch,
                    slotIndex);
            }

            ExitArenaTransferBatchOperation(
                batch,
                slotIndex);
        }

        return EnterArenaTransferBatchOperationSlow(
            batch,
            slotIndex,
            authority,
            operation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeArenaTransferBatchOperationToken
        EnterArenaTransferBatchOperationSlow(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority,
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                batch.Generation.Number,
                authority);
            if (Volatile.Read(
                    ref _arenaFastBoundaryClosing) != 0)
            {
                throw CreateInUseException(
                    operation,
                    batch.Generation.Number,
                    authority,
                    batch.ActiveOperations(slotIndex),
                    "The Arena is in a lane-boundary transition.");
            }

            if (!ReferenceEquals(generation, batch.Generation)
                || !batch.IsValid
                || !batch.TryEnterOperation(
                    slotIndex,
                    authority))
            {
                throw CreateReturnedException(
                    operation,
                    batch.Generation.Number,
                    _generation,
                    authority,
                    "The fixed transfer slot is not active.");
            }

            return new NativeArenaTransferBatchOperationToken(
                this,
                batch,
                slotIndex);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitArenaTransferBatchOperation(
        NativeArenaTransferBatchState batch,
        int slotIndex)
    {
        _ = batch.ExitOperation(slotIndex);
        NativeGeneration generation = batch.Generation;
        // UGG override: UGG3105
        // Why: Only a detached or retired generation is drained here; otherwise it is still current and its memory stays with the owner until retirement or disposal.
        if (!generation.MemoryDetached
            && ReferenceEquals(
                Volatile.Read(ref _current),
                generation))
        {
            return;
        }

        lock (_gate)
        {
            FinishOperationExitLocked(generation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long MoveArenaTransferBatchLease(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority,
        string operation)
    {
        if (!IsArenaTransferBatchFastPathOpen(batch))
        {
            throw CreateArenaTransferBatchUnavailable(
                batch,
                authority,
                operation);
        }

        NativeArenaTransferBatchTransition transition =
            batch.TryMove(
                slotIndex,
                authority,
                out long nextAuthority);
        if (transition == NativeArenaTransferBatchTransition.Success)
        {
            if (IsArenaTransferBatchFastPathOpen(batch))
            {
                return nextAuthority;
            }

            _ = batch.TryReturn(
                slotIndex,
                nextAuthority);
            throw CreateArenaTransferBatchUnavailable(
                batch,
                nextAuthority,
                operation);
        }

        if (transition == NativeArenaTransferBatchTransition.InUse)
        {
            throw new InvalidOperationException(
                "The fixed transfer lease cannot move during an active callback.");
        }

        throw CreateArenaTransferBatchUnavailable(
            batch,
            authority,
            operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "The batch return remains an operation on its owner capability.")]
    internal void ReturnArenaTransferBatchLease(
        NativeArenaTransferBatchState batch,
        int slotIndex,
        long authority)
    {
        NativeArenaTransferBatchTransition transition =
            batch.TryReturn(slotIndex, authority);
        if (transition == NativeArenaTransferBatchTransition.InUse)
        {
            throw new InvalidOperationException(
                "The fixed transfer lease cannot return during an active callback.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsArenaTransferBatchOpen(
        NativeArenaTransferBatchState batch) =>
        batch.IsValid
        && _kind == NativeOwnerKind.Arena
        && Volatile.Read(ref _arenaFastBoundaryClosing) == 0
        && _lifecycle == NativeOwnerLifecycle.Active
        && ReferenceEquals(
            Volatile.Read(ref _current),
            batch.Generation);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsArenaTransferBatchFastPathOpen(
        NativeArenaTransferBatchState batch) =>
        batch.IsValid
        && Volatile.Read(ref _arenaFastBoundaryClosing) == 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Exception CreateArenaTransferBatchUnavailable(
        NativeArenaTransferBatchState batch,
        long authority,
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                batch.Generation.Number,
                authority);
            if (Volatile.Read(
                    ref _arenaFastBoundaryClosing) != 0)
            {
                return CreateInUseException(
                    operation,
                    batch.Generation.Number,
                    authority,
                    activeOperationCount: 0,
                    "The Arena is in a lane-boundary transition.");
            }

            return CreateReturnedException(
                operation,
                batch.Generation.Number,
                generation.Number,
                authority,
                "The fixed transfer slot is not active.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeGeneration BeginArenaTransferBatchInitialization()
    {
        NativeGeneration? generation =
            Volatile.Read(ref _current);
        if (_kind == NativeOwnerKind.Arena
            && generation is not null
            && _lifecycle == NativeOwnerLifecycle.Active
            && Volatile.Read(
                ref _arenaFastBoundaryClosing) == 0
            && Volatile.Read(
                ref _arenaFastInitializerActive) == 0
            && Volatile.Read(
                ref generation.ArenaInitializationsInProgress) == 0)
        {
            return generation;
        }

        return BeginArenaTransferBatchInitializationSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeGeneration
        BeginArenaTransferBatchInitializationSlow()
    {
        lock (_gate)
        {
            _arenaTransferSlowPathCount = checked(
                _arenaTransferSlowPathCount + 1);
            NativeGeneration generation = EnsureActiveLocked(
                "TransferBatch.Initialize", 0, 0);
            if (_kind != NativeOwnerKind.Arena)
            {
                throw CreateStateException(
                    "TransferBatch.Initialize",
                    "Only NativeArena has fixed transfer batches.",
                    0);
            }

            if (Volatile.Read(
                    ref _arenaFastInitializerActive) != 0
                || generation.InitializationsInProgress != 0)
            {
                throw CreateInUseException(
                    "TransferBatch.Initialize",
                    generation.Number,
                    0,
                    generation.ActiveOperations,
                    "A different native lease initializer is already active.");
            }

            if (Volatile.Read(
                    ref _arenaFastBoundaryClosing) != 0)
            {
                throw CreateInUseException(
                    "TransferBatch.Initialize",
                    generation.Number,
                    0,
                    generation.ActiveOperations,
                    "The Arena is in a lane-boundary transition.");
            }

            return generation;
        }
    }

    private NativeRegionAllocation LeaseBumpInitializedCore<T>(
        int length,
        int elementSize,
        nuint alignment,
        bool scoped,
        bool containsReferences,
        NativeLeaseInitializer<T> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        NativeBumpInitialization reservation = BeginBumpInitialization(
            length,
            elementSize,
            alignment,
            scoped,
            containsReferences);
        int initializedLength = 0;
        try
        {
            NativeLeaseWriter<T> writer = new(
                reservation.Allocation,
                ref initializedLength);
            initializer(writer);
            reservation.Allocation.InitializedLength = initializedLength;
            CompleteBumpInitialization(reservation);
            return reservation.Lease;
        }
        catch
        {
            reservation.Allocation.InitializedLength = initializedLength;
            AbortBumpInitialization(reservation);
            throw;
        }
    }

    internal bool BeginBumpInitializationGroup(
        ref NativeBumpInitializationGroupBuffer reservations,
        int firstLength,
        int firstElementSize,
        nuint firstAlignment,
        bool firstContainsReferences,
        int secondLength,
        int secondElementSize,
        nuint secondAlignment,
        bool secondContainsReferences,
        int thirdLength,
        int thirdElementSize,
        nuint thirdAlignment,
        bool thirdContainsReferences,
        int fourthLength,
        int fourthElementSize,
        nuint fourthAlignment,
        bool fourthContainsReferences,
        bool continueExistingGroup,
        bool useSingleInitializationAdmission,
        NativeGeneration? sourceGeneration,
        NativeAllocation? sourceAllocation,
        long sourceGenerationNumber,
        long sourceAllocationId)
    {
        NativeBumpBatchRequestBuffer requests = default;
        requests[0] = CreateBumpBatchRequest(
            firstLength,
            firstElementSize,
            firstAlignment,
            firstContainsReferences);
        requests[1] = CreateBumpBatchRequest(
            secondLength,
            secondElementSize,
            secondAlignment,
            secondContainsReferences);
        requests[2] = CreateBumpBatchRequest(
            thirdLength,
            thirdElementSize,
            thirdAlignment,
            thirdContainsReferences);
        requests[3] = CreateBumpBatchRequest(
            fourthLength,
            fourthElementSize,
            fourthAlignment,
            fourthContainsReferences);

        if (_gate.IsHeldByCurrentThread)
        {
            return BeginBumpInitializationGroupLocked(
                ref requests,
                ref reservations[0],
                firstLength,
                firstElementSize,
                firstAlignment,
                firstContainsReferences,
                secondLength,
                secondElementSize,
                secondAlignment,
                secondContainsReferences,
                thirdLength,
                thirdElementSize,
                thirdAlignment,
                thirdContainsReferences,
                fourthLength,
                fourthElementSize,
                fourthAlignment,
                fourthContainsReferences,
                continueExistingGroup,
                useSingleInitializationAdmission,
                sourceGeneration,
                sourceAllocation,
                sourceGenerationNumber,
                sourceAllocationId);
        }

        lock (_gate)
        {
            return BeginBumpInitializationGroupLocked(
                ref requests,
                ref reservations[0],
                firstLength,
                firstElementSize,
                firstAlignment,
                firstContainsReferences,
                secondLength,
                secondElementSize,
                secondAlignment,
                secondContainsReferences,
                thirdLength,
                thirdElementSize,
                thirdAlignment,
                thirdContainsReferences,
                fourthLength,
                fourthElementSize,
                fourthAlignment,
                fourthContainsReferences,
                continueExistingGroup,
                useSingleInitializationAdmission,
                sourceGeneration,
                sourceAllocation,
                sourceGenerationNumber,
                sourceAllocationId);
        }
    }

    private bool
        BeginBumpInitializationGroupLocked(
            ref NativeBumpBatchRequestBuffer requests,
            ref NativeBumpInitialization firstReservation,
            int firstLength,
            int firstElementSize,
            nuint firstAlignment,
            bool firstContainsReferences,
            int secondLength,
            int secondElementSize,
            nuint secondAlignment,
            bool secondContainsReferences,
            int thirdLength,
            int thirdElementSize,
            nuint thirdAlignment,
            bool thirdContainsReferences,
            int fourthLength,
            int fourthElementSize,
            nuint fourthAlignment,
            bool fourthContainsReferences,
            bool continueExistingGroup,
            bool useSingleInitializationAdmission,
            NativeGeneration? sourceGeneration,
            NativeAllocation? sourceAllocation,
            long sourceGenerationNumber,
            long sourceAllocationId)
    {
        NativeGeneration generation =
            EnsureActiveLocked("InitializeScoped", 0, 0);
        ValidateInitializationSourceLocked(
            generation,
            sourceGeneration,
            sourceAllocation,
            sourceGenerationNumber,
            sourceAllocationId);
        // UGG override: UGG7001
        // Why: This group initializes four ranges, so all four are tried as one batch.
        if (useSingleInitializationAdmission
            && !continueExistingGroup
            && TryBeginBumpInitializationBatchLocked(
                generation,
                ref requests,
                ref firstReservation,
                4))
        {
            return true;
        }

        int expectedInitializations =
            continueExistingGroup ? 4 : 0;
        if (generation.InitializationsInProgress
            != expectedInitializations)
        {
            throw CreateInUseException(
                "InitializeScoped",
                generation.Number,
                0,
                generation.ActiveOperations,
                "A different native lease initializer is active.");
        }

        int reservationCount = 0;
        try
        {
            firstReservation =
                BeginBumpInitializationLocked(
                firstLength,
                firstAlignment,
                scoped: true,
                firstContainsReferences,
                allowExistingInitialization: true,
                CalculateByteLength(
                    firstLength,
                    firstElementSize,
                    "scoped allocation"));
            reservationCount = 1;
            Unsafe.Add(ref firstReservation, 1) =
                BeginBumpInitializationLocked(
                secondLength,
                secondAlignment,
                scoped: true,
                secondContainsReferences,
                allowExistingInitialization: true,
                CalculateByteLength(
                    secondLength,
                    secondElementSize,
                    "scoped allocation"));
            reservationCount = 2;
            Unsafe.Add(ref firstReservation, 2) =
                BeginBumpInitializationLocked(
                thirdLength,
                thirdAlignment,
                scoped: true,
                thirdContainsReferences,
                allowExistingInitialization: true,
                CalculateByteLength(
                    thirdLength,
                    thirdElementSize,
                    "scoped allocation"));
            reservationCount = 3;
            Unsafe.Add(ref firstReservation, 3) =
                BeginBumpInitializationLocked(
                fourthLength,
                fourthAlignment,
                scoped: true,
                fourthContainsReferences,
                allowExistingInitialization: true,
                CalculateByteLength(
                    fourthLength,
                    fourthElementSize,
                    "scoped allocation"));
            reservationCount = 4;

            generation.ScopedTouchedSegments.EnsureCapacity(
                checked(generation.ScopedTouchedSegments.Count + 4));
            int referenceAllocationCount =
                (firstContainsReferences ? 1 : 0)
                + (secondContainsReferences ? 1 : 0)
                + (thirdContainsReferences ? 1 : 0)
                + (fourthContainsReferences ? 1 : 0);
            generation.ScopedCleanupPending.EnsureCapacity(
                checked(
                    generation.ScopedCleanupPending.Count
                    + referenceAllocationCount));
            return false;
        }
        catch
        {
            if (reservationCount >= 4)
            {
                AbortBumpInitialization(
                    Unsafe.Add(ref firstReservation, 3));
            }

            if (reservationCount >= 3)
            {
                AbortBumpInitialization(
                    Unsafe.Add(ref firstReservation, 2));
            }

            if (reservationCount >= 2)
            {
                AbortBumpInitialization(
                    Unsafe.Add(ref firstReservation, 1));
            }

            if (reservationCount >= 1)
            {
                AbortBumpInitialization(
                    firstReservation);
            }

            throw;
        }
    }

    private void ValidateInitializationSourceLocked(
        NativeGeneration current,
        NativeGeneration? sourceGeneration,
        NativeAllocation? sourceAllocation,
        long sourceGenerationNumber,
        long sourceAllocationId)
    {
        if (sourceGeneration is null || sourceAllocation is null)
        {
            return;
        }

        if (!ReferenceEquals(current, sourceGeneration)
            || !IsDirectHandleActive(
                current,
                sourceAllocation,
                sourceGenerationNumber,
                sourceAllocationId))
        {
            throw CreateReturnedException(
                "InitializeScoped",
                sourceGenerationNumber,
                _generation,
                sourceAllocationId,
                "The source handle is stale.");
        }

    }

    internal bool BeginBumpInitializationOctet(
        ref NativeBumpInitializationBuffer reservations,
        int firstLength,
        int firstElementSize,
        nuint firstAlignment,
        bool firstContainsReferences,
        int secondLength,
        int secondElementSize,
        nuint secondAlignment,
        bool secondContainsReferences,
        int thirdLength,
        int thirdElementSize,
        nuint thirdAlignment,
        bool thirdContainsReferences,
        int fourthLength,
        int fourthElementSize,
        nuint fourthAlignment,
        bool fourthContainsReferences,
        int fifthLength,
        int fifthElementSize,
        nuint fifthAlignment,
        bool fifthContainsReferences,
        int sixthLength,
        int sixthElementSize,
        nuint sixthAlignment,
        bool sixthContainsReferences,
        int seventhLength,
        int seventhElementSize,
        nuint seventhAlignment,
        bool seventhContainsReferences,
        int eighthLength,
        int eighthElementSize,
        nuint eighthAlignment,
        bool eighthContainsReferences,
        NativeGeneration? sourceGeneration,
        NativeAllocation? sourceAllocation,
        long sourceGenerationNumber,
        long sourceAllocationId)
    {
        NativeBumpBatchRequestBuffer requests = default;
        requests[0] = CreateBumpBatchRequest(
            firstLength,
            firstElementSize,
            firstAlignment,
            firstContainsReferences);
        requests[1] = CreateBumpBatchRequest(
            secondLength,
            secondElementSize,
            secondAlignment,
            secondContainsReferences);
        requests[2] = CreateBumpBatchRequest(
            thirdLength,
            thirdElementSize,
            thirdAlignment,
            thirdContainsReferences);
        requests[3] = CreateBumpBatchRequest(
            fourthLength,
            fourthElementSize,
            fourthAlignment,
            fourthContainsReferences);
        requests[4] = CreateBumpBatchRequest(
            fifthLength,
            fifthElementSize,
            fifthAlignment,
            fifthContainsReferences);
        requests[5] = CreateBumpBatchRequest(
            sixthLength,
            sixthElementSize,
            sixthAlignment,
            sixthContainsReferences);
        requests[6] = CreateBumpBatchRequest(
            seventhLength,
            seventhElementSize,
            seventhAlignment,
            seventhContainsReferences);
        requests[7] = CreateBumpBatchRequest(
            eighthLength,
            eighthElementSize,
            eighthAlignment,
            eighthContainsReferences);

        lock (_gate)
        {
            NativeGeneration current = EnsureActiveLocked(
                "InitializeScoped",
                sourceGenerationNumber,
                sourceAllocationId);
            ValidateInitializationSourceLocked(
                current,
                sourceGeneration,
                sourceAllocation,
                sourceGenerationNumber,
                sourceAllocationId);

            // UGG override: UGG7001
            // Why: This group initializes eight ranges, so all eight are tried as one batch.
            if (TryBeginBumpInitializationBatchLocked(
                    current,
                    ref requests,
                    ref reservations[0],
                    count: 8))
            {
                return true;
            }

            _ = BeginBumpInitializationGroupLocked(
                ref requests,
                ref reservations[0],
                    firstLength,
                    firstElementSize,
                    firstAlignment,
                    firstContainsReferences,
                    secondLength,
                    secondElementSize,
                    secondAlignment,
                    secondContainsReferences,
                    thirdLength,
                    thirdElementSize,
                    thirdAlignment,
                    thirdContainsReferences,
                    fourthLength,
                    fourthElementSize,
                    fourthAlignment,
                    fourthContainsReferences,
                    continueExistingGroup: false,
                    useSingleInitializationAdmission: false,
                    sourceGeneration,
                    sourceAllocation,
                    sourceGenerationNumber,
                    sourceAllocationId);
            try
            {
                _ = BeginBumpInitializationGroupLocked(
                    ref requests,
                    ref reservations[4],
                        fifthLength,
                        fifthElementSize,
                        fifthAlignment,
                        fifthContainsReferences,
                        sixthLength,
                        sixthElementSize,
                        sixthAlignment,
                        sixthContainsReferences,
                        seventhLength,
                        seventhElementSize,
                        seventhAlignment,
                        seventhContainsReferences,
                        eighthLength,
                        eighthElementSize,
                        eighthAlignment,
                        eighthContainsReferences,
                        continueExistingGroup: true,
                        useSingleInitializationAdmission: false,
                        sourceGeneration,
                        sourceAllocation,
                        sourceGenerationNumber,
                        sourceAllocationId);
                return false;
            }
            catch
            {
                AbortBumpInitialization(reservations[3]);
                AbortBumpInitialization(reservations[2]);
                AbortBumpInitialization(reservations[1]);
                AbortBumpInitialization(reservations[0]);
                throw;
            }
        }
    }

    private static NativeBumpBatchRequest CreateBumpBatchRequest(
        int length,
        int elementSize,
        nuint alignment,
        bool containsReferences)
    {
        ValidateBumpInitializationArguments(
            length,
            elementSize,
            alignment);
        return new NativeBumpBatchRequest(
            length,
            CalculateByteLength(
                length,
                elementSize,
                "scoped allocation"),
            alignment,
            containsReferences);
    }

    private bool TryBeginBumpInitializationBatchLocked(
        NativeGeneration generation,
        ref NativeBumpBatchRequestBuffer requests,
        ref NativeBumpInitialization firstReservation,
        int count)
    {
        int firstRecordIndex = generation.ScopedRecordCount;
        if (_kind is not (NativeOwnerKind.Region or NativeOwnerKind.Arena)
            || generation.InitializationsInProgress != 0
            || firstRecordIndex
                > generation.ScopedAllocationBank.Count - count)
        {
            return false;
        }

        for (int index = 0; index < count; index++)
        {
            NativeBumpBatchRequest request = requests[index];
            if (request.ContainsReferences)
            {
                return false;
            }
        }

        NativeBumpCursorBuffer offsets = default;
        NativeBumpCursorBuffer originalCursors = default;
        NativeBumpSegment? segment =
            FindScopedBumpBatchSpaceLocked(
                generation,
                ref requests,
                ref offsets,
                ref originalCursors,
                count,
                IsOutsideArenaLane(NativeThreadIdentity.Current),
                out nuint finalCursor);
        if (segment is null)
        {
            return false;
        }

        long firstAllocationId =
            checked(_nextAllocationId + 1);
        long lastAllocationId =
            checked(_nextAllocationId + count);
        bool startedScope =
            !generation.ScopedBaselineActive;
        long scopeEpoch = BeginScopedLocked(generation);
        if (segment.PendingScopeEpoch != scopeEpoch)
        {
            generation.ScopedTouchedSegments.EnsureCapacity(
                checked(
                    generation.ScopedTouchedSegments.Count
                    + 1));
        }

        int initializedCount = 0;
        try
        {
            for (int index = 0; index < count; index++)
            {
                NativeBumpBatchRequest request = requests[index];
                long allocationId =
                    checked(firstAllocationId + index);
                NativeAllocation allocation =
                    generation.ScopedAllocationBank[
                        firstRecordIndex + index];
                allocation.Reset(
                    allocationId,
                    slab: null,
                    segment,
                    offsets[index],
                    request.Length,
                    request.Length,
                    request.ByteLength,
                    referenceRoots: null,
                    scoped: true,
                    scopeEpoch);
                allocation.Lifecycle =
                    NativeAllocationLifecycle.Initializing;
                Unsafe.Add(ref firstReservation, index) =
                    new NativeBumpInitialization(
                        allocation,
                        createdSegment: null,
                        originalCursors[index],
                        cursorCaptured: true,
                        scoped: true,
                        startedScope:
                            startedScope && index == 0,
                        initializingThread: 0);
                initializedCount++;
            }

            NativeMemoryTestHooks.BeforeScopedCursorWrite();
            segment.HighCursor = finalCursor;
            generation.ScopedRecordCount =
                checked(firstRecordIndex + count);
            generation.InitializationsInProgress =
                checked(
                    generation.InitializationsInProgress
                    + 1);
            Volatile.Write(
                ref generation.ArenaInitializationsInProgress,
                generation.InitializationsInProgress);
            _nextAllocationId = lastAllocationId;
            return true;
        }
        catch
        {
            for (int index = 0;
                index < initializedCount;
                index++)
            {
                NativeAllocation allocation =
                    generation.ScopedAllocationBank[
                        firstRecordIndex + index];
                allocation.Lifecycle =
                    NativeAllocationLifecycle.Returned;
                allocation.InitializedLength = 0;
            }

            if (startedScope)
            {
                generation.ScopedBaselineActive = false;
                ClearScopedRangesLocked(generation);
            }

            throw;
        }
    }

    // As FindBumpSpaceLocked: a thread other than the owner places no scoped
    // group in a lane segment.
    private static NativeBumpSegment?
        FindScopedBumpBatchSpaceLocked(
            NativeGeneration generation,
            ref NativeBumpBatchRequestBuffer requests,
            ref NativeBumpCursorBuffer offsets,
            ref NativeBumpCursorBuffer originalCursors,
            int count,
            bool skipLaneSegments,
            out nuint finalCursor)
    {
        finalCursor = 0;
        if (generation.BumpSegments.Count == 0)
        {
            return null;
        }

        // UGG override: UGG7001
        // Why: The last index of a list is one below its count.
        int start = Math.Min(
            Math.Max(generation.ScopedBumpTraversalIndex, 0),
            generation.BumpSegments.Count - 1);
        for (int segmentIndex = start;
            segmentIndex >= 0;
            segmentIndex--)
        {
            NativeMemoryAccounting.RecordBumpTraversalVisit();
            NativeBumpSegment segment =
                generation.BumpSegments[segmentIndex];
            if (segment.IsArenaTransferSegment
                || (skipLaneSegments && segment.IsArenaFastSegment))
            {
                continue;
            }

            nuint cursor = segment.HighCursor;
            bool fits = cursor >= segment.LowCursor;
            for (int index = 0;
                fits && index < count;
                index++)
            {
                NativeBumpBatchRequest request = requests[index];
                if (request.ByteLength
                    > cursor - segment.LowCursor)
                {
                    fits = false;
                    break;
                }

                nuint candidate = AlignDown(
                    cursor - request.ByteLength,
                    request.Alignment);
                if (candidate < segment.LowCursor)
                {
                    fits = false;
                    break;
                }

                originalCursors[index] = cursor;
                offsets[index] = candidate;
                cursor = candidate;
            }

            if (!fits)
            {
                continue;
            }

            generation.ScopedBumpTraversalIndex =
                segmentIndex;
            finalCursor = cursor;
            return segment;
        }

        generation.ScopedBumpTraversalIndex = -1;
        return null;
    }

    private NativeBumpInitialization BeginBumpInitialization(
        int length,
        int elementSize,
        nuint alignment,
        bool scoped,
        bool containsReferences,
        bool allowExistingInitialization = false)
    {
        ValidateBumpInitializationArguments(
            length,
            elementSize,
            alignment);
        nuint byteLength = CalculateByteLength(length, elementSize, scoped ? "scoped allocation" : "allocation");

        if (_gate.IsHeldByCurrentThread)
        {
            return BeginBumpInitializationLocked(
                length,
                alignment,
                scoped,
                containsReferences,
                allowExistingInitialization,
                byteLength);
        }

        lock (_gate)
        {
            return BeginBumpInitializationLocked(
                length,
                alignment,
                scoped,
                containsReferences,
                allowExistingInitialization,
                byteLength);
        }
    }

    private static void ValidateBumpInitializationArguments(
        int length,
        int elementSize,
        nuint alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(elementSize);
        ArgumentOutOfRangeException.ThrowIfZero(alignment);
    }

    private NativeBumpInitialization BeginBumpInitializationLocked(
        int length,
        nuint alignment,
        bool scoped,
        bool containsReferences,
        bool allowExistingInitialization,
        nuint byteLength)
    {
        NativeGeneration generation = EnsureActiveLocked(
            scoped ? "LeaseScoped" : "Lease", 0, 0);
        if (_kind is not (NativeOwnerKind.Region or NativeOwnerKind.Arena))
        {
            throw CreateStateException("Lease", "This owner does not expose heterogeneous allocations.", 0);
        }

        // An initializer is refused when it is nested in one the same thread is
        // running. While only other threads' single initializers are in
        // progress, an unscoped range is admitted: no range is given back while
        // anything was placed after it (see AbortBumpInitialization). A scoped
        // range keeps one initializer per generation, since scoped records are
        // released last in, first out, and so does any initializer this
        // generation does not track by thread (a group, or a lane's after a fold).
        int thread = NativeThreadIdentity.Current;
        if (_kind == NativeOwnerKind.Arena
            && HasArenaFastInitializer()
            && (scoped || thread == _arenaFastThreadId))
        {
            throw CreateInUseException(
                scoped ? "LeaseScoped" : "Lease",
                generation.Number,
                0,
                generation.ActiveOperations,
                "An Arena scratch initializer is already active on the owner lane.");
        }

        int pending = generation.InitializationsInProgress;
        if (pending != 0
            && !allowExistingInitialization
            && (scoped
                || pending != generation.LockedInitializers
                || generation.HasLockedInitializer(thread)))
        {
            throw CreateInUseException(
                scoped ? "LeaseScoped" : "Lease",
                generation.Number,
                0,
                generation.ActiveOperations,
                "A native lease initializer is already active.");
        }

        bool startedScope = scoped && !generation.ScopedBaselineActive;
        long epoch = scoped ? BeginScopedLocked(generation) : generation.ScopeEpoch;
        NativeBumpSegment? bumpSegment = null;
        NativeBumpSegment? createdSegment = null;
        nuint originalCursor = 0;
        bool cursorCaptured = false;
        nuint offset = 0;
        try
        {
            bool reuseRegisteredScopedRecord =
                scoped
                && generation.ScopedRecordCount
                    < generation.ScopedAllocationBank.Count;
            if (!reuseRegisteredScopedRecord)
            {
                generation.Allocations.EnsureCapacity(
                    checked(generation.Allocations.Count + 1));
            }

            if (scoped)
            {
                if (!reuseRegisteredScopedRecord)
                {
                    generation.ScopedAllocationBank.EnsureCapacity(
                        checked(
                            generation.ScopedAllocationBank.Count
                            + 1));
                }

                if (containsReferences)
                {
                    generation.ScopedCleanupPending.EnsureCapacity(
                        checked(generation.ScopedCleanupPending.Count + 1));
                }
            }

            if (byteLength > 0)
            {
                bumpSegment = FindBumpSpaceLocked(
                    generation,
                    byteLength,
                    alignment,
                    scoped,
                    skipLaneSegments: scoped && IsOutsideArenaLane(thread));
                if (bumpSegment is null)
                {
                    nuint segmentBytes = ChooseBumpSegmentBytes(
                        generation,
                        RequiredFreshBumpBytes(byteLength, alignment));
                    createdSegment = AllocateBumpSegmentLocked(
                        generation, segmentBytes, RequiredFreshBumpBytes(byteLength, alignment),
                        scoped ? "scoped growth" : "allocation growth", _lifecycle);
                    NativeSegment segment = createdSegment.Segment;
                    bumpSegment = createdSegment;
                    AppendBumpSegmentLocked(generation, createdSegment);
                    generation.Owner.AddSegment(segment);
                    NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
                }

                if (scoped)
                {
                    if (bumpSegment.PendingScopeEpoch != generation.ScopeEpoch)
                    {
                        generation.ScopedTouchedSegments.EnsureCapacity(
                            checked(generation.ScopedTouchedSegments.Count + 1));
                    }

                    NativeMemoryTestHooks.BeforeScopedCursorWrite();
                    originalCursor = bumpSegment.HighCursor;
                    cursorCaptured = true;
                    nuint unaligned = checked(bumpSegment.HighCursor - byteLength);
                    offset = AlignDown(unaligned, alignment);
                    bumpSegment.HighCursor = offset;
                }
                else
                {
                    originalCursor = bumpSegment.LowCursor;
                    cursorCaptured = true;
                    offset = AlignUp(
                        bumpSegment.LowCursor,
                        alignment);
                    bumpSegment.LowCursor = checked(
                        offset + byteLength);
                }
            }

            long allocationId = NextAllocationIdLocked();
            NativeAllocation allocation = RentAllocationLocked(
                generation,
                allocationId,
                slab: null,
                bumpSegment,
                offset,
                length,
                length,
                byteLength,
                referenceRoots: containsReferences && length > 0
                    ? generation.ReferenceRoots
                    : null,
                scoped,
                epoch,
                preserveScopedRegistration:
                    reuseRegisteredScopedRecord);
            allocation.Lifecycle = NativeAllocationLifecycle.Initializing;
            if (!reuseRegisteredScopedRecord)
            {
                generation.Allocations.Add(
                    allocationId,
                    allocation);
            }

            if (scoped)
            {
                generation.ScopedRecordCount =
                    checked(generation.ScopedRecordCount + 1);
            }

            int initializationCount = checked(
                generation.InitializationsInProgress + 1);
            if (!allowExistingInitialization)
            {
                generation.AddLockedInitializer(thread, scoped);
            }

            generation.InitializationsInProgress = initializationCount;
            Volatile.Write(
                ref generation.ArenaInitializationsInProgress,
                generation.InitializationsInProgress);

            return new NativeBumpInitialization(
                allocation,
                createdSegment,
                originalCursor,
                cursorCaptured,
                scoped,
                startedScope,
                allowExistingInitialization ? 0 : thread);
        }
        catch
        {
            if (createdSegment is not null)
            {
                generation.BumpSegments.Remove(createdSegment);
                generation.Owner.RemoveSegment(createdSegment.Segment);
                createdSegment.Segment.FreeNow();
                ResetBumpTraversal(generation);
            }
            else if (bumpSegment is not null
                && cursorCaptured)
            {
                if (scoped)
                {
                    bumpSegment.HighCursor = originalCursor;
                }
                else
                {
                    bumpSegment.LowCursor = originalCursor;
                }
            }

            if (startedScope && generation.ScopedRecordCount == 0)
            {
                generation.ScopedBaselineActive = false;
                ClearScopedRangesLocked(generation);
            }

            throw;
        }
    }

    private void CompleteBumpInitialization(
        NativeBumpInitialization reservation)
    {
        ValidateInitializedLength(reservation);

        lock (_gate)
        {
            ValidateBumpInitializationLocked(reservation);
            PublishBumpInitializationLocked(reservation);
        }
    }

    internal void CompleteBumpInitializationGroup(
        ref NativeBumpInitializationGroupBuffer reservations,
        bool usesSingleInitializationAdmission) =>
        CompleteBumpInitializationGroup(
            ref reservations,
            usesSingleInitializationAdmission,
            validateInitializedLengths: true);

    internal void CompleteUnmanagedBumpInitializationGroup(
        ref NativeBumpInitializationGroupBuffer reservations,
        bool usesSingleInitializationAdmission) =>
        CompleteBumpInitializationGroup(
            ref reservations,
            usesSingleInitializationAdmission,
            validateInitializedLengths: false);

    private void CompleteBumpInitializationGroup(
        ref NativeBumpInitializationGroupBuffer reservations,
        bool usesSingleInitializationAdmission,
        bool validateInitializedLengths)
    {
        if (validateInitializedLengths)
        {
            ValidateInitializedLength(reservations[0]);
            ValidateInitializedLength(reservations[1]);
            ValidateInitializedLength(reservations[2]);
            ValidateInitializedLength(reservations[3]);
        }

        if (usesSingleInitializationAdmission)
        {
            lock (_gate)
            {
                ValidateBumpInitializationLocked(
                    reservations[0]);
                // UGG override: UGG7001
                // Why: This overload publishes a group of four reservations.
                PublishFastBumpInitializationBatchLocked(
                    ref reservations[0],
                    4);
            }

            return;
        }

        lock (_gate)
        {
            ValidateBumpInitializationLocked(reservations[0]);
            ValidateBumpInitializationLocked(reservations[1]);
            ValidateBumpInitializationLocked(reservations[2]);
            ValidateBumpInitializationLocked(reservations[3]);

            PublishBumpInitializationLocked(reservations[0], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[1], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[2], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[3], recordInitialization: false);
            RecordInitialization(reservations[0].Generation, checked((long)reservations[0].Allocation.StorageBytes
                + (long)reservations[1].Allocation.StorageBytes
                + (long)reservations[2].Allocation.StorageBytes
                + (long)reservations[3].Allocation.StorageBytes), scoped: true);
        }
    }

    internal void CompleteBumpInitializationOctet(
        ref NativeBumpInitializationBuffer reservations,
        bool usesSingleInitializationAdmission) =>
        CompleteBumpInitializationOctet(
            ref reservations,
            usesSingleInitializationAdmission,
            validateInitializedLengths: true);

    internal void CompleteUnmanagedBumpInitializationOctet(
        ref NativeBumpInitializationBuffer reservations,
        bool usesSingleInitializationAdmission) =>
        CompleteBumpInitializationOctet(
            ref reservations,
            usesSingleInitializationAdmission,
            validateInitializedLengths: false);

    private void CompleteBumpInitializationOctet(
        ref NativeBumpInitializationBuffer reservations,
        bool usesSingleInitializationAdmission,
        bool validateInitializedLengths)
    {
        if (validateInitializedLengths)
        {
            ValidateInitializedLength(reservations[0]);
            ValidateInitializedLength(reservations[1]);
            ValidateInitializedLength(reservations[2]);
            ValidateInitializedLength(reservations[3]);
            ValidateInitializedLength(reservations[4]);
            ValidateInitializedLength(reservations[5]);
            ValidateInitializedLength(reservations[6]);
            ValidateInitializedLength(reservations[7]);
        }

        if (usesSingleInitializationAdmission)
        {
            lock (_gate)
            {
                ValidateBumpInitializationLocked(
                    reservations[0]);
                // UGG override: UGG7001
                // Why: This overload publishes a group of eight reservations.
                PublishFastBumpInitializationBatchLocked(
                    ref reservations[0],
                    8);
            }

            return;
        }

        lock (_gate)
        {
            ValidateBumpInitializationLocked(reservations[0]);
            ValidateBumpInitializationLocked(reservations[1]);
            ValidateBumpInitializationLocked(reservations[2]);
            ValidateBumpInitializationLocked(reservations[3]);
            ValidateBumpInitializationLocked(reservations[4]);
            ValidateBumpInitializationLocked(reservations[5]);
            ValidateBumpInitializationLocked(reservations[6]);
            ValidateBumpInitializationLocked(reservations[7]);

            PublishBumpInitializationLocked(reservations[0], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[1], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[2], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[3], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[4], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[5], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[6], recordInitialization: false);
            PublishBumpInitializationLocked(reservations[7], recordInitialization: false);
            RecordInitialization(reservations[0].Generation, checked((long)reservations[0].Allocation.StorageBytes
                + (long)reservations[1].Allocation.StorageBytes
                + (long)reservations[2].Allocation.StorageBytes
                + (long)reservations[3].Allocation.StorageBytes
                + (long)reservations[4].Allocation.StorageBytes
                + (long)reservations[5].Allocation.StorageBytes
                + (long)reservations[6].Allocation.StorageBytes
                + (long)reservations[7].Allocation.StorageBytes), scoped: true);
        }
    }

    private void PublishFastBumpInitializationBatchLocked(
        ref NativeBumpInitialization firstReservation,
        int count)
    {
        NativeBumpInitialization first = firstReservation;
        NativeGeneration generation = first.Generation;
        NativeBumpSegment segment =
            first.BumpSegment
            ?? throw new InvalidOperationException(
                "The native batch has no backing segment.");
        NativeAllocation last =
            Unsafe.Add(
                ref firstReservation,
                count - 1).Allocation;
        TrackScopedRangeLocked(
            generation,
            segment,
            last.OffsetBytes,
            first.OriginalCursor);

        int reclaimedRangeCount = 0;
        nuint reclaimedRangeBytes = 0;
        for (int index = 0; index < count; index++)
        {
            NativeAllocation allocation =
                Unsafe.Add(
                    ref firstReservation,
                    index).Allocation;
            nuint reclaimedBytes = segment.ReclaimedOverlap(
                allocation.OffsetBytes,
                allocation.StorageBytes,
                generation.ScopeEpoch);
            if (reclaimedBytes == 0)
            {
                continue;
            }

            reclaimedRangeCount++;
            reclaimedRangeBytes = checked(
                reclaimedRangeBytes + reclaimedBytes);
        }

        if (reclaimedRangeCount != 0)
        {
            NativeMemoryAccounting.RecordReclaimedRangeReuse(
                reclaimedRangeCount,
                reclaimedRangeBytes);
        }

        long payloadBytes = 0;
        for (int index = 0; index < count; index++)
        {
            NativeAllocation allocation =
                Unsafe.Add(
                    ref firstReservation,
                    index).Allocation;
            allocation.Lifecycle =
                NativeAllocationLifecycle.Active;
            allocation.InitializedLength = 0;
            payloadBytes += checked((long)allocation.StorageBytes);
        }

        RecordInitialization(generation, payloadBytes, scoped: true);
        generation.InitializationsInProgress--;
        Volatile.Write(
            ref generation.ArenaInitializationsInProgress,
            generation.InitializationsInProgress);
    }

    private static void ValidateInitializedLength(
        NativeBumpInitialization reservation)
    {
        NativeAllocation allocation = reservation.Allocation;
        if (allocation.InitializedLength != allocation.Length)
        {
            throw new InvalidOperationException(
                "The native lease initializer did not write all logical elements.");
        }
    }

    private void ValidateBumpInitializationLocked(
        NativeBumpInitialization reservation)
    {
        NativeGeneration generation = reservation.Generation;
        NativeAllocation allocation = reservation.Allocation;
        if (!ReferenceEquals(generation, _current)
            || _lifecycle != NativeOwnerLifecycle.Active
            || allocation.Lifecycle
                != NativeAllocationLifecycle.Initializing)
        {
            throw CreateStateException(
                "Initialize",
                "The owner changed before the initializer completed.",
                allocation.Id);
        }
    }

    private void PublishBumpInitializationLocked(
        NativeBumpInitialization reservation, bool recordInitialization = true)
    {
        NativeGeneration generation = reservation.Generation;
        NativeAllocation allocation = reservation.Allocation;
        if (reservation.Scoped
            && reservation.BumpSegment is not null)
        {
            TrackScopedRangeLocked(
                generation,
                reservation.BumpSegment,
                allocation.OffsetBytes,
                reservation.OriginalCursor);
            nuint reclaimedBytes =
                reservation.BumpSegment.ReclaimedOverlap(
                    allocation.OffsetBytes,
                    allocation.StorageBytes,
                    generation.ScopeEpoch);
            if (reclaimedBytes != 0)
            {
                NativeMemoryAccounting.RecordReclaimedRangeReuse(
                    reclaimedBytes);
            }
        }

        allocation.Lifecycle = NativeAllocationLifecycle.Active;
        allocation.InitializedLength = 0;
        if (reservation.Scoped
            && allocation.ReferenceRoots is not null)
        {
            generation.ScopedCleanupPending.Add(allocation);
        }

        if (recordInitialization)
        {
            RecordInitialization(generation, checked((long)allocation.StorageBytes), reservation.Scoped);
        }

        if (reservation.InitializingThread != 0)
        {
            generation.RemoveLockedInitializer(reservation.InitializingThread);
        }

        generation.InitializationsInProgress--;
        Volatile.Write(
            ref generation.ArenaInitializationsInProgress,
            generation.InitializationsInProgress);
    }

    internal void AbortBumpInitializationGroup(
        ref NativeBumpInitializationGroupBuffer reservations,
        bool usesSingleInitializationAdmission)
    {
        if (usesSingleInitializationAdmission)
        {
            AbortFastBumpInitializationBatch(
                ref reservations[0],
                4);
            return;
        }

        AbortBumpInitialization(reservations[3]);
        AbortBumpInitialization(reservations[2]);
        AbortBumpInitialization(reservations[1]);
        AbortBumpInitialization(reservations[0]);
    }

    internal void AbortBumpInitializationOctet(
        ref NativeBumpInitializationBuffer reservations,
        bool usesSingleInitializationAdmission)
    {
        if (usesSingleInitializationAdmission)
        {
            AbortFastBumpInitializationBatch(
                ref reservations[0],
                8);
            return;
        }

        AbortBumpInitialization(reservations[7]);
        AbortBumpInitialization(reservations[6]);
        AbortBumpInitialization(reservations[5]);
        AbortBumpInitialization(reservations[4]);
        AbortBumpInitialization(reservations[3]);
        AbortBumpInitialization(reservations[2]);
        AbortBumpInitialization(reservations[1]);
        AbortBumpInitialization(reservations[0]);
    }

    private void AbortFastBumpInitializationBatch(
        ref NativeBumpInitialization firstReservation,
        int count)
    {
        lock (_gate)
        {
            NativeBumpInitialization first = firstReservation;
            NativeGeneration generation = first.Generation;
            if (first.Allocation.Lifecycle
                != NativeAllocationLifecycle.Initializing)
            {
                return;
            }

            for (int index = count - 1; index >= 0; index--)
            {
                NativeAllocation allocation =
                    Unsafe.Add(
                        ref firstReservation,
                        index).Allocation;
                allocation.ClearInitializedReferences();
                allocation.Lifecycle =
                    NativeAllocationLifecycle.Returned;
                allocation.InitializedLength = 0;
            }

            generation.ScopedRecordCount = checked(
                generation.ScopedRecordCount - count);
            if (first.BumpSegment is not null)
            {
                first.BumpSegment.HighCursor =
                    first.OriginalCursor;
            }

            if (first.StartedScope
                && generation.ScopedRecordCount == 0)
            {
                generation.ScopedBaselineActive = false;
                ClearScopedRangesLocked(generation);
            }

            generation.InitializationsInProgress--;
            Volatile.Write(
                ref generation.ArenaInitializationsInProgress,
                generation.InitializationsInProgress);
        }
    }

    private void AbortBumpInitialization(
        NativeBumpInitialization reservation)
    {
        lock (_gate)
        {
            NativeGeneration generation = reservation.Generation;
            NativeAllocation allocation = reservation.Allocation;
            // UGG override: UGG3105
            // Why: The range is no longer initializing, so it has already been dealt with and must not be rolled back again.
            if (allocation.Lifecycle
                != NativeAllocationLifecycle.Initializing)
            {
                return;
            }

            // Lanes, the owner's fast lane and other threads' initializers may
            // have placed ranges in this segment since the reservation, so it is
            // given back only while still last: a rewound cursor or a freed
            // segment would hand their live ranges out again. A range that is no
            // longer last stays a hole. It was never counted as payload, and its
            // bytes stay counted in the segment's retained bytes until the
            // generation's release resets every cursor. Holes are bounded by the
            // failed reservations.
            nuint start = allocation.OffsetBytes;
            nuint end = start + allocation.StorageBytes;
            allocation.ClearInitializedReferences();
            allocation.Lifecycle = NativeAllocationLifecycle.Returned;
            allocation.InitializedLength = 0;
            if (reservation.Scoped)
            {
                ReleaseLastScopedRecordLocked(generation, allocation);
            }
            else
            {
                generation.Allocations.Remove(allocation.Id);
                generation.ReusableAllocations.Add(allocation);
            }

            NativeBumpSegment? segment = reservation.BumpSegment;
            if (segment is not null
                && reservation.CursorCaptured
                && !segment.IsArenaFastSegment
                && (reservation.Scoped ? segment.HighCursor == start : segment.LowCursor == end))
            {
                if (reservation.CreatedSegment is not null
                    && (reservation.Scoped
                        ? segment.LowCursor == 0
                        : segment.HighCursor == segment.Segment.ByteLength))
                {
                    generation.BumpSegments.Remove(segment);
                    generation.Owner.RemoveSegment(segment.Segment);
                    segment.Segment.FreeNow();
                    ResetBumpTraversal(generation);
                }
                else if (reservation.Scoped)
                {
                    segment.HighCursor = reservation.OriginalCursor;
                }
                else
                {
                    segment.LowCursor = reservation.OriginalCursor;
                }
            }

            if (reservation.InitializingThread != 0)
            {
                generation.RemoveLockedInitializer(reservation.InitializingThread);
            }

            generation.InitializationsInProgress--;
            Volatile.Write(
                ref generation.ArenaInitializationsInProgress,
                generation.InitializationsInProgress);
            if (reservation.StartedScope
                && generation.ScopedRecordCount == 0)
            {
                generation.ScopedBaselineActive = false;
                ClearScopedRangesLocked(generation);
            }
        }
    }

    internal NativeHandleMetadata ValidateHandle(
        NativeGeneration generation,
        NativeAllocation allocation,
        long generationNumber,
        long allocationId,
        string operation)
    {
        NativeOperationToken token = EnterOperationCore(
            generation,
            allocation,
            generationNumber,
            allocationId,
            operation,
            notifyHooks: false);
        try
        {
            return new NativeHandleMetadata(
                allocation.Length,
                allocation.Capacity);
        }
        finally
        {
            token.Dispose();
        }
    }

    internal NativeOperationToken EnterOperation(
        NativeGeneration generation,
        NativeAllocation allocation,
        long generationNumber,
        long allocationId,
        string operation) =>
        EnterOperationCore(
            generation,
            allocation,
            generationNumber,
            allocationId,
            operation,
            notifyHooks: true);

    internal NativeHandleMetadata ValidateArenaFastHandle(
        NativeArenaAllocation allocation,
        string operation)
    {
        NativeArenaOperationToken token =
            EnterArenaFastOperationCore(
                allocation,
                operation,
                notifyHooks: false);
        try
        {
            return new NativeHandleMetadata(
                allocation.Length,
                allocation.Capacity);
        }
        finally
        {
            token.Dispose();
        }
    }

    internal NativeArenaOperationToken EnterArenaFastOperation(
        NativeArenaAllocation allocation,
        string operation) =>
        EnterArenaFastOperationCore(
            allocation,
            operation,
            notifyHooks: true);

    private NativeArenaOperationToken EnterArenaFastOperationCore(
        NativeArenaAllocation allocation,
        string operation,
        bool notifyHooks)
    {
        if (notifyHooks)
        {
            NativeMemoryTestHooks.NotifyBeforeOperationEntry(
                operation,
                this);
        }

        NativeGeneration generation =
            allocation.GenerationState;
        NativeArenaOperationToken token;
        if (IsArenaFastThread
            && TryEnterArenaFastLocalOperation(
                allocation,
                operation,
                out token))
        {
            goto Entered;
        }

        if (_threadCacheCount != 0
            && TryEnterArenaLaneOperation(allocation, out NativePoolThreadCache? cache, out int epoch))
        {
            token = new NativeArenaOperationToken(this, generation, allocation.Pointer, allocation.Length, cache, epoch, operation);
            goto Entered;
        }

        if (IsArenaFastHandleActive(allocation)
            && generation.TryEnterOperation())
        {
            if (IsArenaFastHandleActive(allocation))
            {
                token = new NativeArenaOperationToken(
                    this,
                    generation,
                    allocation.Pointer,
                    allocation.Length,
                    localOperation: false,
                    operation);
                goto Entered;
            }

            ExitGenerationOperation(generation);
        }

        token = EnterArenaFastOperationSlow(
            allocation,
            operation);

    Entered:
        if (!notifyHooks)
        {
            return token;
        }

        try
        {
            NativeMemoryTestHooks.NotifyOperationEntered(
                operation,
                this,
                generation.Owner,
                allocation.Generation,
                allocationId: 0);
        }
        catch
        {
            token.Dispose();
            throw;
        }

        return token;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeArenaLocalOperationToken
        EnterArenaFastLocalOperation(
            NativeArenaAllocation allocation,
            string operation)
    {
        if (!TryEnterArenaFastLocalState(allocation))
        {
            ThrowArenaFastLocalOperation(
                allocation,
                operation);
        }

        return new NativeArenaLocalOperationToken(
            this,
            allocation.GenerationState);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEnterArenaFastLocalOperation(
        NativeArenaAllocation allocation,
        string operation,
        out NativeArenaOperationToken token)
    {
        NativeGeneration generation =
            allocation.GenerationState;
        if (!TryEnterArenaFastLocalState(allocation))
        {
            token = default;
            return false;
        }

        token = new NativeArenaOperationToken(
            this,
            generation,
            allocation.Pointer,
            allocation.Length,
            localOperation: true,
            operation);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEnterArenaFastLocalState(
        NativeArenaAllocation allocation)
    {
        NativeGeneration generation =
            allocation.GenerationState;
        int depth = _arenaFastOperationDepth;
        if (depth != 0)
        {
            // UGG override: UGG3105
            // Why: False only declines this fast entry; the caller then tries another way in or throws the reason.
            if (_arenaFastHazardNumber != generation.Number
                || !IsArenaFastHandleActive(allocation))
            {
                return false;
            }

            _arenaFastOperationDepth = checked(depth + 1);
            return true;
        }

        Volatile.Write(
            ref _arenaFastHazardNumber,
            generation.Number);
        if (Volatile.Read(
                ref _arenaFastBoundaryClosing)
                != 0
            || !IsArenaFastHandleActive(allocation))
        {
            Volatile.Write(
                ref _arenaFastHazardNumber,
                NoArenaFastHazard);
            return false;
        }

        _arenaFastOperationDepth = 1;
        return true;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private void ThrowArenaFastLocalOperation(
        NativeArenaAllocation allocation,
        string operation)
    {
        NativeGeneration allocationGeneration =
            allocation.GenerationState;
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                allocationGeneration.Number,
                allocationId: 0);
            if (!ReferenceEquals(
                    generation,
                    allocationGeneration)
                || !IsArenaFastHandleActive(
                    allocation))
            {
                throw CreateReturnedException(
                    operation,
                    allocationGeneration.Number,
                    _generation,
                    allocationId: 0,
                    "The Arena scratch range belongs to an inactive generation.");
            }

            throw CreateInUseException(
                operation,
                allocationGeneration.Number,
                allocationId: 0,
                generation.ActiveOperations,
                "The Arena lane is in a lifecycle transition.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeArenaOperationToken EnterArenaFastOperationSlow(
        NativeArenaAllocation allocation,
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                allocation.Generation,
                allocationId: 0);
            if (!ReferenceEquals(
                    generation,
                    allocation.GenerationState)
                || !IsArenaFastHandleActive(allocation))
            {
                throw CreateReturnedException(
                    operation,
                    allocation.Generation,
                    _generation,
                    allocationId: 0,
                    "The Arena scratch range belongs to an inactive generation.");
            }

            if (!generation.TryEnterOperation())
            {
                throw CreateInUseException(
                    operation,
                    allocation.Generation,
                    allocationId: 0,
                    generation.ActiveOperations,
                    "The Arena generation does not accept a new operation.");
            }

            return new NativeArenaOperationToken(
                this,
                generation,
                allocation.Pointer,
                allocation.Length,
                localOperation: false,
                operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsArenaFastHandleActive(
        NativeArenaAllocation allocation) =>
        IsArenaFastHandleActive(allocation.GenerationState)
        && (!allocation.Scoped
            || allocation.ScopeEpoch
                == allocation.GenerationState.ScopeEpoch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsArenaFastHandleActive(
        NativeGeneration generation) =>
        ReferenceEquals(
            Volatile.Read(ref _current),
            generation)
        && _lifecycle == NativeOwnerLifecycle.Active;

    internal NativeAllocation MaterializeArenaAllocation(
        NativeArenaAllocation allocation,
        nuint storageBytes,
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                allocation.Generation,
                allocationId: 0);
            if (!ReferenceEquals(
                    generation,
                    allocation.GenerationState)
                || !IsArenaFastHandleActive(allocation))
            {
                throw CreateReturnedException(
                    operation,
                    allocation.Generation,
                    _generation,
                    allocationId: 0,
                    "The Arena scratch range belongs to an inactive generation.");
            }

            List<NativeAllocation>? materialized =
                generation.ArenaCompositeAllocations;
            if (materialized is not null)
            {
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
                foreach (NativeAllocation candidate in
                    materialized)
                {
                    if (candidate.Length
                            == allocation.Length
                        && candidate.StorageBytes
                            == storageBytes
                        && candidate.IsScoped
                            == allocation.Scoped
                        && (!allocation.Scoped
                            || candidate.ScopeEpoch
                                == allocation.ScopeEpoch)
                        && candidate.Lifecycle
                            == NativeAllocationLifecycle.Active
                        && GetAllocationPointer(candidate)
                            == allocation.Pointer)
                    {
                        return candidate;
                    }
                }
#pragma warning restore HLQ012
            }

            NativeBumpSegment? bumpSegment = null;
            nuint offsetBytes = 0;
            if (storageBytes != 0)
            {
                (bumpSegment, offsetBytes) =
                    FindArenaBumpRangeLocked(
                        generation,
                        allocation.Pointer,
                        storageBytes,
                        operation);
            }

            long allocationId = NextAllocationIdLocked();
            NativeAllocation created = new(
                generation,
                allocationId,
                slab: null,
                bumpSegment,
                offsetBytes,
                allocation.Length,
                allocation.Capacity,
                storageBytes,
                referenceRoots: null,
                allocation.Scoped,
                allocation.Scoped
                    ? allocation.ScopeEpoch
                    : generation.ScopeEpoch)
            {
                Lifecycle = NativeAllocationLifecycle.Active
            };
            materialized ??= [];
            materialized.Add(created);
            generation.ArenaCompositeAllocations =
                materialized;
            return created;
        }
    }

    private static IntPtr GetAllocationPointer(
        NativeAllocation allocation)
    {
        NativeSegment? segment = allocation.Segment;
        return segment is null
            ? IntPtr.Zero
            : AddPointer(
                segment.Pointer,
                allocation.OffsetBytes);
    }

    private static (
        NativeBumpSegment Segment,
        nuint OffsetBytes) FindArenaBumpRangeLocked(
            NativeGeneration generation,
            IntPtr pointer,
            nuint storageBytes,
            string operation)
    {
        nuint address = (nuint)pointer;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment candidate in
            generation.BumpSegments)
        {
            nuint start = (nuint)candidate.Segment.Pointer;
            if (address < start)
            {
                continue;
            }

            nuint offset = address - start;
            if (offset <= candidate.Segment.ByteLength
                && storageBytes
                    <= candidate.Segment.ByteLength - offset)
            {
                return (candidate, offset);
            }
        }
#pragma warning restore HLQ012

        throw new NativeAllocationStateException(
            "The Arena scratch range does not belong to an active segment.",
            "NativeArena",
            generation.Number,
            generation.Number,
            operation,
            generation.ActiveOperations,
            allocationId: 0,
            NativeOwnerLifecycle.Active);
    }

    internal void ExitArenaFastOperation(
        NativeGeneration generation,
        string operation)
    {
        _ = operation;
        ExitGenerationOperation(generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // Small and free of exception handling, so the finally of a callback
    // that leaves an arena operation can run inline; the locked exit of a
    // retired generation is out of line.
    internal void ExitArenaFastLocalOperation(
        NativeGeneration generation,
        string operation)
    {
        _ = operation;
        int depth = _arenaFastOperationDepth;
        if (depth <= 0)
        {
            ThrowArenaOperationCountZero();
        }

        depth--;
        _arenaFastOperationDepth = depth;
        if (depth != 0)
        {
            return;
        }

        Volatile.Write(
            ref _arenaFastHazardNumber,
            NoArenaFastHazard);
        if (!generation.MemoryDetached
            && ReferenceEquals(
                Volatile.Read(ref _current),
                generation))
        {
            return;
        }

        FinishArenaFastLocalExit(generation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FinishArenaFastLocalExit(NativeGeneration generation)
    {
        lock (_gate)
        {
            FinishOperationExitLocked(generation);
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowArenaOperationCountZero() =>
        throw new InvalidOperationException(
            "The Arena lane operation count is already zero.");

    internal void TransferLeaseAuthority<TState>(
        NativeGeneration expectedGeneration,
        NativeAllocation expectedAllocation,
        long generationNumber,
        long allocationId,
        string operation,
        TState state,
        Action<TState> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        NativeMemoryTestHooks.NotifyBeforeOperationEntry(
            operation,
            this);
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                generationNumber,
                allocationId);
            if (!ReferenceEquals(generation, expectedGeneration)
                || !IsDirectHandleActive(
                    generation,
                    expectedAllocation,
                    generationNumber,
                    allocationId))
            {
                throw CreateReturnedException(
                    operation,
                    generationNumber,
                    _generation,
                    allocationId,
                    "The transfer authority belongs to an inactive allocation.");
            }

            publish(state);
        }
    }

    private NativeOperationToken EnterOperationCore(
        NativeGeneration generation,
        NativeAllocation allocation,
        long generationNumber,
        long allocationId,
        string operation,
        bool notifyHooks)
    {
        if (notifyHooks)
        {
            NativeMemoryTestHooks.NotifyBeforeOperationEntry(
                operation,
                this);
        }

        NativeOperationToken token;
        if (TryEnterCachedOperation(generation, allocation, generationNumber, allocationId, operation, out token))
        {
            return token;
        }

        bool enterAllocation = _kind == NativeOwnerKind.Pool;
        if (IsDirectHandleActive(
                generation,
                allocation,
                generationNumber,
                allocationId)
            && generation.TryEnterOperation())
        {
            if (!enterAllocation)
            {
                if (IsDirectHandleActive(
                        generation,
                        allocation,
                        generationNumber,
                        allocationId))
                {
                    token = new NativeOperationToken(
                        this,
                        generation,
                        allocation,
                        allocationEntered: false,
                        operation);
                    goto Entered;
                }
            }
            else if (allocation.TryEnterOperation())
            {
                if (IsDirectHandleActive(
                        generation,
                        allocation,
                        generationNumber,
                        allocationId))
                {
                    token = new NativeOperationToken(
                        this,
                        generation,
                        allocation,
                        allocationEntered: true,
                        operation);
                    goto Entered;
                }

                allocation.ExitOperation();
            }

            ExitGenerationOperation(generation);
        }

        token = EnterOperationSlow(
            generation,
            allocation,
            generationNumber,
            allocationId,
            operation);

    Entered:
        if (!notifyHooks)
        {
            return token;
        }

        try
        {
            NativeMemoryTestHooks.NotifyOperationEntered(
                operation,
                this,
                generation.Owner,
                generationNumber,
                allocationId);
        }
        catch
        {
            token.Dispose();
            throw;
        }

        return token;
    }

    private NativeOperationToken EnterOperationSlow(
        NativeGeneration expectedGeneration,
        NativeAllocation expectedAllocation,
        long generationNumber,
        long allocationId,
        string operation)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                generationNumber,
                allocationId);
            if (!ReferenceEquals(generation, expectedGeneration)
                || !IsDirectHandleActive(
                    generation,
                    expectedAllocation,
                    generationNumber,
                    allocationId))
            {
                throw CreateReturnedException(
                    operation,
                    generationNumber,
                    _generation,
                    allocationId,
                    "The handle metadata was reused by a later allocation.");
            }

            NativeAllocation allocation = expectedAllocation;
            if (!generation.TryEnterOperation())
            {
                throw CreateInUseException(
                    operation,
                    generationNumber,
                    allocationId,
                    generation.ActiveOperations,
                    "The generation does not accept a new native operation.");
            }

            if (_kind != NativeOwnerKind.Pool)
            {
                return new NativeOperationToken(
                    this,
                    generation,
                    allocation,
                    allocationEntered: false,
                    operation);
            }

            if (allocation.TryEnterOperation())
            {
                return new NativeOperationToken(
                    this,
                    generation,
                    allocation,
                    allocationEntered: true,
                    operation);
            }

            ExitGenerationOperation(generation);
            throw CreateInUseException(
                operation,
                generationNumber,
                allocationId,
                allocation.ActiveOperations,
                "The allocation does not accept a new native operation.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TransferAuthorityIsActive(NativeGeneration generation, NativeAllocation allocation,
        long generationNumber, long allocationId) =>
        IsDirectHandleActive(generation, allocation, generationNumber, allocationId);

    private bool IsDirectHandleActive(
        NativeGeneration generation,
        NativeAllocation allocation,
        long generationNumber,
        long allocationId) =>
        ReferenceEquals(Volatile.Read(ref _current), generation)
        && generation.Number == generationNumber
        && allocation.Id == allocationId
        && allocation.Lifecycle == NativeAllocationLifecycle.Active
        && (!allocation.IsScoped
            || allocation.ScopeEpoch == generation.ScopeEpoch);

    internal NativeCompositeOperationToken EnterCompositeOperation(
        NativeGeneration generation,
        NativeCompositeAllocationBuffer allocations,
        long generationNumber,
        scoped ReadOnlySpan<long> allocationIds,
        string operation)
    {
        if (allocationIds.IsEmpty || allocationIds.Length > NativeCompositeAllocationBuffer.Capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(allocationIds),
                $"A composite native operation requires between one and {NativeCompositeAllocationBuffer.Capacity} allocations.");
        }

        NativeMemoryTestHooks.NotifyBeforeOperationEntry(operation, this);
        bool enterAllocations = _kind == NativeOwnerKind.Pool;
        if (!TryEnterCompositeFast(
                generation,
                ref allocations,
                generationNumber,
                allocationIds,
                enterAllocations))
        {
            EnterCompositeSlow(
                generation,
                ref allocations,
                generationNumber,
                allocationIds,
                operation,
                enterAllocations);
        }

        NativeCompositeOperationToken token = new(
            this,
            generation,
            allocations,
            allocationIds.Length,
            enterAllocations);
        if (!NativeMemoryTestHooks.OperationHooksEnabled)
        {
            return token;
        }

        try
        {
            foreach (ref readonly var indexValue in allocationIds)
            {
                NativeMemoryTestHooks.NotifyOperationEntered(
                    operation,
                    this,
                    generation.Owner,
                    generationNumber,
                    indexValue);
            }
        }
        catch
        {
            token.Dispose();
            throw;
        }

        return token;
    }

    private bool TryEnterCompositeFast(
        NativeGeneration generation,
        ref NativeCompositeAllocationBuffer allocations,
        long generationNumber,
        scoped ReadOnlySpan<long> allocationIds,
        bool enterAllocations)
    {
        if (!generation.TryEnterOperation())
        {
            return false;
        }

        if (!enterAllocations)
        {
            for (int index = 0;
                index < allocationIds.Length;
                index++)
            {
                // UGG override: UGG4003
                // Why: Every caller fills one slot with a lease record for each identifier it passes.
                if (!IsDirectHandleActive(
                        generation,
                        allocations[index]!,
                        generationNumber,
                        allocationIds[index]))
                {
                    ExitGenerationOperation(generation);
                    return false;
                }
            }

            return true;
        }

        int enteredCount = 0;
        for (int index = 0; index < allocationIds.Length; index++)
        {
            NativeAllocation? allocation = allocations[index];
            if (allocation is null)
            {
                ExitCompositeAdmissionFailure(
                    generation,
                    ref allocations,
                    enteredCount);
                return false;
            }

            if (!allocation.TryEnterOperation())
            {
                ExitCompositeAdmissionFailure(
                    generation,
                    ref allocations,
                    enteredCount);
                return false;
            }

            enteredCount++;
            if (!IsDirectHandleActive(
                    generation,
                    allocation,
                    generationNumber,
                    allocationIds[index]))
            {
                ExitCompositeAdmissionFailure(
                    generation,
                    ref allocations,
                    enteredCount);
                return false;
            }
        }

        return true;
    }

    private void EnterCompositeSlow(
        NativeGeneration expectedGeneration,
        ref NativeCompositeAllocationBuffer allocations,
        long generationNumber,
        scoped ReadOnlySpan<long> allocationIds,
        string operation,
        bool enterAllocations)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked(
                operation,
                generationNumber,
                allocationIds[0]);
            if (!ReferenceEquals(generation, expectedGeneration))
            {
                throw CreateReturnedException(
                    operation,
                    generationNumber,
                    _generation,
                    allocationIds[0],
                    "The handle generation has already ended.");
            }

            for (int index = 0; index < allocationIds.Length; index++)
            {
                NativeAllocation? allocation =
                    allocations[index];
                if (allocation is null
                    || !IsDirectHandleActive(
                        generation,
                        allocation,
                        generationNumber,
                        allocationIds[index]))
                {
                    throw CreateReturnedException(
                        operation,
                        generationNumber,
                        _generation,
                        allocationIds[index],
                        "The handle metadata was reused by a later allocation.");
                }
            }

            if (!generation.TryEnterOperation())
            {
                throw CreateInUseException(
                    operation,
                    generationNumber,
                    allocationIds[0],
                    generation.ActiveOperations,
                    "The generation does not accept a composite native operation.");
            }

            if (!enterAllocations)
            {
                return;
            }

            int enteredCount = 0;
            try
            {
                for (int index = 0;
                    index < allocationIds.Length;
                    index++)
                {
                    // UGG override: UGG4003
                    // Why: The loop above threw for any empty slot, and this buffer is not shared with other calls.
                    NativeAllocation allocation =
                        allocations[index]!;
                    if (!allocation.TryEnterOperation())
                    {
                        throw CreateInUseException(
                            operation,
                            generationNumber,
                            allocationIds[index],
                            allocation.ActiveOperations,
                            "An allocation does not accept a composite native operation.");
                    }

                    enteredCount++;
                }
            }
            catch
            {
                ExitCompositeAdmissionFailure(
                    generation,
                    ref allocations,
                    enteredCount);
                throw;
            }
        }
    }

    private void ExitCompositeAdmissionFailure(
        NativeGeneration generation,
        ref NativeCompositeAllocationBuffer allocations,
        int enteredCount)
    {
        for (int index = enteredCount - 1; index >= 0; index--)
        {
            // UGG override: UGG4003
            // Why: Only slots that were just used to enter their allocations are visited here.
            allocations[index]!.ExitOperation();
        }

        ExitGenerationOperation(generation);
    }

    internal void ExitOperation(
        NativeGeneration generation,
        NativeAllocation allocation,
        bool allocationEntered,
        bool generationEntered,
        string operation)
    {
        _ = operation;
        if (allocationEntered)
        {
            allocation.ExitOperation();
        }

        if (generationEntered)
        {
            ExitGenerationOperation(generation);
            return;
        }

    }

    internal void ExitCompositeOperation(
        NativeGeneration generation,
        ref NativeCompositeAllocationBuffer allocations,
        int count,
        bool allocationsEntered)
    {
        for (int index = count - 1; index >= 0; index--)
        {
            NativeAllocation? allocation = allocations[index];
            allocations[index] = null;
            if (allocationsEntered && allocation is not null)
            {
                allocation.ExitOperation();
            }
        }

        ExitGenerationOperation(generation);
    }

    private void ExitGenerationOperation(NativeGeneration generation)
    {
        int remaining = generation.ExitOperation();
        if (remaining != 0
            || (!generation.MemoryDetached
                && ReferenceEquals(
                    Volatile.Read(ref _current),
                    generation)))
        {
            return;
        }

        lock (_gate)
        {
            FinishOperationExitLocked(generation);
        }
    }

    private void FinishOperationExitLocked(NativeGeneration generation)
    {
        if (generation.MemoryDetached)
        {
            if (generation.ActiveOperations == 0
                && !HasArenaFastHazard(generation))
            {
                DrainDetachedGenerationLocked(generation);
            }

            return;
        }

        if (generation != _current
            && generation.ActiveOperations == 0
            && !HasArenaFastHazard(generation)
            && _retiredGenerations.Contains(generation))
        {
            DrainRetiredGenerationLocked(generation);
        }
    }

    internal void ReturnLease(
        long generationNumber,
        long allocationId,
        string operation = "Pooled.Dispose")
    {
        lock (_gate)
        {
            // UGG override: UGG3105
            // Why: The owner has no live generation, so this lease is already invalid and there is nothing to return.
            if (_lifecycle is NativeOwnerLifecycle.Disposed or NativeOwnerLifecycle.Returned or NativeOwnerLifecycle.Unleased)
            {
                return;
            }

            // UGG override: UGG3105
            // Why: A transition that invalidates the current leases is under way, so it takes this lease back itself.
            if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
            {
                return;
            }

            // UGG override: UGG4003
            // Why: Every lifecycle state except active returned just above, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            // UGG override: UGG3105
            // Why: The lease belongs to a generation that has ended and was taken back with it.
            if (generation.Number != generationNumber)
            {
                return;
            }

            if (!generation.Allocations.TryGetValue(allocationId, out NativeAllocation allocation))
            {
                // A thread cache may still hold the lease; fold the caches and look again.
                if (_threadCacheCount == 0)
                {
                    return;
                }

                RevokeThreadCachesLocked();
                if (!generation.Allocations.TryGetValue(allocationId, out allocation))
                {
                    return;
                }
            }

            if (allocation.Lifecycle != NativeAllocationLifecycle.Active)
            {
                return;
            }

            // UGG override: UGG3105
            // Why: The scope has ended and took this lease back with it.
            if (allocation.IsScoped
                && allocation.ScopeEpoch != generation.ScopeEpoch)
            {
                return;
            }

            if (!allocation.IsScoped)
            {
                generation.ReusableAllocations.EnsureCapacity(
                    checked(generation.ReusableAllocations.Count + 1));
            }

            if (allocation.Slab is not null && allocation.Length > 0)
            {
                generation.AvailableSlabs.EnsureCapacity(checked(generation.AvailableSlabs.Count + 1));
            }

            allocation.ReferenceRoots?.ReserveForClear(ClearSlotCount(allocation));
            int activeOperations =
                allocation.CloseOperationAdmission();
            if (activeOperations != 0)
            {
                allocation.OpenOperationAdmission();
                throw CreateInUseException(
                    operation,
                    generation.Number,
                    allocationId,
                    activeOperations,
                    "The lease has an active native operation. No storage was cleared or requeued.");
            }

            allocation.Lifecycle = NativeAllocationLifecycle.Returning;
            generation.LeaseReturnsInProgress++;
            try
            {
                if (allocation.ReferenceRoots is not null)
                {
                    EnsureNoInjectedClearFailureLocked(
                        operation,
                        afterStateChange: true);
                    ClearReferenceStorage(allocation);
                }
                else if (NativeMemoryAccounting.FillReturnedMemory)
                {
                    NativeMemoryAccounting.FillReturnedAllocation(allocation);
                }

                if (allocation.Slab is not null && allocation.Length > 0)
                {
                    generation.AddAvailableSlabOrdered(allocation.Slab);
                }

                PublishThreadCachePeak(generation);
                RecordPayloadReturn(generation, checked((long)allocation.StorageBytes), allocation.IsScoped);
                allocation.Lifecycle = NativeAllocationLifecycle.Returned;
                generation.Allocations.Remove(allocation.Id);
                if (!allocation.IsScoped)
                {
                    generation.ReusableAllocations.Add(allocation);
                    // UGG override: UGG7001
                    // Why: The next lease's quick path is set up only when exactly one free slab is beside that record. One reusable record means it is the one just returned, so the next lease may try it first.
                    generation.HotPoolAllocation =
                        generation.ReusableAllocations.Count == 1
                        && generation.AvailableSlabs.Count == 1
                            ? allocation
                            : null;
                }
            }
            catch
            {
                allocation.Lifecycle = NativeAllocationLifecycle.Active;
                allocation.OpenOperationAdmission();
                throw;
            }
            finally
            {
                generation.LeaseReturnsInProgress--;
            }
        }
    }

    internal void PrepareTransferReturnCapacity(long generationNumber, long allocationId)
    {
        lock (_gate)
        {
            NativeGeneration generation = EnsureActiveLocked("NativeShared.PrepareReturn", generationNumber, allocationId);
            if (generation.Number == generationNumber
                && _threadCacheCount != 0
                && !generation.Allocations.TryGetValue(allocationId, out _))
            {
                // A thread cache may still list the transferable lease.
                RevokeThreadCachesLocked();
            }

            if (generation.Number != generationNumber || !generation.Allocations.TryGetValue(allocationId, out NativeAllocation allocation)
                || allocation.Lifecycle != NativeAllocationLifecycle.Active)
            {
                throw CreateReturnedException("NativeShared.PrepareReturn", generationNumber, _generation, allocationId,
                    "The transferable payload is no longer active.");
            }
            generation.ReusableAllocations.EnsureCapacity(checked(generation.ReusableAllocations.Count + generation.Allocations.Count));
            generation.AvailableSlabs.EnsureCapacity(generation.Slabs.Count);
        }
    }

    internal void ReturnMemoryToNativeMemory() => ReturnMemory(NativeMemoryReturn.Free, "ReturnMemoryToNativeMemory");

    internal void ReturnMemoryToGarbageCollector() => ReturnMemory(NativeMemoryReturn.Reuse, "ReturnMemoryToGarbageCollector");

    internal void ReleaseLeasesToNativeMemory() => ReleaseLeases(NativeMemoryReturn.Free, "ReleaseLeasesToNativeMemory");

    internal void ReleaseLeasesToGarbageCollector() => ReleaseLeases(NativeMemoryReturn.Reuse, "ReleaseLeasesToGarbageCollector");

    internal void LeaseFromMemory()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            EnsureNotDisposedLocked("LeaseFromMemory", 0);
            if (_lifecycle == NativeOwnerLifecycle.Active)
            {
                throw CreateStateException("LeaseFromMemory", "The owner is already active; return its current generation first.", 0);
            }

            if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
            {
                throw CreateInUseException("LeaseFromMemory", _generation, 0, 0, "The owner is in a lifecycle transition.");
            }

            if (_kind == NativeOwnerKind.Region && _lifecycle == NativeOwnerLifecycle.Returned)
            {
                throw CreateStateException("LeaseFromMemory", "NativeRegion is a single-generation lexical owner and cannot be re-leased.", 0);
            }

            if (_lifecycle is not (NativeOwnerLifecycle.Unleased or NativeOwnerLifecycle.Returned))
            {
                throw CreateStateException("LeaseFromMemory", "The owner has no leasable generation.", 0);
            }

            NativeOwnerLifecycle observed = _lifecycle;
            NativeGeneration candidate = new(_generation, _budget, this);
            try
            {
                ReserveInitialStorageLocked(candidate, "activation reservation", observed);
            }
            catch
            {
                candidate.Owner.ReleaseToNative();
                throw;
            }

            _current = candidate;
            _lifecycle = NativeOwnerLifecycle.Active;
            EndArenaFastBoundary();
        }
    }

    internal void RecycleScoped()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            NativeGeneration generation = EnsureActiveLocked("RecycleScoped", 0, 0);
            if (generation.ScopedRecordCount == 0
                && !generation.FastArenaScopedActive
                && generation.ScopedTouchedSegments.Count == 0)
            {
                return;
            }

            BeginArenaFastBoundary();
            int activeOperations =
                generation.CloseOperationAdmission();
            try
            {
                if (activeOperations != 0
                    || generation.LeaseReturnsInProgress != 0
                    || generation.InitializationsInProgress != 0
                    || HasArenaFastInitializer()
                    || HasArenaFastHazard(generation))
                {
                    throw CreateInUseException(
                        "RecycleScoped",
                        generation.Number,
                        0,
                        activeOperations,
                        "A scoped allocation is still entered by a native operation.");
                }

                long nextScopeEpoch =
                    checked(generation.ScopeEpoch + 1);
                int referenceClearCount =
                    PrepareScopedCleanupLocked(generation);
                PreflightCommitBoundaries(
                    "RecycleScoped",
                    checked(
                        generation.ScopedRecordCount
                        + (generation.FastArenaScopedActive ? 1 : 0)),
                    slabTransferCount: 0,
                    bumpTransferCount: 0);
                if (referenceClearCount != 0)
                {
                    EnsureNoInjectedClearFailureLocked(
                        "RecycleScoped");
                }

                RecordArenaScopedReclaimedRanges(generation);

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
                foreach (NativeAllocation allocation in
                    generation.ScopedCleanupPending)
                {
                    if (!IsCurrentAllocation(
                            generation,
                            allocation))
                    {
                        continue;
                    }

                    ClearReferenceStorage(allocation);
                    if (NativeMemoryAccounting.FillReturnedMemory)
                    {
                        NativeMemoryAccounting.FillReturnedAllocation(allocation);
                    }
                    if (allocation.Slab is not null
                        && allocation.Length > 0)
                    {
                        generation.AddAvailableSlabOrdered(
                            allocation.Slab);
                    }
                }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
                foreach (NativeBumpSegment segment in
                    generation.ScopedTouchedSegments)
                {
                    if (segment.PendingScopeEpoch
                        == generation.ScopeEpoch)
                    {
                        segment.MarkReclaimedRange(
                            nextScopeEpoch,
                            segment.HighCursor,
                            segment.PendingScopeRangeEnd);
                        if (NativeMemoryAccounting.FillReturnedMemory
                            && !segment.ContainsReferenceRoots
                            && segment.PendingScopeRangeEnd > segment.HighCursor)
                        {
                            unsafe
                            {
                                NativeMemoryAccounting.FillReturnedRange(
                                    (byte*)segment.Segment.Pointer + checked((nint)segment.HighCursor),
                                    segment.PendingScopeRangeEnd - segment.HighCursor);
                            }
                        }

                        segment.HighCursor =
                            segment.PendingScopeRangeEnd;
                    }

                    segment.ClearPendingScopeRange();
                }
#pragma warning restore HLQ012

                generation.ScopedCleanupPending.Clear();
                RecycleArenaCompositeAllocationsLocked(
                    generation);
                long scopedPayloadBytes = Interlocked.Exchange(ref generation.ScopedInitializedPayloadBytes, 0);
                Interlocked.Add(ref generation.InitializedPayloadBytes, -scopedPayloadBytes);
                generation.FastArenaScopedActive = false;
                generation.ScopedRecordCount = 0;
                generation.ScopedBaselineActive = false;
                generation.ScopedTouchedSegments.Clear();
                generation.ScopeEpoch = nextScopeEpoch;
                ResetBumpTraversal(generation);
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    private static void RecordArenaScopedReclaimedRanges(
        NativeGeneration generation)
    {
        if (!generation.FastArenaScopedActive
            || generation.ScopedRecordCount != 0)
        {
            return;
        }

        int rangeCount = 0;
        nuint rangeBytes = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment segment in
            generation.ScopedTouchedSegments)
        {
            if (segment.PendingScopeEpoch
                    != generation.ScopeEpoch
                || segment.PendingScopeRangeEnd
                    <= segment.HighCursor)
            {
                continue;
            }

            nuint reusedBytes = segment.ReclaimedOverlap(
                segment.HighCursor,
                segment.PendingScopeRangeEnd
                    - segment.HighCursor,
                generation.ScopeEpoch);
            if (reusedBytes == 0)
            {
                continue;
            }

            rangeCount = checked(rangeCount + 1);
            rangeBytes = checked(rangeBytes + reusedBytes);
        }
#pragma warning restore HLQ012

        if (rangeCount != 0)
        {
            NativeMemoryAccounting.RecordReclaimedRangeReuse(
                rangeCount,
                rangeBytes);
        }
    }

    private static void RecycleArenaCompositeAllocationsLocked(
        NativeGeneration generation)
    {
        List<NativeAllocation>? materialized =
            generation.ArenaCompositeAllocations;
        if (materialized is null)
        {
            return;
        }

        for (int index = materialized.Count - 1;
            index >= 0;
            index--)
        {
            NativeAllocation allocation = materialized[index];
            if (!allocation.IsScoped
                || allocation.ScopeEpoch
                    != generation.ScopeEpoch)
            {
                continue;
            }

            allocation.Lifecycle =
                NativeAllocationLifecycle.Returned;
            materialized.RemoveAt(index);
        }
    }

    internal nuint ReserveRetainedMemory(nuint byteLength)
    {
        ArgumentOutOfRangeException.ThrowIfZero(byteLength);
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (!CanTrimLocked("ReserveRetainedMemory"))
            {
                return 0;
            }

            if (_kind is not (NativeOwnerKind.Region or NativeOwnerKind.Arena))
            {
                throw CreateStateException(
                    "ReserveRetainedMemory",
                    "Only a heterogeneous owner can reserve a byte segment.",
                    0);
            }

            // UGG override: UGG4003
            // Why: The check above lets only an active owner continue, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            if (!TryCloseForMaintenanceLocked(generation))
            {
                return 0;
            }

            try
            {
                NativeBumpSegment bump = AllocateBumpSegmentLocked(
                    generation, byteLength, byteLength, "retained reservation", _lifecycle);
                NativeSegment segment = bump.Segment;
                try
                {
                    AppendBumpSegmentLocked(generation, bump);
                    generation.Owner.AddSegment(segment);
                    NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
                    return byteLength;
                }
                catch
                {
                    generation.BumpSegments.Remove(bump);
                    generation.Owner.RemoveSegment(segment);
                    segment.FreeNow();
                    ResetBumpTraversal(generation);
                    throw;
                }
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    internal nuint ReserveExternalMemory(
        SafeBuffer buffer,
        nuint byteOffset,
        nuint byteLength)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfZero(byteLength);
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (!CanTrimLocked("ReserveExternalMemory"))
            {
                return 0;
            }

            if (_kind is not (NativeOwnerKind.Region or NativeOwnerKind.Arena))
            {
                throw CreateStateException(
                    "ReserveExternalMemory",
                    "Only a heterogeneous owner can reserve an external byte segment.",
                    0);
            }

            // UGG override: UGG4003
            // Why: The check above lets only an active owner continue, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            if (!TryCloseForMaintenanceLocked(generation))
            {
                return 0;
            }

            try
            {
                generation.BumpSegments.EnsureCapacity(
                    checked(generation.BumpSegments.Count + 1));
                generation.Owner.PrepareAddSegmentCapacity(1);
                long ordinal = checked(_nextSegmentOrdinal + 1);
                NativeSegment segment = NativeSegment.Borrow(
                    buffer,
                    byteOffset,
                    byteLength,
                    ordinal);
                _nextSegmentOrdinal = ordinal;
                NativeBumpSegment? bump = null;
                try
                {
                    bump = new(segment, ordinal);
                    AppendBumpSegmentLocked(generation, bump);
                    generation.Owner.AddSegment(segment);
                    return byteLength;
                }
                catch
                {
                    if (bump is not null) generation.BumpSegments.Remove(bump);
                    generation.Owner.RemoveSegment(segment);
                    segment.FreeNow();
                    ResetBumpTraversal(generation);
                    throw;
                }
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    internal nuint TrimRetainedMemory()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (!CanTrimLocked("TrimRetainedMemory"))
            {
                return 0;
            }

            // UGG override: UGG4003
            // Why: The check above lets only an active owner continue, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            if (!TryCloseForMaintenanceLocked(generation))
            {
                return 0;
            }

            try
            {
                nuint released = TrimRetainedMemoryLocked(null);
                NativeOwnerHistory.Increment(ref _trimCallCount, ref _historyOverflowed);
                NativeOwnerHistory.Add(ref _trimmedBytes, checked((long)released), ref _historyOverflowed);
                return released;
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    internal nuint TrimRetainedMemoryByBytes(nuint bytesToRelease)
    {
        if (bytesToRelease == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytesToRelease), "A zero trim request is not valid; use the parameterless trim operation.");
        }

        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (!CanTrimLocked("TrimRetainedMemoryByBytes"))
            {
                return 0;
            }

            // UGG override: UGG4003
            // Why: The check above lets only an active owner continue, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            if (!TryCloseForMaintenanceLocked(generation))
            {
                return 0;
            }

            try
            {
                nuint released =
                    TrimRetainedMemoryLocked(bytesToRelease);
                NativeOwnerHistory.Increment(ref _trimCallCount, ref _historyOverflowed);
                NativeOwnerHistory.Add(ref _trimmedBytes, checked((long)released), ref _historyOverflowed);
                return released;
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    internal nuint TrimRetainedMemoryByLeaseSize(
        int leaseLength,
        int elementSize,
        nuint alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseLength);
        ArgumentOutOfRangeException.ThrowIfZero(alignment);
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (!CanTrimLocked("TrimRetainedMemoryByLeaseSize"))
            {
                return 0;
            }

            // UGG override: UGG4003
            // Why: The check above lets only an active owner continue, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            if (!TryCloseForMaintenanceLocked(generation))
            {
                return 0;
            }

            try
            {
                nuint byteLength = CalculateByteLength(
                    leaseLength,
                    elementSize,
                    "lease-sized trim");
                nuint requested = _kind == NativeOwnerKind.Pool
                    ? byteLength
                    : ChooseBumpSegmentBytes(
                        generation,
                        RequiredFreshBumpBytes(byteLength, alignment));
                nuint released =
                    TrimRetainedMemoryLocked(requested);
                NativeOwnerHistory.Increment(ref _trimCallCount, ref _historyOverflowed);
                NativeOwnerHistory.Add(ref _trimmedBytes, checked((long)released), ref _historyOverflowed);
                return released;
            }
            finally
            {
                generation.OpenOperationAdmission();
                EndArenaFastBoundary();
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "Internal owner-kernel disposal disarms its emergency finalizer; the outer owner exposes IDisposable.")]
    internal void Dispose()
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            if (_lifecycle == NativeOwnerLifecycle.Disposed)
            {
                return;
            }

            if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
            {
                throw CreateInUseException("Dispose", _generation, 0, 0, "Another lifecycle transition is already using the owner gate.");
            }

            NativeGeneration? admissionGeneration = _current;
            BeginArenaFastBoundary();
            admissionGeneration?.CloseOperationAdmission();
            try
            {
                EnsureOwnerWideIdleLocked(
                    "Dispose",
                    "No current, retired, or quarantined generation was invalidated or freed.");

                if (_lifecycle == NativeOwnerLifecycle.Unleased)
                {
                    // Disposal frees what the owner holds under either policy:
                    // it proved the owner idle and invalidated its generations,
                    // so nothing waits for finalization. A concurrent owner keeps
                    // nothing for reuse.
                    ReleaseOwnerWideStorageLocked();

                    _current = null;
                    _retiredGenerations.Clear();
                    _quarantinedGenerations.Clear();
                    _lifecycle = NativeOwnerLifecycle.Disposed;
                    ReleaseCacheSlot();
                    _budget = null;
                    GC.SuppressFinalize(this);
                    return;
                }

                if (_lifecycle == NativeOwnerLifecycle.Returned)
                {
                    EnsureNoInjectedClearFailureLocked("Dispose");
                    PrepareOwnerWideClearLocked(skipActiveOperations: false);
                    PreflightCommitBoundaries(
                        "Dispose",
                        CountOwnerWideClearableAllocationsLocked(skipActiveOperations: false),
                        slabTransferCount: 0,
                        bumpTransferCount: 0);
                    ClearOwnerWideAllocationsLocked(skipActiveOperations: false);
                    _lifecycle = NativeOwnerLifecycle.Returning;
                    InvalidateOwnerWideGenerationsLocked();
                    ReleaseOwnerWideStorageLocked();

                    _current = null;
                    _retiredGenerations.Clear();
                    _quarantinedGenerations.Clear();
                    _lifecycle = NativeOwnerLifecycle.Disposed;
                    ReleaseCacheSlot();
                    _budget = null;
                    GC.SuppressFinalize(this);
                    return;
                }

                long nextGenerationNumber = checked(_generation + 1);
                EnsureNoInjectedClearFailureLocked("Dispose");
                PrepareOwnerWideClearLocked(skipActiveOperations: false);
                PreflightCommitBoundaries(
                    "Dispose",
                    CountOwnerWideClearableAllocationsLocked(skipActiveOperations: false),
                    slabTransferCount: 0,
                    bumpTransferCount: 0);
                ClearOwnerWideAllocationsLocked(skipActiveOperations: false);
                _lifecycle = NativeOwnerLifecycle.Returning;
                InvalidateOwnerWideGenerationsLocked();
                ReleaseOwnerWideStorageLocked();

                _current = null;
                _generation = nextGenerationNumber;
                _retiredGenerations.Clear();
                _quarantinedGenerations.Clear();
                _lifecycle = NativeOwnerLifecycle.Disposed;
                ReleaseCacheSlot();
                _budget = null;
                GC.SuppressFinalize(this);
            }
            catch
            {
                if (admissionGeneration is not null
                    && ReferenceEquals(_current, admissionGeneration)
                    && _lifecycle == NativeOwnerLifecycle.Active)
                {
                    admissionGeneration.OpenOperationAdmission();
                    EndArenaFastBoundary();
                }

                throw;
            }
        }
    }

    private void ReserveInitialStorageLocked(NativeGeneration generation, string operation, NativeOwnerLifecycle observedLifecycle)
    {
        if (_kind == NativeOwnerKind.Pool)
        {
            int reservationCount = (_preAllocateBytes == 0 ? 0 : 1)
                + (_preLease == 0 ? 0 : 1);
            if (reservationCount == 0)
            {
                return;
            }

            generation.Slabs.EnsureCapacity(
                checked(generation.Slabs.Count + reservationCount));
            generation.AvailableSlabs.EnsureCapacity(
                checked(generation.AvailableSlabs.Count + reservationCount));
            generation.Owner.PrepareAddSegmentCapacity(reservationCount);
            if (_preAllocateBytes != 0)
            {
                NativeSlab rawSlab = AddPoolRawSlabLocked(
                    generation,
                    _preAllocateBytes,
                    operation,
                    observedLifecycle);
                generation.AddSlabOrdered(rawSlab);
                generation.AddAvailableSlabOrdered(rawSlab);
            }

            if (_preLease != 0)
            {
                int capacity = checked((int)_preLease);
                NativeSlab typedSlab = AddPoolSlabLocked(
                    generation,
                    capacity,
                    operation,
                    observedLifecycle);
                generation.AddSlabOrdered(typedSlab);
                generation.AddAvailableSlabOrdered(typedSlab);
            }
        }
        else if (_kind is NativeOwnerKind.Region or NativeOwnerKind.Arena
            && _preAllocateBytes > 0)
        {
            NativeBumpSegment bump = AllocateBumpSegmentLocked(
                generation, _preAllocateBytes, _preAllocateBytes, operation, observedLifecycle);
            NativeSegment segment = bump.Segment;
            AppendBumpSegmentLocked(generation, bump);
            generation.Owner.AddSegment(segment);
            NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
        }
    }

    private NativeBumpSegment AllocateBumpSegmentLocked(
        NativeGeneration generation, nuint preferredBytes, nuint minimumBytes,
        string operation, NativeOwnerLifecycle observedLifecycle)
    {
        long ordinal = checked(_nextSegmentOrdinal + 1);
        NativeSegment segment = NativeSegment.Allocate(
            preferredBytes, _ownerKind, generation.Number, operation,
            observedLifecycle, zeroed: false, budget: _budget,
            minimumByteLength: minimumBytes,
            backingHistory: _backingHistory, allocationOrdinal: ordinal);
        _nextSegmentOrdinal = ordinal;
        try
        {
            // Admission precedes bank/control growth. A metadata failure must
            // physically release its payload and return its charge as well.
            generation.BumpSegments.EnsureCapacity(checked(generation.BumpSegments.Count + 1));
            generation.Owner.PrepareAddSegmentCapacity(1);
            return new NativeBumpSegment(segment, ordinal);
        }
        catch
        {
            segment.FreeNow();
            throw;
        }
    }

    private NativeSlab AddPoolSlabLocked(NativeGeneration generation, int capacity, string operation, NativeOwnerLifecycle observedLifecycle)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        nuint byteLength = CalculateByteLength(capacity, _storageElementSize, operation);
        return AddPoolSlabLocked(
            generation,
            capacity,
            byteLength,
            operation,
            observedLifecycle);
    }

    private NativeSlab AddPoolRawSlabLocked(
        NativeGeneration generation,
        nuint byteLength,
        string operation,
        NativeOwnerLifecycle observedLifecycle)
    {
        ArgumentOutOfRangeException.ThrowIfZero(byteLength);
        nuint usableElements = byteLength / (nuint)_storageElementSize;
        // UGG override: UGG3104
        // Why: Capacity is an int element count, so it stops at the int maximum; the reservation keeps its full byte size.
        int capacity = usableElements > int.MaxValue
            ? int.MaxValue
            : (int)usableElements;
        return AddPoolSlabLocked(
            generation,
            capacity,
            byteLength,
            operation,
            observedLifecycle);
    }

    private NativeSlab AddPoolSlabLocked(
        NativeGeneration generation,
        int capacity,
        nuint byteLength,
        string operation,
        NativeOwnerLifecycle observedLifecycle)
    {
        long ordinal = checked(_nextSegmentOrdinal + 1);
        NativeSegment segment = NativeSegment.Allocate(
            byteLength,
            _ownerKind,
            generation.Number,
            operation,
            observedLifecycle,
            zeroed: false,
            budget: _budget,
            backingHistory: _backingHistory,
            allocationOrdinal: ordinal);
        _nextSegmentOrdinal = ordinal;
        try
        {
            generation.Owner.AddSegment(segment);
        }
        catch
        {
            segment.FreeNow();
            throw;
        }

        try
        {
            NativeSlab slab = new(segment, capacity, _containsReferences, ordinal);
            NativeOwnerHistory.Increment(ref _freshSegmentAllocationCount, ref _historyOverflowed);
            return slab;
        }
        catch
        {
            generation.Owner.RemoveSegment(segment);
            segment.FreeNow();
            throw;
        }
    }

    // The smallest available slab that holds the length, the oldest of those.
    private static NativeSlab? TakeSmallestAvailableSlabLocked(NativeGeneration generation, int length) =>
        generation.AvailableSlabs.TakeSmallest(length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeAllocation?
        TakeHotPoolAllocationLocked(
            NativeGeneration generation,
            int length)
    {
        NativeAllocation? allocation =
            generation.HotPoolAllocation;
        generation.HotPoolAllocation = null;
        // UGG override: UGG7001
        // Why: The quick path applies only when exactly one slab is free; otherwise the normal search runs. The quick path applies only when exactly one reusable record is kept; otherwise the normal search runs.
        if (allocation?.Slab is not NativeSlab slab
            || slab.Capacity < length
            || allocation.Lifecycle
                != NativeAllocationLifecycle.Returned
            || generation.ReusableAllocations.Count != 1
            || generation.AvailableSlabs.Count != 1
            || !ReferenceEquals(
                generation.ReusableAllocations[^1],
                allocation)
            || !ReferenceEquals(
                generation.AvailableSlabs[^1],
                slab))
        {
            return null;
        }

        generation.ReusableAllocations.RemoveAt(
            generation.ReusableAllocations.Count - 1);
        generation.AvailableSlabs.RemoveAt(
            generation.AvailableSlabs.Count - 1);
        return allocation;
    }

    // A scoped range takes a segment's top. The owner's lane allocates up to its
    // segment's top without the owner lock, so a thread other than the owner
    // places no scoped range in a lane segment (skipLaneSegments): the lane
    // could cross the range before the segment's top moves. Unscoped ranges
    // skip lane segments on every thread.
    private static NativeBumpSegment? FindBumpSpaceLocked(NativeGeneration generation, nuint byteLength, nuint alignment, bool scoped, bool skipLaneSegments = false)
    {
        if (generation.BumpSegments.Count == 0)
        {
            return null;
        }

        if (scoped)
        {
            // UGG override: UGG7001
            // Why: The last index of a list is one below its count.
            int start = Math.Min(
                Math.Max(generation.ScopedBumpTraversalIndex, 0),
                generation.BumpSegments.Count - 1);
            for (int index = start; index >= 0; index--)
            {
                NativeMemoryAccounting.RecordBumpTraversalVisit();
                NativeBumpSegment segment = generation.BumpSegments[index];
                if (segment.IsArenaTransferSegment
                    || (skipLaneSegments && segment.IsArenaFastSegment)
                    || segment.HighCursor < segment.LowCursor
                    || byteLength > segment.HighCursor - segment.LowCursor)
                {
                    continue;
                }

                nuint candidate = AlignDown(segment.HighCursor - byteLength, alignment);
                if (candidate >= segment.LowCursor && byteLength <= segment.HighCursor - candidate)
                {
                    generation.ScopedBumpTraversalIndex = index;
                    return segment;
                }
            }
        }
        else
        {
            // UGG override: UGG7001
            // Why: The last index of a list is one below its count.
            int start = Math.Min(
                Math.Max(generation.OrdinaryBumpTraversalIndex, 0),
                generation.BumpSegments.Count - 1);
            for (int index = start; index < generation.BumpSegments.Count; index++)
            {
                NativeMemoryAccounting.RecordBumpTraversalVisit();
                NativeBumpSegment segment = generation.BumpSegments[index];
                if (segment.IsArenaFastSegment
                    || segment.IsArenaTransferSegment)
                {
                    continue;
                }

                nuint candidate = AlignUp(segment.LowCursor, alignment);
                if (candidate <= segment.HighCursor && byteLength <= segment.HighCursor - candidate)
                {
                    generation.OrdinaryBumpTraversalIndex = index;
                    return segment;
                }
            }
        }

        if (scoped)
        {
            generation.ScopedBumpTraversalIndex = -1;
        }
        else
        {
            generation.OrdinaryBumpTraversalIndex = generation.BumpSegments.Count;
        }

        return null;
    }

    private static void AppendBumpSegmentLocked(NativeGeneration generation, NativeBumpSegment segment)
    {
        int previousCount = generation.BumpSegments.Count;
        int newIndex = generation.AddBumpOrdered(segment);
        if (previousCount == 0 || generation.OrdinaryBumpTraversalIndex >= previousCount)
        {
            generation.OrdinaryBumpTraversalIndex = newIndex;
        }

        if (segment.AllocationOrdinal >= generation.BumpSegments[^1].AllocationOrdinal)
        {
            generation.ScopedBumpTraversalIndex = newIndex;
        }
    }

    private static void ResetBumpTraversal(NativeGeneration generation)
    {
        generation.OrdinaryBumpTraversalIndex = 0;
        generation.ScopedBumpTraversalIndex = generation.BumpSegments.Count - 1;
    }

    private static long BeginScopedLocked(NativeGeneration generation)
    {
        if (!generation.ScopedBaselineActive)
        {
            generation.ScopedTouchedSegments.Clear();
            generation.ScopedBaselineActive = true;
        }

        return generation.ScopeEpoch;
    }

    private static void TrackScopedRangeLocked(
        NativeGeneration generation,
        NativeBumpSegment segment,
        nuint start,
        nuint originalHighCursor)
    {
        if (segment.PendingScopeEpoch == generation.ScopeEpoch)
        {
            segment.ExtendPendingScopeRange(start);
            return;
        }

        segment.BeginPendingScopeRange(generation.ScopeEpoch, start, originalHighCursor);
        generation.ScopedTouchedSegments.Add(segment);
    }

    private static void ClearScopedRangesLocked(NativeGeneration generation)
    {
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment segment in generation.ScopedTouchedSegments)
        {
            segment.ClearPendingScopeRange();
        }
#pragma warning restore HLQ012

        generation.ScopedTouchedSegments.Clear();
    }

    private void ReturnMemory(NativeMemoryReturn policy, string operation)
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            EnsureNotDisposedLocked(operation, 0);
            if (_lifecycle == NativeOwnerLifecycle.Returned)
            {
                throw CreateReturnedException(operation, _generation, _generation, 0, "The current generation has already been returned.");
            }

            if (_lifecycle == NativeOwnerLifecycle.Unleased)
            {
                throw CreateStateException(operation, "The owner has not been leased; activate it with LeaseFromMemory first.", 0);
            }

            if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
            {
                throw CreateInUseException(operation, _generation, 0, 0, "Another lifecycle transition is already using the owner gate.");
            }

            bool tolerant = policy == NativeMemoryReturn.Reuse;
            // UGG override: UGG4003
            // Why: The checks above throw for every lifecycle state except active, and an active owner has a current generation.
            NativeGeneration generation = _current!;
            BeginArenaFastBoundary();
            generation.CloseOperationAdmission();
            bool completed = false;
            try
            {
                if (tolerant)
                {
                    EnsureOwnerWideLeaseReturnsIdleLocked(operation, "No individual lease return was left in progress.");
                }
                else
                {
                    EnsureOwnerWideIdleLocked(operation, "No lease was invalidated, detached, or freed.");
                }
                long nextGenerationNumber = checked(_generation + 1);
                EnsureNoInjectedClearFailureLocked(operation);
                NativeSlab[] retiredSlabs = SnapshotRetiredSlabsLocked(generation, operation);
                NativeBumpSegment[] retiredBumps = SnapshotRetiredBumpsLocked(generation, operation);
                PrepareRetiredStorageLocked(
                    generation,
                    retiredSlabs,
                    retiredBumps,
                    operation,
                    reserveQuarantineSlot:
                        tolerant
                        && (generation.ActiveOperations != 0
                            || HasArenaFastHazard(generation)));
                if (tolerant
                    && (generation.ActiveOperations != 0
                        || HasArenaFastHazard(generation)))
                {
                    _retiredGenerations.EnsureCapacity(checked(_retiredGenerations.Count + 1));
                }

                if (!tolerant)
                {
                    PrepareOwnerWideClearLocked(skipActiveOperations: false);
                    PreflightCommitBoundaries(
                        operation,
                        CountOwnerWideClearableAllocationsLocked(skipActiveOperations: false),
                        slabTransferCount: 0,
                        bumpTransferCount: 0);
                    ClearOwnerWideAllocationsLocked(skipActiveOperations: false);
                    _lifecycle = NativeOwnerLifecycle.Returning;
                    InvalidateOwnerWideGenerationsLocked();
                    ReleaseOwnerWideStorageLocked();
                    _current = null;
                    _generation = nextGenerationNumber;
                    _retiredGenerations.Clear();
                    _quarantinedGenerations.Clear();
                    _lifecycle = NativeOwnerLifecycle.Returned;
                    completed = true;
                    return;
                }

                bool deferAllCleanup =
                    generation.ActiveOperations != 0
                    || HasArenaFastHazard(generation);
                PreflightCommitBoundaries(
                    operation,
                    deferAllCleanup
                        ? 0
                        : CountClearableAllocations(
                            generation,
                            skipActiveOperations: false),
                    slabTransferCount: 0,
                    bumpTransferCount: 0);
                if (!deferAllCleanup)
                {
                    ClearGenerationAllocationsLocked(
                        generation,
                        skipActiveOperations: false);
                }

                _lifecycle = NativeOwnerLifecycle.Returning;
                InvalidateOwnerWideGenerationsLocked();
                DetachOwnerWideStorageLocked();
                _current = null;
                _generation = nextGenerationNumber;
                _lifecycle = NativeOwnerLifecycle.Returned;
                completed = true;
            }
            finally
            {
                if (!completed
                    && ReferenceEquals(_current, generation)
                    && _lifecycle == NativeOwnerLifecycle.Active)
                {
                    generation.OpenOperationAdmission();
                    EndArenaFastBoundary();
                }
            }
        }
    }

    private void ReleaseLeases(NativeMemoryReturn policy, string operation)
    {
        lock (_gate)
        {
            RevokeThreadCachesLocked();
            EnsureNotDisposedLocked(operation, 0);
            if (_kind == NativeOwnerKind.Region)
            {
                throw CreateStateException(operation, "NativeRegion has one lexical generation and does not release leases.", 0);
            }

            NativeGeneration current = EnsureActiveLocked(operation, 0, 0);
            BeginArenaFastBoundary();
            current.CloseOperationAdmission();
            bool completed = false;
            try
            {
                bool tolerant =
                    policy == NativeMemoryReturn.Reuse;
                if (current.LeaseReturnsInProgress != 0
                    || current.InitializationsInProgress != 0
                    || HasArenaFastInitializer()
                    || (!tolerant
                        && (current.ActiveOperations != 0
                            || HasArenaFastHazard(current))))
                {
                    throw CreateInUseException(operation, current.Number, 0, current.ActiveOperations, "No lease generation was invalidated or reset.");
                }

                EnsureNoInjectedClearFailureLocked(operation);
                bool retainAllSegments =
                    tolerant
                    && (current.ActiveOperations != 0
                        || HasArenaFastHazard(current));
                long nextGenerationNumber = checked(current.Number + 1);
                NativeSlab[] slabs = SnapshotRetiredSlabsLocked(current, operation);
                NativeBumpSegment[] bumps = SnapshotRetiredBumpsLocked(current, operation);
                NativeGeneration next = new(nextGenerationNumber, _budget, this);
                try
                {
                    int slabTransferCount = 0;
                    foreach (NativeSlab slab in slabs)
                    {
                        if (!retainAllSegments
                            && !IsSegmentBusy(current, slab))
                        {
                            slabTransferCount++;
                        }
                    }

                    int bumpTransferCount = 0;
                    foreach (NativeBumpSegment bump in bumps)
                    {
                        if (!retainAllSegments
                            && !IsSegmentBusy(current, bump))
                        {
                            bumpTransferCount++;
                        }
                    }

                    NativeSlab[] retiredSlabs = CreateRetiredSlabSnapshot(slabs, slabTransferCount, current);
                    NativeBumpSegment[] retiredBumps = CreateRetiredBumpSnapshot(bumps, bumpTransferCount, current);
                    PrepareRetiredStorageLocked(
                        current,
                        retiredSlabs,
                        retiredBumps,
                        operation,
                        reserveQuarantineSlot: retainAllSegments);
                    (int rejoinableSlabs, int rejoinableBumps) = CountPotentialRejoinSegmentsLocked(
                        retiredSlabs,
                        retiredBumps);
                    next.Slabs.EnsureCapacity(checked(slabTransferCount + rejoinableSlabs));
                    next.AvailableSlabs.EnsureCapacity(checked(slabTransferCount + rejoinableSlabs));
                    next.BumpSegments.EnsureCapacity(checked(bumpTransferCount + rejoinableBumps));
                    next.Owner.PrepareAddSegmentCapacity(
                        checked(slabTransferCount + bumpTransferCount + rejoinableSlabs + rejoinableBumps));
                    if (retainAllSegments)
                    {
                        _retiredGenerations.EnsureCapacity(checked(_retiredGenerations.Count + 1));
                    }

                    PreflightCommitBoundaries(
                        operation,
                        retainAllSegments
                            ? 0
                            : CountClearableAllocations(
                                current,
                                skipActiveOperations: false),
                        slabTransferCount,
                        bumpTransferCount);
                }
                catch
                {
                    next.Owner.ReleaseToNative();
                    throw;
                }

                _lifecycle = NativeOwnerLifecycle.RollingOver;
                try
                {
                    if (!retainAllSegments)
                    {
                        ClearGenerationAllocationsLocked(
                            current,
                            skipActiveOperations: false);
                    }

                    foreach (NativeSlab slab in slabs)
                    {
                        if (!retainAllSegments
                            && !IsSegmentBusy(current, slab))
                        {
                            TransferSegmentLocked(current, next, slab.Segment);
                            current.Slabs.Remove(slab);
                            current.AvailableSlabs.Remove(slab);
                            next.AddSlabOrdered(slab);
                            next.AddAvailableSlabOrdered(slab);
                        }
                    }

                    foreach (NativeBumpSegment bump in bumps)
                    {
                        if (!retainAllSegments
                            && !IsSegmentBusy(current, bump))
                        {
                            bump.LowCursor = 0;
                            bump.HighCursor = bump.Segment.ByteLength;
                            bump.IsArenaFastSegment = false;
                            bump.IsArenaTransferSegment = false;
                            TransferSegmentLocked(current, next, bump.Segment);
                            current.BumpSegments.Remove(bump);
                            next.AddBumpOrdered(bump);
                        }
                    }

                    ResetBumpTraversal(next);

                    InvalidateGenerationLocked(current);
                    _current = next;
                    _generation = next.Number;
                    _lifecycle = NativeOwnerLifecycle.Active;
                    if (retainAllSegments)
                    {
                        current.RetiredNativeBytes =
                            checked((long)GetGenerationSegmentBytes(current));
                        if (current.RetiredNativeBytes != 0)
                        {
                            NativeMemoryAccounting.RecordRetiredBytes((nuint)current.RetiredNativeBytes, add: true, metricsEpoch: current.Owner.MetricsEpoch);
                        }

                        _retiredGenerations.Add(current);
                        _budget?.RecordGenerationTransition(
                            NativeMemoryTraceKind.GenerationRetired, Id, current.Number,
                            (nuint)current.RetiredNativeBytes);
                        if (current.ActiveOperations == 0
                            && !HasArenaFastHazard(current))
                        {
                            DrainRetiredGenerationLocked(current);
                        }
                    }
                    else
                    {
                        current.Owner.ReleaseToNative();
                    }

                    EndArenaFastBoundary();
                    completed = true;
                }
                catch
                {
                    _lifecycle = NativeOwnerLifecycle.Active;
                    if (!ReferenceEquals(_current, next))
                    {
                        next.Owner.ReleaseToNative();
                    }
                    throw;
                }
            }
            finally
            {
                if (!completed
                    && ReferenceEquals(_current, current)
                    && _lifecycle == NativeOwnerLifecycle.Active)
                {
                    current.OpenOperationAdmission();
                    EndArenaFastBoundary();
                }
            }
        }
    }

    private void DrainRetiredGenerationLocked(NativeGeneration generation)
    {
        if (generation.MemoryDetached)
        {
            DrainDetachedGenerationLocked(generation);
            return;
        }

        NativeSlab[] slabs = generation.RetiredSlabs;
        NativeBumpSegment[] bumps = generation.RetiredBumps;
        NativeGeneration? current = _current;
        string operation = "DrainRetiredGeneration";
        long failedAllocationId = 0;
        long failedSegmentOrdinal = 0;
        string failedBoundary = "retired generation drain";

        try
        {
            bool canRejoin = current is not null && _lifecycle != NativeOwnerLifecycle.Disposed;
            PreflightCommitBoundaries(
                operation,
                CountClearableAllocations(generation, skipActiveOperations: false),
                canRejoin ? slabs.Length : 0,
                canRejoin ? bumps.Length : 0);
            NativeMemoryTestHooks.BeginPostCommitSequence();

            foreach (NativeAllocation allocation in generation.Allocations.Values)
            {
                failedAllocationId = allocation.Id;
                failedSegmentOrdinal = GetSegmentOrdinal(allocation);
                failedBoundary = "clear";
                ClearAllocationStorageReserved(allocation);
                NativeMemoryTestHooks.CheckPostCommitBoundary(operation, "clear");
            }

            if (!canRejoin)
            {
                _retiredGenerations.Remove(generation);
                if (generation.RetiredNativeBytes != 0)
                {
                    NativeMemoryAccounting.RecordRetiredBytes((nuint)generation.RetiredNativeBytes, add: false, metricsEpoch: generation.Owner.MetricsEpoch);
                    generation.RetiredNativeBytes = 0;
                }

                generation.Owner.ReleaseToNative();
                return;
            }

            foreach (NativeSlab slab in slabs)
            {
                failedSegmentOrdinal = slab.AllocationOrdinal;
                failedBoundary = "slab transfer";
                // UGG override: UGG4003
                // Why: This point is reached only when rejoining is possible, which requires a current generation.
                TransferSegmentLocked(generation, current!, slab.Segment);
                generation.Slabs.Remove(slab);
                generation.AvailableSlabs.Remove(slab);
                // UGG override: UGG4003
                // Why: This point is reached only when rejoining is possible, which requires a current generation.
                current!.AddSlabOrdered(slab);
                current.AddAvailableSlabOrdered(slab);
                NativeMemoryTestHooks.CheckPostCommitBoundary(operation, "slab transfer");
            }

            foreach (NativeBumpSegment bump in bumps)
            {
                failedSegmentOrdinal = bump.AllocationOrdinal;
                failedBoundary = "bump transfer";
                bump.LowCursor = 0;
                bump.HighCursor = bump.Segment.ByteLength;
                bump.IsArenaFastSegment = false;
                bump.IsArenaTransferSegment = false;
                // UGG override: UGG4003
                // Why: This point is reached only when rejoining is possible, which requires a current generation.
                TransferSegmentLocked(generation, current!, bump.Segment);
                generation.BumpSegments.Remove(bump);
                // UGG override: UGG4003
                // Why: This point is reached only when rejoining is possible, which requires a current generation.
                current!.AddBumpOrdered(bump);
                NativeMemoryTestHooks.CheckPostCommitBoundary(operation, "bump transfer");
            }

            generation.AvailableSlabs.Clear();
            generation.BumpSegments.Clear();
            // UGG override: UGG4003
            // Why: This point is reached only when rejoining is possible, which requires a current generation.
            ResetBumpTraversal(current!);
            _retiredGenerations.Remove(generation);
            if (generation.RetiredNativeBytes != 0)
            {
                NativeMemoryAccounting.RecordRetiredBytes((nuint)generation.RetiredNativeBytes, add: false, metricsEpoch: generation.Owner.MetricsEpoch);
                generation.RetiredNativeBytes = 0;
            }

            generation.Owner.ReleaseToNative();
        }
        catch (Exception exception)
        {
            _retiredGenerations.Remove(generation);
            QuarantineGenerationStorageLocked(generation, current, slabs, bumps);
            if (generation.RetiredNativeBytes != 0)
            {
                NativeMemoryAccounting.RecordRetiredBytes((nuint)generation.RetiredNativeBytes, add: false, metricsEpoch: generation.Owner.MetricsEpoch);
                generation.RetiredNativeBytes = 0;
            }

            throw CreateQuarantinedException(
                operation,
                generation.Number,
                failedAllocationId,
                failedSegmentOrdinal,
                failedBoundary,
                exception);
        }
    }

    private void DrainDetachedGenerationLocked(NativeGeneration generation)
    {
        const string operation = "DrainDetachedGeneration";
        long failedAllocationId = 0;
        long failedSegmentOrdinal = 0;
        string failedBoundary = "detached clear";

        try
        {
            PreflightCommitBoundaries(
                operation,
                CountClearableAllocations(generation, skipActiveOperations: false),
                slabTransferCount: 0,
                bumpTransferCount: 0);
            NativeMemoryTestHooks.BeginPostCommitSequence();

            foreach (NativeAllocation allocation in generation.Allocations.Values)
            {
                failedAllocationId = allocation.Id;
                failedSegmentOrdinal = GetSegmentOrdinal(allocation);
                failedBoundary = "clear";
                ClearAllocationStorageReserved(allocation);
                allocation.Lifecycle = NativeAllocationLifecycle.Returned;
                NativeMemoryTestHooks.CheckPostCommitBoundary(operation, "clear");
            }

            generation.Allocations.Clear();
            generation.ScopedAllocationBank.Clear();
            generation.ScopedCleanupPending.Clear();
            generation.ScopedRecordCount = 0;
            generation.ScopedBaselineActive = false;
            ClearScopedRangesLocked(generation);
            if (generation.RetiredNativeBytes != 0)
            {
                NativeMemoryAccounting.RecordRetiredBytes(
                    (nuint)generation.RetiredNativeBytes,
                    add: false,
                    metricsEpoch: generation.Owner.MetricsEpoch);
                generation.RetiredNativeBytes = 0;
            }
        }
        catch (Exception exception)
        {
            throw CreateDetachedCleanupException(
                operation,
                generation,
                failedAllocationId,
                failedSegmentOrdinal,
                failedBoundary,
                exception);
        }
    }

    private static void TransferSegmentLocked(NativeGeneration source, NativeGeneration destination, NativeSegment segment)
    {
        destination.Owner.AddSegment(segment);
        source.Owner.RemoveSegment(segment);
    }

    private void QuarantineGenerationStorageLocked(
        NativeGeneration generation,
        NativeGeneration? current,
        NativeSlab[] slabs,
        NativeBumpSegment[] bumps)
    {
        foreach (NativeSlab slab in slabs)
        {
            generation.Slabs.Remove(slab);
            generation.AvailableSlabs.Remove(slab);
            generation.Owner.RemoveSegment(slab.Segment);
            current?.Slabs.Remove(slab);
            current?.AvailableSlabs.Remove(slab);
            current?.Owner.RemoveSegment(slab.Segment);
            generation.Owner.AddSegment(slab.Segment);
        }

        foreach (NativeBumpSegment bump in bumps)
        {
            generation.BumpSegments.Remove(bump);
            generation.Owner.RemoveSegment(bump.Segment);
            current?.BumpSegments.Remove(bump);
            current?.Owner.RemoveSegment(bump.Segment);
            generation.Owner.AddSegment(bump.Segment);
        }

        generation.AvailableSlabs.Clear();
        generation.BumpSegments.Clear();
        generation.IsQuarantined = true;
        _quarantinedGenerations.Add(generation);
        _budget?.RecordGenerationTransition(
            NativeMemoryTraceKind.GenerationQuarantined, Id, generation.Number,
            (nuint)generation.RetiredNativeBytes);
        if (current is not null)
        {
            ResetBumpTraversal(current);
        }
    }

    private NativeAllocationQuarantinedException CreateQuarantinedException(
        string operation,
        long generation,
        long allocationId,
        long segmentOrdinal,
        string boundary,
        Exception innerException) =>
        new(
            $"{_ownerKind}.{operation} quarantined ended generation {generation} storage at segment {segmentOrdinal} after a cleanup failure at {boundary}. The storage remains physically owned but is removed from all reusable banks and will not be reused; dispose the owner to release it. (lifecycle {_lifecycle})",
            _ownerKind,
            generation,
            _generation,
            operation,
            ActiveOperationCountLocked(),
            allocationId,
            segmentOrdinal,
            boundary,
            _lifecycle,
            innerException);

    private NativeAllocationQuarantinedException CreateDetachedCleanupException(
        string operation,
        NativeGeneration generation,
        long allocationId,
        long segmentOrdinal,
        string boundary,
        Exception innerException) =>
        new(
            $"{_ownerKind}.{operation} could not clear detached generation {generation.Number} at {boundary}. The storage remains detached and finalizable; it is no longer owned by the allocator and will not be synchronously released or reused (lifecycle {_lifecycle}).",
            _ownerKind,
            generation.Number,
            _generation,
            operation,
            activeOperationCount: 0,
            allocationId,
            segmentOrdinal,
            boundary,
            _lifecycle,
            innerException);

    private static long GetSegmentOrdinal(NativeAllocation allocation) =>
        allocation.Slab?.AllocationOrdinal ?? allocation.BumpSegment?.AllocationOrdinal ?? 0;

    private static void InvalidateGenerationLocked(NativeGeneration generation)
    {
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            allocation.Lifecycle = NativeAllocationLifecycle.Returned;
        }

        foreach (NativeArenaTransferBatchState batch in
            generation.ArenaTransferBatchSnapshot)
        {
            batch.Invalidate();
        }

        generation.AvailableSlabs.Clear();
        generation.ScopedAllocationBank.Clear();
        generation.ScopedCleanupPending.Clear();
        generation.ScopedRecordCount = 0;
        generation.ScopedBaselineActive = false;
        ClearScopedRangesLocked(generation);
    }

    private NativeGeneration EnsureActiveLocked(string operation, long generationNumber, long allocationId)
    {
        EnsureNotDisposedLocked(operation, allocationId);
        if (_lifecycle == NativeOwnerLifecycle.Returned)
        {
            throw CreateReturnedException(operation, generationNumber, _generation, allocationId, "The owner generation is returned.");
        }

        if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
        {
            throw CreateInUseException(operation, generationNumber, allocationId, 0, "The owner is in a lifecycle transition and rejects new operations.");
        }

        if (_lifecycle == NativeOwnerLifecycle.Unleased)
        {
            throw CreateStateException(operation, "The owner has not been leased; activate it with LeaseFromMemory first.", allocationId);
        }

        return _current ?? throw new InvalidOperationException("The active native owner has no generation.");
    }

    private bool CanTrimLocked(string operation)
    {
        EnsureNotDisposedLocked(operation, 0);
        if (_lifecycle is NativeOwnerLifecycle.Unleased or NativeOwnerLifecycle.Returned)
        {
            return false;
        }

        if (_lifecycle is NativeOwnerLifecycle.Returning or NativeOwnerLifecycle.RollingOver)
        {
            throw CreateInUseException(operation, _generation, 0, ActiveOperationCountLocked(), "The owner is in a lifecycle transition and cannot be trimmed.");
        }

        return true;
    }

    private bool TryCloseForMaintenanceLocked(
        NativeGeneration generation)
    {
        BeginArenaFastBoundary();
        int activeOperations =
            generation.CloseOperationAdmission();
        if (activeOperations == 0
            && !HasArenaFastInitializer()
            && !HasArenaFastHazard(generation)
            && generation.LeaseReturnsInProgress == 0
            && generation.InitializationsInProgress == 0)
        {
            return true;
        }

        generation.OpenOperationAdmission();
        EndArenaFastBoundary();
        return false;
    }

    private void EnsureNotDisposedLocked(string operation, long allocationId)
    {
        if (_lifecycle == NativeOwnerLifecycle.Disposed)
        {
            throw new NativeAllocationDisposedException(
                $"{_ownerKind}.{operation} cannot run because the owner is permanently disposed (lifecycle {NativeOwnerLifecycle.Disposed}).",
                _ownerKind,
                _generation,
                _generation,
                operation,
                ActiveOperationCountLocked(),
                allocationId,
                NativeOwnerLifecycle.Disposed);
        }
    }

    private static bool IsCurrentAllocation(
        NativeGeneration generation,
        NativeAllocation allocation) =>
        allocation.Lifecycle == NativeAllocationLifecycle.Active
        && (!allocation.IsScoped
            || allocation.ScopeEpoch == generation.ScopeEpoch);

    private static void ClearAllocationStorage(NativeAllocation allocation)
    {
        ClearReferenceStorage(allocation);
    }

    private static void ClearReferenceStorage(NativeAllocation allocation)
    {
        if (allocation.ReferenceRoots is not null)
        {
            allocation.ClearValues();
        }
    }

    private static void ClearAllocationStorageReserved(NativeAllocation allocation)
    {
        if (allocation.ReferenceRoots is not null)
        {
            allocation.ClearValues(reservedRootCapacity: true);
        }
    }

    private static NativeSlab[] SnapshotRetiredSlabsLocked(NativeGeneration generation, string operation)
    {
        if (NativeMemoryTestHooks.ConsumeRetiredSnapshotPreparationFailure())
        {
            throw new InvalidOperationException($"Injected retired-generation snapshot preparation failure during {operation}.");
        }

        return generation.Slabs.ToArray();
    }

    private static NativeBumpSegment[] SnapshotRetiredBumpsLocked(NativeGeneration generation, string operation)
    {
        if (NativeMemoryTestHooks.ConsumeRetiredSnapshotPreparationFailure())
        {
            throw new InvalidOperationException($"Injected retired-generation snapshot preparation failure during {operation}.");
        }

        return generation.BumpSegments.ToArray();
    }

    private static NativeSlab[] CreateRetiredSlabSnapshot(
        NativeSlab[] slabs,
        int transferCount,
        NativeGeneration generation)
    {
        if (transferCount == 0)
        {
            return slabs;
        }

        int retiredCount = checked(slabs.Length - transferCount);
        if (retiredCount == 0)
        {
            return [];
        }

        NativeSlab[] retired = new NativeSlab[retiredCount];
        int index = 0;
        foreach (NativeSlab slab in slabs)
        {
            if (IsSegmentBusy(generation, slab))
            {
                retired[index++] = slab;
            }
        }

        return retired;
    }

    private static NativeBumpSegment[] CreateRetiredBumpSnapshot(
        NativeBumpSegment[] bumps,
        int transferCount,
        NativeGeneration generation)
    {
        if (transferCount == 0)
        {
            return bumps;
        }

        int retiredCount = checked(bumps.Length - transferCount);
        if (retiredCount == 0)
        {
            return [];
        }

        NativeBumpSegment[] retired = new NativeBumpSegment[retiredCount];
        int index = 0;
        foreach (NativeBumpSegment bump in bumps)
        {
            if (IsSegmentBusy(generation, bump))
            {
                retired[index++] = bump;
            }
        }

        return retired;
    }

    private (int Slabs, int Bumps) CountPotentialRejoinSegmentsLocked(
        NativeSlab[] newlyRetiredSlabs,
        NativeBumpSegment[] newlyRetiredBumps)
    {
        int slabs = newlyRetiredSlabs.Length;
        int bumps = newlyRetiredBumps.Length;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration retired in _retiredGenerations)
        {
            if (retired.MemoryDetached)
            {
                continue;
            }

            slabs = checked(slabs + retired.RetiredSlabs.Length);
            bumps = checked(bumps + retired.RetiredBumps.Length);
        }
#pragma warning restore HLQ012

        return (slabs, bumps);
    }

    private void PrepareRetiredStorageLocked(
        NativeGeneration generation,
        NativeSlab[] retiredSlabs,
        NativeBumpSegment[] retiredBumps,
        string operation,
        bool reserveQuarantineSlot)
    {
        generation.RetiredSlabs = retiredSlabs;
        generation.RetiredBumps = retiredBumps;
        PrepareGenerationClearLocked(generation, skipActiveOperations: false);
        generation.Owner.PrepareAddSegmentCapacity(checked(retiredSlabs.Length + retiredBumps.Length));

        int outstandingQuarantineReservations = checked(
            _retiredGenerations.Count + (reserveQuarantineSlot ? 1 : 0));
        if (outstandingQuarantineReservations != 0)
        {
            if (reserveQuarantineSlot && NativeMemoryTestHooks.ConsumeQuarantineReservationFailure())
            {
                throw new InvalidOperationException($"Injected quarantine-slot reservation failure during {operation}.");
            }

            _quarantinedGenerations.EnsureCapacity(
                checked(_quarantinedGenerations.Count + outstandingQuarantineReservations));
        }
    }

    private static int ClearSlotCount(NativeAllocation allocation)
    {
        return allocation.ReferenceRoots is null || allocation.StorageBytes == 0
            ? 0
            : checked((int)(allocation.StorageBytes / (nuint)IntPtr.Size));
    }

    private static bool WillClear(NativeAllocation allocation, bool skipActiveOperations) =>
        !skipActiveOperations || allocation.ActiveOperations == 0;

    private static void PrepareGenerationClearLocked(
        NativeGeneration generation,
        bool skipActiveOperations)
    {
        int slots = 0;
        int availableSlabs = 0;
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            if (!WillClear(allocation, skipActiveOperations))
            {
                continue;
            }

            slots = checked(slots + ClearSlotCount(allocation));
            if (allocation.Slab is not null && allocation.Length > 0)
            {
                availableSlabs++;
            }
        }

        generation.ReferenceRoots.ReserveForClear(slots);
        if (availableSlabs != 0)
        {
            generation.AvailableSlabs.EnsureCapacity(checked(generation.AvailableSlabs.Count + availableSlabs));
        }
    }

    private static int PrepareScopedCleanupLocked(
        NativeGeneration generation)
    {
        int slots = 0;
        int availableSlabs = 0;
        int referenceClearCount = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeAllocation allocation in
            generation.ScopedCleanupPending)
        {
            if (!IsCurrentAllocation(generation, allocation))
            {
                continue;
            }

            int allocationSlots = ClearSlotCount(allocation);
            if (allocationSlots != 0)
            {
                slots = checked(slots + allocationSlots);
                referenceClearCount++;
            }

            if (allocation.Slab is not null && allocation.Length > 0)
            {
                availableSlabs++;
            }
        }
#pragma warning restore HLQ012

        generation.ReferenceRoots.ReserveForClear(slots);
        if (availableSlabs != 0)
        {
            generation.AvailableSlabs.EnsureCapacity(
                checked(generation.AvailableSlabs.Count + availableSlabs));
        }

        return referenceClearCount;
    }

    private static int CountClearableAllocations(NativeGeneration generation, bool skipActiveOperations)
    {
        int count = 0;
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            if (WillClear(allocation, skipActiveOperations))
            {
                count++;
            }
        }

        return count;
    }

    private static void PreflightCommitBoundaries(
        string operation,
        int clearCount,
        int slabTransferCount,
        int bumpTransferCount)
    {
        if (!NativeMemoryTestHooks.HasForcedCommitBoundary)
        {
            return;
        }

        NativeMemoryTestHooks.BeginCommitSequence();
        for (int index = 0; index < clearCount; index++)
        {
            NativeMemoryTestHooks.CheckCommitBoundary(operation, "clear");
        }

        for (int index = 0; index < slabTransferCount; index++)
        {
            NativeMemoryTestHooks.CheckCommitBoundary(operation, "slab transfer");
        }

        for (int index = 0; index < bumpTransferCount; index++)
        {
            NativeMemoryTestHooks.CheckCommitBoundary(operation, "bump transfer");
        }
    }

    private static void ClearGenerationAllocationsLocked(NativeGeneration generation, bool skipActiveOperations)
    {
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            if (allocation.ReferenceRoots is null
                || (skipActiveOperations
                    && allocation.ActiveOperations != 0))
            {
                continue;
            }

            ClearReferenceStorage(allocation);
        }
    }

    private int CountOwnerWideClearableAllocationsLocked(bool skipActiveOperations)
    {
        int count = 0;
        if (_current is not null && !_current.MemoryDetached)
        {
            count = checked(count + CountClearableAllocations(_current, skipActiveOperations));
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            count = checked(count + CountClearableAllocations(generation, skipActiveOperations));
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            count = checked(count + CountClearableAllocations(generation, skipActiveOperations));
        }
#pragma warning restore HLQ012

        return count;
    }

    private void PrepareOwnerWideClearLocked(bool skipActiveOperations)
    {
        if (_current is not null && !_current.MemoryDetached)
        {
            PrepareGenerationClearLocked(_current, skipActiveOperations);
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            PrepareGenerationClearLocked(generation, skipActiveOperations);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            PrepareGenerationClearLocked(generation, skipActiveOperations);
        }
#pragma warning restore HLQ012
    }

    private void ClearOwnerWideAllocationsLocked(bool skipActiveOperations)
    {
        if (_current is not null && !_current.MemoryDetached)
        {
            ClearGenerationAllocationsLocked(_current, skipActiveOperations);
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            ClearGenerationAllocationsLocked(generation, skipActiveOperations);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            ClearGenerationAllocationsLocked(generation, skipActiveOperations);
        }
#pragma warning restore HLQ012
    }

    private void InvalidateOwnerWideGenerationsLocked()
    {
        if (_current is not null && !_current.MemoryDetached)
        {
            InvalidateGenerationLocked(_current);
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            InvalidateGenerationLocked(generation);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            InvalidateGenerationLocked(generation);
        }
#pragma warning restore HLQ012
    }

    private void ReleaseOwnerWideStorageLocked()
    {
        if (_current is not null && !_current.MemoryDetached)
        {
            ReleaseGenerationStorageLocked(_current);
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            ReleaseGenerationStorageLocked(generation);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            ReleaseGenerationStorageLocked(generation);
        }
#pragma warning restore HLQ012
    }

    private static void ReleaseGenerationStorageLocked(NativeGeneration generation)
    {
        if (generation.RetiredNativeBytes != 0)
        {
            NativeMemoryAccounting.RecordRetiredBytes(
                (nuint)generation.RetiredNativeBytes,
                add: false,
                metricsEpoch: generation.Owner.MetricsEpoch);
            generation.RetiredNativeBytes = 0;
        }

        generation.Owner.ReleaseToNative();
    }

    private void DetachOwnerWideStorageLocked()
    {
        if (_current is not null)
        {
            _current.MemoryDetached = true;
            _current.Owner.Detach();
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            generation.MemoryDetached = true;
            generation.Owner.Detach();
            if (generation.ActiveOperations == 0 && generation.RetiredNativeBytes != 0)
            {
                NativeMemoryAccounting.RecordRetiredBytes(
                    (nuint)generation.RetiredNativeBytes,
                    add: false,
                    metricsEpoch: generation.Owner.MetricsEpoch);
                generation.RetiredNativeBytes = 0;
            }
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            generation.MemoryDetached = true;
            generation.Owner.Detach();
            if (generation.ActiveOperations == 0 && generation.RetiredNativeBytes != 0)
            {
                NativeMemoryAccounting.RecordRetiredBytes(
                    (nuint)generation.RetiredNativeBytes,
                    add: false,
                    metricsEpoch: generation.Owner.MetricsEpoch);
                generation.RetiredNativeBytes = 0;
            }
        }
#pragma warning restore HLQ012

        _retiredGenerations.Clear();
        _quarantinedGenerations.Clear();
    }

    private static void EnsureNoInjectedClearFailureLocked(string operation, bool afterStateChange = false)
    {
        if (NativeMemoryTestHooks.ConsumeForcedClearFailure())
        {
            string timing = afterStateChange
                ? "after entering the reversible transition; the owner state will be rolled back"
                : "before the owner state changed";
            throw new InvalidOperationException($"Injected native clear failure during {operation} {timing}.");
        }
    }

    private nuint TrimRetainedMemoryLocked(nuint? requestedBytes)
    {
        nuint released = 0;
        if (_kind == NativeOwnerKind.Pool)
        {
            // UGG override: UGG4003
            // Why: Every caller first confirms under the lock that the owner is active, and an active owner has a current generation.
            NativeGeneration current = _current!;
            for (int index = current.Slabs.Count - 1;
                index >= 0 && (requestedBytes is null || released < requestedBytes.Value);
                index--)
            {
                NativeSlab slab = current.Slabs[index];
                if (!current.AvailableSlabs.Remove(slab))
                {
                    continue;
                }

                foreach (NativeAllocation allocation in current.Allocations.Values
                    .Where(allocation => !IsCurrentAllocation(current, allocation)
                        && ReferenceEquals(allocation.Slab, slab))
                    .ToArray())
                {
                    current.Allocations.Remove(allocation.Id);
                }

                current.Slabs.Remove(slab);
                current.Owner.RemoveSegment(slab.Segment);
                slab.Segment.FreeNow();
                released = checked(released + slab.Segment.AllocationByteLength);
            }

            return released;
        }

        // UGG override: UGG4003
        // Why: Every caller first confirms under the lock that the owner is active, and an active owner has a current generation.
        NativeGeneration generation = _current!;
        for (int index = generation.BumpSegments.Count - 1; index >= 0; index--)
        {
            NativeBumpSegment segment = generation.BumpSegments[index];
            if (requestedBytes is not null && released >= requestedBytes.Value)
            {
                break;
            }

            if (!segment.IsCompletelyIdle)
            {
                break;
            }

            if (ReferenceEquals(
                    segment,
                    _arenaFastSegment))
            {
                _arenaFastSegment = null;
                _arenaFastCursor = 0;
            }

            if (ReferenceEquals(
                    segment,
                    _arenaFastScopedSegment))
            {
                _arenaFastScopedSegment = null;
            }

            if (ReferenceEquals(
                    segment,
                    _arenaTransferCentralSegment))
            {
                _arenaTransferCentralSegment = null;
            }

            segment.IsArenaFastSegment = false;
            segment.IsArenaTransferSegment = false;

            generation.BumpSegments.RemoveAt(index);
            generation.Owner.RemoveSegment(segment.Segment);
            segment.Segment.FreeNow();
            released = checked(released + segment.Segment.AllocationByteLength);
            ResetBumpTraversal(generation);
        }

        return released;
    }

    private static nuint GetBusySegmentBytes(NativeGeneration generation)
    {
        nuint total = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeSlab slab in generation.Slabs)
        {
            if (IsSegmentBusy(generation, slab))
            {
                total = checked(total + slab.Segment.AllocationByteLength);
            }
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment bump in generation.BumpSegments)
        {
            if (IsSegmentBusy(generation, bump))
            {
                total = checked(total + bump.Segment.AllocationByteLength);
            }
        }
#pragma warning restore HLQ012

        return total;
    }

    private static nuint GetGenerationSegmentBytes(
        NativeGeneration generation)
    {
        nuint total = 0;
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeSlab slab in generation.Slabs)
        {
            total = checked(total + slab.Segment.AllocationByteLength);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeBumpSegment bump in generation.BumpSegments)
        {
            total = checked(total + bump.Segment.AllocationByteLength);
        }
#pragma warning restore HLQ012

        return total;
    }

    private static bool IsSegmentBusy(NativeGeneration generation, NativeSlab slab)
    {
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            if (allocation.ActiveOperations != 0 && ReferenceEquals(allocation.Slab, slab))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSegmentBusy(NativeGeneration generation, NativeBumpSegment bump)
    {
        foreach (NativeAllocation allocation in generation.Allocations.Values)
        {
            if (allocation.ActiveOperations != 0 && ReferenceEquals(allocation.BumpSegment, bump))
            {
                return true;
            }
        }

        return false;
    }

    private static nuint CalculateByteLength(int length, int elementSize, string operation)
    {
        try
        {
            return checked((nuint)length * (nuint)elementSize);
        }
        catch (OverflowException exception)
        {
            throw new OverflowException($"The {operation} byte count overflows native addressable storage.", exception);
        }
    }

    private static nuint ChooseBumpSegmentBytes(NativeGeneration generation, nuint requiredBytes)
    {
        nuint previous = generation.BumpSegments.Count == 0 ? 0 : generation.BumpSegments[^1].Segment.ByteLength;
        nuint growth = DefaultBumpSegmentBytes;
        if (previous != 0)
        {
            try
            {
                growth = checked(previous * 2);
            }
            catch (OverflowException)
            {
                growth = requiredBytes;
            }
        }

        return Math.Max(requiredBytes, Math.Max(DefaultBumpSegmentBytes, growth));
    }

    private static nuint RequiredFreshBumpBytes(
        nuint byteLength,
        nuint alignment) =>
        alignment <= NativeSegment.Alignment
            ? byteLength
            : checked(byteLength + alignment - 1);

    private static nuint AlignUp(nuint value, nuint alignment)
    {
        nuint remainder = value % alignment;
        return remainder == 0 ? value : checked(value + alignment - remainder);
    }

    private static nuint AlignDown(nuint value, nuint alignment) => value - value % alignment;

    private static NativeAllocation RentAllocationLocked(
        NativeGeneration generation,
        long id,
        NativeSlab? slab,
        NativeBumpSegment? bumpSegment,
        nuint offsetBytes,
        int length,
        int capacity,
        nuint storageBytes,
        NativeReferenceRootTable? referenceRoots,
        bool scoped,
        long scopeEpoch,
        bool preserveScopedRegistration = false)
    {
        if (bumpSegment is not null && referenceRoots is not null)
        {
            bumpSegment.ContainsReferenceRoots = true;
        }

        if (scoped
            && generation.ScopedRecordCount
                < generation.ScopedAllocationBank.Count)
        {
            NativeAllocation scopedAllocation =
                generation.ScopedAllocationBank[
                    generation.ScopedRecordCount];
            if (!preserveScopedRegistration)
            {
                generation.Allocations.Remove(
                    scopedAllocation.Id);
            }

            scopedAllocation.Reset(
                id,
                slab,
                bumpSegment,
                offsetBytes,
                length,
                capacity,
                storageBytes,
                referenceRoots,
                scoped: true,
                scopeEpoch);
            return scopedAllocation;
        }

        NativeAllocation allocation;
        if (generation.ReusableAllocations.Count == 0)
        {
            allocation = new NativeAllocation(
                generation,
                id,
                slab,
                bumpSegment,
                offsetBytes,
                length,
                capacity,
                storageBytes,
                referenceRoots,
                scoped,
                scopeEpoch);
        }
        else
        {
            int last = generation.ReusableAllocations.Count - 1;
            allocation = generation.ReusableAllocations[last];
            generation.ReusableAllocations.RemoveAt(last);
            allocation.Reset(
                id,
                slab,
                bumpSegment,
                offsetBytes,
                length,
                capacity,
                storageBytes,
                referenceRoots,
                scoped,
                scopeEpoch);
        }

        if (scoped)
        {
            generation.ScopedAllocationBank.Add(allocation);
        }

        return allocation;
    }

    private static void ReleaseLastScopedRecordLocked(
        NativeGeneration generation,
        NativeAllocation allocation)
    {
        int recordCount = generation.ScopedRecordCount;
        if (recordCount == 0
            || !ReferenceEquals(
                generation.ScopedAllocationBank[recordCount - 1],
                allocation))
        {
            return;
        }

        generation.ScopedRecordCount = recordCount - 1;
    }

    // A thread with an armed cache takes identities from its reserved block, so
    // its locked and cached leases stay consecutive.
    private long NextAllocationIdLocked() =>
        _threadCacheCount != 0
        && NativePoolThreadCaches.Find(Id, _cacheSlot) is { Generation: not null } cache
        && cache.NextId <= cache.LastId
            ? cache.NextId++
            : checked(++_nextAllocationId);

    private int ActiveOperationCountLocked() => GetOwnerWideActivityLocked().ActiveOperations;

    // The current, retired or quarantined generation with this number.
    private NativeGeneration? FindGenerationLocked(long number)
    {
        if (number == NoArenaFastHazard)
        {
            return null;
        }

        if (_current is { } current && current.Number == number)
        {
            return current;
        }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.Number == number)
            {
                return generation;
            }
        }

        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.Number == number)
            {
                return generation;
            }
        }
#pragma warning restore HLQ012

        return null;
    }

    private OwnerWideActivity GetOwnerWideActivityLocked()
    {
        int activeOperations = 0;
        int leaseReturnsInProgress = 0;
        int busyGenerationCount = 0;
        long firstBusyGeneration = 0;

        AccumulateOwnerWideActivity(
            _current is { MemoryDetached: false } ? _current : null,
            ref activeOperations,
            ref leaseReturnsInProgress,
            ref busyGenerationCount,
            ref firstBusyGeneration);
#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _retiredGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            AccumulateOwnerWideActivity(
                generation,
                ref activeOperations,
                ref leaseReturnsInProgress,
                ref busyGenerationCount,
                ref firstBusyGeneration);
        }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
        foreach (NativeGeneration generation in _quarantinedGenerations)
        {
            if (generation.MemoryDetached)
            {
                continue;
            }

            AccumulateOwnerWideActivity(
                generation,
                ref activeOperations,
                ref leaseReturnsInProgress,
                ref busyGenerationCount,
                ref firstBusyGeneration);
        }
#pragma warning restore HLQ012

        NativeGeneration? arenaHazard = FindGenerationLocked(
            Volatile.Read(ref _arenaFastHazardNumber));
        bool activeArenaHazard = arenaHazard is
        { MemoryDetached: false };
        NativeGeneration? arenaInitializer =
            HasArenaFastInitializer()
                ? _arenaFastGeneration ?? _current
                : null;
        bool activeArenaInitializer = arenaInitializer is
        { MemoryDetached: false };
        if (activeArenaHazard)
        {
            activeOperations = checked(
                activeOperations + 1);
        }

        if (activeArenaInitializer)
        {
            leaseReturnsInProgress = checked(
                leaseReturnsInProgress + 1);
        }

        NativeGeneration? fastBusyGeneration =
            arenaHazard ?? arenaInitializer;
        if ((activeArenaHazard
                || activeArenaInitializer)
            && fastBusyGeneration is not null
            && fastBusyGeneration.ActiveOperations == 0
            && fastBusyGeneration.LeaseReturnsInProgress == 0
            && fastBusyGeneration.InitializationsInProgress == 0)
        {
            busyGenerationCount = checked(
                busyGenerationCount + 1);
            if (firstBusyGeneration == 0
                || fastBusyGeneration.Number
                    < firstBusyGeneration)
            {
                firstBusyGeneration =
                    fastBusyGeneration.Number;
            }
        }

        return new OwnerWideActivity(
            activeOperations,
            leaseReturnsInProgress,
            busyGenerationCount,
            firstBusyGeneration);
    }

    private static void AccumulateOwnerWideActivity(
        NativeGeneration? generation,
        ref int activeOperations,
        ref int leaseReturnsInProgress,
        ref int busyGenerationCount,
        ref long firstBusyGeneration)
    {
        if (generation is null)
        {
            return;
        }

        int generationOperations = checked(
            generation.ActiveOperations
            + CountArenaTransferOperations(generation));
        activeOperations = checked(
            activeOperations + generationOperations);
        leaseReturnsInProgress = checked(
            leaseReturnsInProgress
            + generation.LeaseReturnsInProgress
            + generation.InitializationsInProgress);
        // UGG override: UGG3105
        // Why: A generation with no running operation, return or initialization is not counted as busy.
        if (generationOperations == 0
            && generation.LeaseReturnsInProgress == 0
            && generation.InitializationsInProgress == 0)
        {
            return;
        }

        busyGenerationCount = checked(busyGenerationCount + 1);
        if (firstBusyGeneration == 0 || generation.Number < firstBusyGeneration)
        {
            firstBusyGeneration = generation.Number;
        }
    }

    private NativeAllocationInUseException CreateOwnerWideInUseException(
        string operation,
        string reason)
    {
        OwnerWideActivity activity = GetOwnerWideActivityLocked();
        string firstGeneration = activity.BusyGenerationCount == 0
            ? "none"
            : activity.FirstBusyGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new NativeAllocationInUseException(
            $"{_ownerKind}.{operation} could not complete because native ownership is in use across the owner. {reason} Owner-wide activity: {activity.ActiveOperations} active operation(s), {activity.LeaseReturnsInProgress} lease-return token(s), {activity.BusyGenerationCount} busy generation(s); first busy generation {firstGeneration}.",
            _ownerKind,
            activity.FirstBusyGeneration == 0 ? _generation : activity.FirstBusyGeneration,
            _generation,
            operation,
            activity.ActiveOperations,
            allocationId: 0,
            currentLifecycle: _lifecycle,
            ownerWideLeaseReturnCount: activity.LeaseReturnsInProgress,
            ownerWideBusyGenerationCount: activity.BusyGenerationCount);
    }

    private void EnsureOwnerWideIdleLocked(string operation, string reason)
    {
        OwnerWideActivity activity = GetOwnerWideActivityLocked();
        if (activity.ActiveOperations != 0 || activity.LeaseReturnsInProgress != 0)
        {
            throw CreateOwnerWideInUseException(operation, reason);
        }
    }

    private void EnsureOwnerWideLeaseReturnsIdleLocked(string operation, string reason)
    {
        OwnerWideActivity activity = GetOwnerWideActivityLocked();
        if (activity.LeaseReturnsInProgress != 0)
        {
            throw CreateOwnerWideInUseException(operation, reason);
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly record struct OwnerWideActivity(
        int ActiveOperations,
        int LeaseReturnsInProgress,
        int BusyGenerationCount,
        long FirstBusyGeneration);

    private NativeAllocationReturnedException CreateReturnedException(string operation, long generation, long currentGeneration, long allocationId, string reason) =>
        new(
            $"{_ownerKind}.{operation} cannot access native storage. {reason} The handle belongs to generation {generation}; the owner is currently at generation {currentGeneration} (lifecycle {_lifecycle}).",
            _ownerKind,
            generation,
            currentGeneration,
            operation,
            ActiveOperationCountLocked(),
            allocationId,
            _lifecycle);

    private NativeAllocationInUseException CreateInUseException(string operation, long generation, long allocationId, int activeOperationCount, string reason) =>
        new(
            $"{_ownerKind}.{operation} could not complete for generation {generation} because native ownership is in use (lifecycle {_lifecycle}). {reason}",
            _ownerKind,
            generation,
            _generation,
            operation,
            activeOperationCount,
            allocationId,
            _lifecycle,
            0,
            0);

    private NativeAllocationStateException CreateStateException(string operation, string reason, long allocationId) =>
        new(
            $"{_ownerKind}.{operation} is invalid for the current owner state (lifecycle {_lifecycle}). {reason}",
            _ownerKind,
            _generation,
            _generation,
            operation,
            ActiveOperationCountLocked(),
            allocationId,
            _lifecycle);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
    private void DisposeFromFinalizer()
    {
        NativeGeneration? generation;
        lock (_gate)
        {
            if (_lifecycle == NativeOwnerLifecycle.Disposed)
            {
                return;
            }

            generation = _current;
            _current = null;
            _lifecycle = NativeOwnerLifecycle.Disposed;
            ReleaseCacheSlot();
        }

        // UGG override: UGG3106
        // Why: This runs from the finalizer, which must not throw; storage not yet released when an error occurs may stay allocated until the process exits.
        try
        {
            if (generation is not null && !generation.MemoryDetached)
            {
                generation.Owner.ReleaseToNative();
            }

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeGeneration retired in _retiredGenerations)
            {
                if (!retired.MemoryDetached)
                {
                    retired.Owner.ReleaseToNative();
                }
            }
#pragma warning restore HLQ012

#pragma warning disable HLQ012 // Retain the enumerator's mutation checks during ownership cleanup; a span removes them.
            foreach (NativeGeneration quarantined in _quarantinedGenerations)
            {
                if (!quarantined.MemoryDetached)
                {
                    quarantined.Owner.ReleaseToNative();
                }
            }
#pragma warning restore HLQ012
        }
        catch
        {
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    ~NativeOwnerKernel() => DisposeFromFinalizer();
}
