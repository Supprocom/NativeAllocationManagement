using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Owns synchronized transferable native ranges.</summary>
public sealed class NativeConcurrentArena : IDisposable
{
    private readonly NativeOwnerKernel _kernel;

    /// <summary>Gets the stable process-local allocator identity, independent of generation.</summary>
    public long Id => _kernel.Id;

    internal NativeOwnerKernel KernelForInitialization => _kernel;

    internal NativeOwnerLifecycle CurrentLifecycle => _kernel.Lifecycle;

    internal int CurrentAllocationRecordCountForTest => _kernel.CurrentAllocationRecordCountForTest();

    internal int CurrentInitializationCountForTest =>
        _kernel.CurrentInitializationCountForTest();

    internal int CurrentGenerationActiveOperationsForTest =>
        _kernel.CurrentGenerationActiveOperationsForTest();

    internal int CurrentReferenceRootCountForTest => _kernel.CurrentReferenceRootCountForTest();

    internal int CurrentConcurrentReservationCountForTest =>
        _kernel.CurrentConcurrentReservationCountForTest();

    internal long CurrentFastLaneSlowPathCountForTest =>
        _kernel.ArenaFastSlowPathCountForTest();

    internal (
        long SlowPaths,
        long SlotCreations,
        int DictionaryRecords) CurrentTransferMetricsForTest =>
        _kernel.ArenaTransferMetricsForTest();

    internal int QuarantinedSegmentCountForTest => _kernel.QuarantinedSegmentCountForTest();

    internal int QuarantinedGenerationCountForTest => _kernel.QuarantinedGenerationCountForTest();

    internal int RetiredGenerationCountForTest => _kernel.RetiredGenerationCountForTest();

    internal int QuarantineCapacityForTest => _kernel.QuarantineCapacityForTest();

    internal (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest =>
        _kernel.CurrentBankCapacitiesForTest();

    internal (int Ordinary, int Scoped, int SegmentCount) CurrentBumpTraversalForTest => _kernel.CurrentBumpTraversalForTest();

    internal long[] CurrentSegmentOrdinalsForTest => _kernel.CurrentSegmentOrdinalsForTest();

    /// <summary>Captures actual structural counters without granting native access.</summary>
    /// <remarks>Use a quiescent maintenance boundary to reconcile concurrent fast-lane progress.</remarks>
    public NativeOwnerDiagnosticSnapshot CaptureDiagnosticSnapshot() =>
        _kernel.GetDiagnosticSnapshot();

    /// <summary>Reads the current logical and physical state of this owner.</summary>
    public NativeOwnerStatistics GetStatistics() => _kernel.GetStatistics();

    /// <summary>Creates an active arena unless the first generation is explicitly deferred.</summary>
    /// <param name="preAllocateBytes">Optional initial byte reservation.</param>
    /// <param name="returnMemoryOnDispose">The physical cleanup policy used by <see cref="Dispose"/>.</param>
    /// <param name="doNotLeaseOnDeclaration">When true, defer the first generation until <see cref="LeaseFromMemory"/>.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "RS0027", Justification = "Preserve the published optional signature; the budget-first overload has only required arguments and strictly greater arity, so it cannot capture any existing call.")]
    public NativeConcurrentArena(
        nuint preAllocateBytes = 0,
        NativeMemoryReturn returnMemoryOnDispose = NativeMemoryReturn.Reuse,
        bool doNotLeaseOnDeclaration = false)
    {
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        _kernel = NativeOwnerKernel.CreateArena(
            preAllocateBytes,
            "NativeConcurrentArena",
            returnMemoryOnDispose,
            doNotLeaseOnDeclaration);
    }

    /// <summary>Creates a synchronized arena with backing admitted by a shared ceiling.</summary>
    /// <param name="budget">The backing admission domain.</param>
    /// <param name="preAllocateBytes">The initial byte reservation.</param>
    /// <param name="returnMemoryOnDispose">The final storage cleanup policy.</param>
    /// <param name="doNotLeaseOnDeclaration">Defers the first generation when true.</param>
    public NativeConcurrentArena(
        NativeMemoryBudget budget, nuint preAllocateBytes,
        NativeMemoryReturn returnMemoryOnDispose, bool doNotLeaseOnDeclaration)
    {
        ArgumentNullException.ThrowIfNull(budget);
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        _kernel = NativeOwnerKernel.CreateArena(
            preAllocateBytes, "NativeConcurrentArena", returnMemoryOnDispose,
            doNotLeaseOnDeclaration, budget);
    }

    /// <summary>Initializes an ordinary heterogeneous range before publication.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ConcurrentArenaLease<T> Scratch<T>(
        int length,
        NativeLeaseInitializer<T> initializer)
    {
        bool containsReferences =
            RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        int elementSize = containsReferences
            ? IntPtr.Size
            : Unsafe.SizeOf<T>();
        nuint alignment = containsReferences
            ? (nuint)IntPtr.Size
            : CalculateArenaAlignment(elementSize);
        if (!containsReferences
            && _kernel.IsArenaFastThread)
        {
            NativeArenaAllocation direct =
                _kernel.LeaseArenaBumpInitialized(
                    length,
                    elementSize,
                    alignment,
                    initializer);
            return new ConcurrentArenaLease<T>(_kernel, direct);
        }

        if (!containsReferences
            && _kernel.TryLeaseArenaLaneInitialized(
                length,
                elementSize,
                alignment,
                initializer,
                out NativeArenaAllocation lane,
                out NativePoolThreadCache? laneCache))
        {
            return new ConcurrentArenaLease<T>(_kernel, lane, laneCache);
        }

        NativeRegionAllocation allocation = _kernel.LeaseBumpInitialized(
            length,
            elementSize,
            alignment,
            scoped: false,
            containsReferences,
            initializer);
        return new ConcurrentArenaLease<T>(_kernel, allocation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint CalculateArenaAlignment(int elementSize) =>
        elementSize >= IntPtr.Size
            ? (nuint)IntPtr.Size
            : elementSize >= 4
                ? 4u
                : elementSize >= 2
                    ? 2u
                    : 1u;

    internal NativeArenaTransferBatch<T> CreateTransferBatch<T>(
        int count,
        int length)
        where T : unmanaged
    {
        NativeArenaTransferBatchState state =
            _kernel.CreateArenaTransferBatch(
                count,
                length,
                NativeTypeLayout.StorageSize<T>(),
                NativeTypeLayout.Alignment<T>());
        return new NativeArenaTransferBatch<T>(state);
    }

    /// <summary>Initializes a scoped heterogeneous range before publication.</summary>
    public ConcurrentArenaLease<T> ScratchScoped<T>(
        int length,
        NativeLeaseInitializer<T> initializer)
    {
        bool containsReferences =
            RuntimeHelpers.IsReferenceOrContainsReferences<T>();
        int elementSize = containsReferences
            ? IntPtr.Size
            : Unsafe.SizeOf<T>();
        nuint alignment = containsReferences
            ? (nuint)IntPtr.Size
            : CalculateArenaAlignment(elementSize);
        if (!containsReferences
            && _kernel.IsArenaFastThread)
        {
            NativeArenaAllocation direct =
                _kernel.LeaseArenaScopedBumpInitialized(
                    length,
                    elementSize,
                    alignment,
                    initializer);
            return new ConcurrentArenaLease<T>(_kernel, direct);
        }

        NativeRegionAllocation allocation = _kernel.LeaseBumpInitialized(
            length,
            elementSize,
            alignment,
            scoped: true,
            containsReferences,
            initializer);
        return new ConcurrentArenaLease<T>(_kernel, allocation);
    }

    /// <summary>Ends the current memory generation and frees native storage immediately.</summary>
    public void ReturnMemoryToNativeMemory() => _kernel.ReturnMemoryToNativeMemory();

    /// <summary>Ends the current memory generation and detaches its storage for finalizable cleanup.</summary>
    public void ReturnMemoryToGarbageCollector() => _kernel.ReturnMemoryToGarbageCollector();

    /// <summary>Invalidates all current arena leases and reuses retained segments.</summary>
    public void ReleaseLeasesToNativeMemory() => _kernel.ReleaseLeasesToNativeMemory();

    /// <summary>Invalidates all current arena leases while entered operations drain.</summary>
    public void ReleaseLeasesToGarbageCollector() => _kernel.ReleaseLeasesToGarbageCollector();

    /// <summary>Publishes the first generation or the generation reserved by a memory return.</summary>
    public void LeaseFromMemory() => _kernel.LeaseFromMemory();

    /// <summary>Recycles the complete analyzer-proven dead scoped pending set.</summary>
    public void RecycleScoped() => _kernel.RecycleScoped();

    /// <summary>Adds one exact retained byte segment for later heterogeneous leases.</summary>
    public nuint ReserveRetainedMemory(nuint byteLength) =>
        _kernel.ReserveRetainedMemory(byteLength);

    /// <summary>Adds one aligned external buffer range for heterogeneous leases.</summary>
    public nuint ReserveExternalMemory(
        SafeBuffer buffer,
        nuint byteOffset,
        nuint byteLength) =>
        _kernel.ReserveExternalMemory(
            buffer,
            byteOffset,
            byteLength);

    /// <summary>Releases every eligible idle segment.</summary>
    public nuint TrimRetainedMemory() => _kernel.TrimRetainedMemory();

    /// <summary>Releases whole idle segments until the requested physical byte budget is met.</summary>
    public nuint TrimRetainedMemoryByBytes(nuint bytesToRelease) => _kernel.TrimRetainedMemoryByBytes(bytesToRelease);

    /// <summary>Trims by the exact physical footprint requested by a heterogeneous scratch shape.</summary>
    public nuint TrimRetainedMemoryByLeaseSize<T>(int leaseLength = 1) =>
        _kernel.TrimRetainedMemoryByLeaseSize(
            leaseLength,
            NativeTypeLayout.StorageSize<T>(),
            NativeTypeLayout.Alignment<T>());

    /// <summary>Permanently closes the arena and applies its configured memory policy.</summary>
    public void Dispose() => _kernel.Dispose();
}

/// <summary>A heterogeneous generation-bound arena handle.</summary>
/// <typeparam name="T">The value or reference type stored by the arena.</typeparam>
public readonly ref struct ConcurrentArenaLease<T>
{
    private readonly NativeOwnerKernel? _kernel;
    private readonly long _generation;
    private readonly NativeGeneration? _generationState;
    private readonly NativeAllocation? _allocationState;
    private readonly long _payload;
    private readonly int _length;
    private readonly int _capacity;
    private readonly long _scopeEpoch;
    // The scratching thread's cache, for a range from its lane: the lease is a
    // ref struct, so its operations run on that thread and skip the lookup.
    private readonly NativePoolThreadCache? _laneCache;

    internal ConcurrentArenaLease(
        NativeOwnerKernel kernel,
        NativeRegionAllocation allocation)
    {
        _kernel = kernel;
        _generation = allocation.Generation;
        _generationState = allocation.GenerationState;
        _allocationState = allocation.AllocationState;
        _payload = allocation.AllocationId;
        _length = allocation.Length;
        _capacity = allocation.Capacity;
        _scopeEpoch = long.MinValue;
    }

    // Without a lane cache, only the arena's own fast thread makes a lease this
    // way: each of NativeConcurrentArena's three calls sits behind
    // IsArenaFastThread. CanEnterLocalOperation relies on that.
    internal ConcurrentArenaLease(
        NativeOwnerKernel kernel,
        NativeArenaAllocation allocation)
    {
        _kernel = kernel;
        _generation = allocation.Generation;
        _generationState = allocation.GenerationState;
        _allocationState = null;
        _payload = allocation.Pointer.ToInt64();
        _length = allocation.Length;
        _capacity = allocation.Capacity;
        _scopeEpoch = allocation.ScopeEpoch;
    }

    internal ConcurrentArenaLease(
        NativeOwnerKernel kernel,
        NativeArenaAllocation allocation,
        NativePoolThreadCache? laneCache)
        : this(kernel, allocation) =>
        _laneCache = laneCache;

    internal bool HasLaneCacheForTest => _laneCache is not null;

    internal NativePoolThreadCache? LaneCacheForTest => _laneCache;

    internal NativeOwnerKernel KernelForComposite =>
        GetKernel("NativeLeaseOperations.Access");

    internal long GenerationForComposite => _generation;

    // A region lease carries the id it was published with, so a record that was
    // banked and rented again in this generation no longer matches. A fast
    // arena lease has no record: its materialized record is current by construction.
    internal long AllocationIdForComposite =>
        _allocationState is not null
            ? _payload
            : GetAllocationState(
                "NativeLeaseOperations.Access").Id;

    internal NativeGeneration GenerationStateForComposite =>
        GetGenerationState("NativeLeaseOperations.Access");

    internal NativeAllocation AllocationStateForComposite =>
        GetAllocationState("NativeLeaseOperations.Access");

    internal NativeOperationToken EnterForComposite(string operation) =>
        EnterCompositeOperation(operation);

    /// <summary>Gets the logical element count.</summary>
    /// <remarks>The count the lease was published with; reading it does not validate the lease.</remarks>
    public int Length
    {
        get
        {
            _ = GetKernel(nameof(Length));
            return _length;
        }
    }

    /// <summary>Gets the physical capacity represented by this handle.</summary>
    /// <remarks>The capacity the lease was published with; reading it does not validate the lease.</remarks>
    public int Capacity
    {
        get
        {
            _ = GetKernel(nameof(Capacity));
            return _capacity;
        }
    }

    /// <summary>Clears the logical range.</summary>
    public void Clear()
    {
        if (_kernel is NativeOwnerKernel kernel && TryEnterLane(kernel, out NativePoolThreadCache? cache, out int epoch))
        {
            try
            {
                new NativeLeaseView<T>(GetArenaPointer(), _length).Clear();
            }
            finally
            {
                kernel.ExitCacheCountedOperation(_generationState!, cache, epoch);
            }

            return;
        }

        NativeArenaOperationToken token = EnterOperation(nameof(Clear));
        try
        {
            token.GetView<T>().Clear();
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Copies exactly the logical range from a source span.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (_kernel is NativeOwnerKernel kernel && TryEnterLane(kernel, out NativePoolThreadCache? cache, out int epoch))
        {
            try
            {
                if (source.Length != _length)
                {
                    throw new ArgumentException(
                        "The source length must equal the arena logical length.",
                        nameof(source));
                }

                new NativeLeaseView<T>(GetArenaPointer(), _length).CopyFrom(source);
            }
            finally
            {
                kernel.ExitCacheCountedOperation(_generationState!, cache, epoch);
            }

            return;
        }

        NativeArenaOperationToken token = EnterOperation(nameof(CopyFrom));
        try
        {
            if (source.Length != _length)
            {
                throw new ArgumentException(
                    "The source length must equal the arena logical length.",
                    nameof(source));
            }

            token.GetView<T>().CopyFrom(source);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Copies the logical range into a destination span.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (_kernel is NativeOwnerKernel kernel && TryEnterLane(kernel, out NativePoolThreadCache? cache, out int epoch))
        {
            try
            {
                if (destination.Length < _length)
                {
                    throw new ArgumentException(
                        "The destination must contain at least the arena logical length.",
                        nameof(destination));
                }

                new NativeLeaseView<T>(GetArenaPointer(), _length).CopyTo(destination);
            }
            finally
            {
                kernel.ExitCacheCountedOperation(_generationState!, cache, epoch);
            }

            return;
        }

        NativeArenaOperationToken token = EnterOperation(nameof(CopyTo));
        try
        {
            if (destination.Length < _length)
            {
                throw new ArgumentException(
                    "The destination must contain at least the arena logical length.",
                    nameof(destination));
            }

            token.GetView<T>().CopyTo(destination);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Runs one synchronous bounded mutation callback.</summary>
    public void Access(NativeLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeOwnerKernel kernel = GetKernel(nameof(Access));
        if (IsArenaFast
            && CanEnterLocalOperation)
        {
            NativeArenaLocalOperationToken localToken =
                kernel.EnterArenaFastLocalOperation(
                    CreateArenaAllocation(),
                    nameof(Access));
            try
            {
                action(new NativeLeaseView<T>(
                    GetArenaPointer(),
                    _length));
            }
            finally
            {
                localToken.Dispose();
            }

            return;
        }

        if (TryEnterLane(kernel, out NativePoolThreadCache? cache, out int epoch))
        {
            try
            {
                action(new NativeLeaseView<T>(GetArenaPointer(), _length));
            }
            finally
            {
                kernel.ExitCacheCountedOperation(_generationState!, cache, epoch);
            }

            return;
        }

        NativeArenaOperationToken token = EnterOperation(nameof(Access));
        try
        {
            action(token.GetView<T>());
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Runs one synchronous bounded read callback.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Read<TResult>(NativeLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeOwnerKernel kernel = GetKernel(nameof(Read));
        if (IsArenaFast
            && CanEnterLocalOperation)
        {
            NativeArenaLocalOperationToken localToken =
                kernel.EnterArenaFastLocalOperation(
                    CreateArenaAllocation(),
                    nameof(Read));
            try
            {
                return action(new NativeLeaseView<T>(
                    GetArenaPointer(),
                    _length));
            }
            finally
            {
                localToken.Dispose();
            }
        }

        if (TryEnterLane(kernel, out NativePoolThreadCache? cache, out int epoch))
        {
            try
            {
                return action(new NativeLeaseView<T>(GetArenaPointer(), _length));
            }
            finally
            {
                kernel.ExitCacheCountedOperation(_generationState!, cache, epoch);
            }
        }

        NativeArenaOperationToken token = EnterOperation(nameof(Read));
        try
        {
            return action(token.GetView<T>());
        }
        finally
        {
            token.Dispose();
        }
    }

    private NativeOwnerKernel GetKernel(string operation) =>
        _kernel ?? throw new NativeAllocationUninitializedException(nameof(ConcurrentArenaLease<T>), operation);

    private NativeGeneration GetGenerationState(string operation) =>
        _generationState
        ?? throw new NativeAllocationUninitializedException(
            nameof(ConcurrentArenaLease<T>),
            operation);

    private NativeAllocation GetAllocationState(string operation) =>
        _allocationState
        ?? (IsArenaFast
            ? GetKernel(operation).MaterializeArenaAllocation(
                CreateArenaAllocation(),
                CalculateArenaStorageBytes(),
                operation)
            : throw new NativeAllocationUninitializedException(
                nameof(ConcurrentArenaLease<T>),
                operation));

    private NativeArenaOperationToken EnterOperation(string operation) =>
        IsArenaFast
            ? GetKernel(operation).EnterArenaFastOperation(
                CreateArenaAllocation(),
                operation)
            : new NativeArenaOperationToken(
                GetKernel(operation).EnterOperation(
                    GetGenerationState(operation),
                    GetAllocationState(operation),
                    _generation,
                    _payload,
                    operation));

    private NativeOperationToken EnterCompositeOperation(
        string operation)
    {
        NativeAllocation allocation =
            GetAllocationState(operation);
        return GetKernel(operation).EnterOperation(
            GetGenerationState(operation),
            allocation,
            _generation,
            AllocationIdForComposite,
            operation);
    }

    // A scratch range from a lane of this thread's cache counts its operations
    // there; see NativeOwnerKernel.TryEnterArenaLaneOperation.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryEnterLane(
        NativeOwnerKernel kernel,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NativePoolThreadCache? cache,
        out int epoch)
    {
        // Only a range from a lane carries a lane cache. A range the arena's own
        // fast thread scratched has none, and that thread has no lane, so the
        // lookup it took here could only miss.
        if (_laneCache is NativePoolThreadCache lane && !RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            return kernel.TryEnterArenaLaneOperation(lane, CreateArenaAllocation(), out cache, out epoch);
        }

        cache = null;
        epoch = 0;
        return false;
    }

    private bool IsArenaFast =>
        _allocationState is null
        && _generationState is not null;

    // Whether an arena-fast lease is on the arena's own fast thread, known from
    // the lease instead of a thread-static read: the lease is a ref struct, so
    // it is used on the thread that scratched it, and that thread was the fast
    // thread exactly when the range came without a lane cache (see the
    // constructor). Operation hooks need the token path, which reports entries.
    private bool CanEnterLocalOperation =>
        _laneCache is null
        && !NativeMemoryTestHooks.OperationHooksEnabled;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IntPtr GetArenaPointer() => new(_payload);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeArenaAllocation CreateArenaAllocation() =>
        new(
            GetGenerationState("NativeConcurrentArena.Scratch"),
            GetArenaPointer(),
            OriginalCursor: 0,
            _length,
            _scopeEpoch);

    private nuint CalculateArenaStorageBytes() =>
        checked(
            (nuint)(uint)_length
            * (nuint)NativeTypeLayout.StorageSize<T>());
}
