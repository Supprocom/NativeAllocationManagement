using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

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

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeMemoryTestMetrics(
    long AllocationCount,
    long ZeroedAllocationCount,
    long FreeCount,
    long DetachedGenerationCount,
    long OutstandingNativeBytes,
    long DetachedNativeBytes,
    long RetiredNativeBytes,
    long BumpTraversalVisitCount,
    long ReusedNativeSegmentCount,
    long ReclaimedRangeReuseCount = 0,
    long ReclaimedRangeReuseBytes = 0,
    long StorageClearCount = 0,
    long StorageClearBytes = 0,
    long WrittenClearBytes = 0,
    long ReallocationCount = 0)
{
    internal bool HistoryOverflowed { get; init; }
    internal long MetricsEpoch { get; init; }
    internal long CopiedBytes { get; init; }
    internal long RetainedNativeBytes => OutstandingNativeBytes - DetachedNativeBytes;
}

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
[StructLayout(LayoutKind.Sequential)]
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
/// reservations.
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
/// <param name="RequestedBytes">Current initialized logical demand, except thread-confined arenas report occupied bump bytes including padding/pending reservations.</param>
/// <param name="RetainedBytes">Known owned extent bytes retained in the current storage bank, including headers/padding; excludes retired banks and provider-owned payload.</param>
/// <param name="RetiredBytes">Known owned extent bytes held by retired or quarantined banks, not detached physical storage.</param>
/// <param name="SegmentCount">Storage slabs/bump segments in the current bank, including attached external ranges; a direct owner has at most one backing block.</param>
/// <param name="AvailableSegmentCount">Completely idle current slabs or bump segments; direct owners report their unused active block. This is not free-byte capacity.</param>
/// <param name="RetiredSegmentCount">Storage segments in retired or quarantined banks; unavailable for ordinary allocation.</param>
/// <param name="TrimmedBytes">Owner-lifetime sum of extent bytes physically released by explicit trim operations; saturated histories set HistoryOverflowed.</param>
/// <param name="TrimCallCount">Completed explicit owner trim calls, including calls releasing zero bytes; lifetime history independent of process measurement reset.</param>
/// <param name="FreshSegmentAllocationCount">Owner-lifetime count of successful first backing-segment acquisitions, not reuse or direct-builder reallocations; saturated histories set HistoryOverflowed.</param>
[StructLayout(LayoutKind.Sequential)]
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
    private static int _forcedManagedPublicationBoundary;
    private static int _forcedAccountingClaimBoundary;
    private static Action<string>? _beforeOperationEntry;
    private static int _operationHooksEnabled;

    // Set when a test arms any fault or hook and cleared only by Reset, so the
    // reuse caches check one flag while no test injects anything.
    private static int _faultsArmed;

    internal static void Reset()
    {
        NativeMemoryAccounting.ResetForTests();
        Interlocked.Exchange(ref _forcedFailures, 0);
        Interlocked.Exchange(ref _forcedManagedPublicationBoundary, 0);
        Interlocked.Exchange(ref _forcedAccountingClaimBoundary, 0);
        Volatile.Write(ref _beforeOperationEntry, null);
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

    internal static long RecordAllocation(nuint bytes, bool zeroed) => NativeMemoryAccounting.RecordAllocation(bytes, zeroed);
    internal static long RecordReallocation(nuint previous, nuint bytes, long epoch) => NativeMemoryAccounting.RecordReallocation(previous, bytes, epoch);
    internal static void RecordFree(nuint bytes, bool detached, long epoch) => NativeMemoryAccounting.RecordFree(bytes, detached, epoch);
    internal static void RecordDetachedGeneration(long epoch) => NativeMemoryAccounting.RecordDetachedGeneration(epoch);
    internal static void RecordDetachedBytes(nuint bytes, long epoch) => NativeMemoryAccounting.RecordDetachedBytes(bytes, epoch);
    internal static void RecordRetiredBytes(nuint bytes, bool add, long epoch) => NativeMemoryAccounting.RecordRetiredBytes(bytes, add, epoch);
    internal static NativeMemoryTestMetrics Snapshot() => NativeMemoryAccounting.Snapshot();
    internal static NativeMemoryStatistics SnapshotPublic() => NativeMemoryAccounting.SnapshotPublic();
    internal static void RecordBumpTraversalVisit() => NativeMemoryAccounting.RecordBumpTraversalVisit();
    internal static void RecordReusedNativeSegment() => NativeMemoryAccounting.RecordReusedNativeSegment();
    internal static void RecordReclaimedRangeReuse(nuint bytes) => NativeMemoryAccounting.RecordReclaimedRangeReuse(bytes);
    internal static void RecordReclaimedRangeReuse(int ranges, nuint bytes) => NativeMemoryAccounting.RecordReclaimedRangeReuse(ranges, bytes);
    internal static void RecordStorageClear(nuint bytes, nuint written) => NativeMemoryAccounting.RecordStorageClear(bytes, written);

    // Storage reuse caches skip physical allocation and return; they stand down
    // while a test injects a failure into either path.
    internal static bool FaultInjectionPending =>
        Volatile.Read(ref _faultsArmed) != 0
        && AnyFaultPending;

    private static bool AnyFaultPending =>
        Volatile.Read(ref _forcedFailures) != 0
        || Volatile.Read(ref _forcedManagedPublicationBoundary) != 0
        || OperationHooksEnabled;

    internal static bool OperationHooksEnabled =>
        Volatile.Read(ref _operationHooksEnabled) != 0;

    internal static void SetBeforeOperationEntry(Action<string>? callback)
    {
        Volatile.Write(ref _beforeOperationEntry, callback);
        RefreshOperationHooksEnabled();
    }

    internal static void NotifyBeforeOperationEntry(string operation)
    {
        if (Volatile.Read(ref _operationHooksEnabled) == 0)
        {
            return;
        }

        Volatile.Read(ref _beforeOperationEntry)?.Invoke(operation);
    }

    private static void RefreshOperationHooksEnabled()
    {
        bool enabled = Volatile.Read(ref _beforeOperationEntry) is not null;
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
    internal const nuint MinimumBytes = 1024;
    internal const nuint Alignment = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nuint For(nuint byteLength, nuint alignment) =>
        byteLength >= MinimumBytes && alignment < Alignment ? Alignment : alignment;
}

// An element range starts on its element's size, up to the pointer size.
internal static class NativeElementAlignment
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nuint For<T>()
        where T : unmanaged
    {
        int size = Unsafe.SizeOf<T>();
        if (size >= IntPtr.Size)
        {
            return (nuint)IntPtr.Size;
        }

        return size >= sizeof(int) ? (nuint)sizeof(int)
            : size >= sizeof(short) ? sizeof(short)
            : sizeof(byte);
    }
}

internal sealed class NativeSegment
{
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
        SafeBuffer? externalBuffer = null,
        NativeMemoryBudget? budget = null,
        long allocationOrdinal = 0,
        NativeOwnerBackingHistory? backingHistory = null)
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
                ownsNativeMemory: true, budget: budget, allocationOrdinal: allocationOrdinal,
                backingHistory: backingHistory);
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
        long allocationOrdinal = 0)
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
                allocationOrdinal: allocationOrdinal);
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
        try
        {
            FreeNow();
        }
        catch
        {
        }
    }
}
