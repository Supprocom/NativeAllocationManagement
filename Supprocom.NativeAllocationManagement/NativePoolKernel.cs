using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

public sealed unsafe partial class NativePool<T> : INativeFinalizationTarget, INativeKeptKernel
    where T : unmanaged
{
    internal const int ChunkBytes = NativeBlockPoolCore.ChunkBytes;
    private const nuint ChunkMask = NativeBlockPoolCore.ChunkMask;
    private const int MaxChunkBlockBytes = NativeBlockPoolCore.MaxChunkBlockBytes;
    internal const int FirstBlockOffset = 4096;
    private const int GenRegionOffset = FirstBlockOffset >> 4;
    private const nuint SlabAlignment = 64;
    private const string OwnerKind = "NativePool";

    internal const uint LeasedBit = 0x0000_0001u;
    internal const uint StandaloneBit = 0x4000_0000u;
    internal const uint BorrowBit = 0x8000_0000u;
    internal const uint GenMask = 0x3FFF_FFFFu;
    internal const uint RetireGen = 0x3FFF_FFFEu;

    private const int GateNonActive = 1;
    private const int GateFreedChunk = 2;

    private const int PageShift = 8;
    private const uint PageMask = (1u << PageShift) - 1;
    private const int PageCount = 1024;
    private const uint NoEntry = uint.MaxValue;
    private const long ReuseLimitBytes = 1024 * 1024;

    private static class ReuseSlot
    {
        internal static readonly int Index = NativeThreadState.AllocateTypedSlot();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ChunkClassCount() =>
        Unsafe.SizeOf<T>() <= MaxChunkBlockBytes
            ? BitOperations.Log2((uint)(MaxChunkBlockBytes / Unsafe.SizeOf<T>())) + 1
            : 0;

    private readonly NativeMemoryReturn _returnMemoryOnDispose;
    private readonly uint _expectedRefHigh32;
    private NativeMemoryBudget? _budget;
    private NativeOwnerThread _owner;
    private bool _isShared;
    private NativeOwnerLifecycle _lifecycle;
    private int _fastGate;
    private int _retirementState;
    private int _liveLeaseCount;
    private int _activeBorrowCount;
    private int _initializingCount;
    private long _requestedBytes;
    private long _retainedBytes;
    private long _peakRetainedBytes;
    private long _trimmedBytes;
    private long _trimCallCount;
    private long _freshSegmentAllocationCount;
    private long _nextAllocationOrdinal;
    private bool _historyOverflowed;
    private int _retainEpoch;

    [InlineArray(15)]
    private struct PoolChunkHeads
    {
        private nint _head;
    }

    // Intrusive per-element-class free lists inline in the pool object (0..14).
    private PoolChunkHeads _heads;
    private nint _chunks;
    private int _chunkCount;
    private uint _genFloor;

    // Table-first chunk directory for safe resolution (used by NativeRef<T> and diagnostics).
    private nint* _chunkDirectory;
    private uint _entryCount;
    private uint _entryFree = NoEntry;
    private uint _epochFloor;

    // Cold standalone slots: 0-length leases, preLease/preAllocateBytes reservations,
    // tight-budget (< 64 KiB) fallbacks, and large (> 16 KiB) allocations.
    private StandaloneSlot[]? _standalone;
    private int _standaloneCount;
    private int _mruStandaloneIndex = -1;
    private Dictionary<nint, int>? _nestedBorrows;

    private NativeFinalizationGuard? _guard;

    internal struct StandaloneSlot
    {
        internal nint Pointer;
        internal nuint AllocationBytes;
        internal int ElementCapacity;
        internal uint Gen;
        internal int ExtraBorrows;
        internal long MetricsEpoch;
        internal long Ordinal;
        internal bool IsReservation;
        internal bool Retired;
    }

    private sealed class ReusablePools : INativeThreadStorage, INativeKeptBudgetStorage
    {
        internal NativePool<T>? Slot;
        internal NativeReuseStack<NativePool<T>>? More;
        internal NativePool<T>? Shared;
        internal NativePool<T>? Budgeted;

        public void ReleaseKeptFor(NativeMemoryBudget budget) => NativeKeptStorage.Release(ref Budgeted, budget);

        public void ReleaseStorageOfEndedThread()
        {
            NativePool<T>? pool = Slot;
            Slot = null;
            while (pool is not null)
            {
                pool.ReleaseKeptStorage();
                pool = More?.Pop();
            }

            NativeKeptStorage.Release(ref Budgeted, budget: null);

            NativePool<T>? shared = Shared;
            Shared = null;
            if (shared is not null
                && shared._lifecycle == NativeOwnerLifecycle.Active
                && Interlocked.CompareExchange(ref shared._retirementState, 2, 0) == 0)
            {
                shared._lifecycle = NativeOwnerLifecycle.Disposed;
                shared._fastGate |= GateNonActive;
                shared.ReleaseKeptStorage();
            }
        }
    }

    private void ReleaseKeptStorage()
    {
        if (_budget?.TraceEnabled != true)
        {
            KeepLargeStandaloneBlocks();
        }

        FreeAll();
        _guard?.Disarm();
        _guard = null;
    }

    bool INativeKeptKernel.IsKeptFor(NativeMemoryBudget? budget) => budget is null || _budget == budget;

    void INativeKeptKernel.ReleaseKept() => ReleaseKeptStorage();

    internal static void RegisterShared(NativePool<T> pool)
    {
        NativeThreadState thread = NativeThreadState.Current;
        (thread.GetTyped<ReusablePools>(ReuseSlot.Index) ?? CreateReusablePools(thread)).Shared = pool;
    }

    private NativePool(
        int preLease,
        nuint preAllocateBytes,
        NativeMemoryReturn returnMemoryOnDispose,
        NativeMemoryBudget? budget,
        bool requireBudget)
    {
        if (requireBudget)
        {
            ArgumentNullException.ThrowIfNull(budget);
        }

        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));
        NativeThreadState thread = NativeThreadState.Current;
        Id = NativeOwnerIdentity.Next(thread);
        _expectedRefHigh32 = NativeHandleBits.OwnerId30(Id);
        ArgumentOutOfRangeException.ThrowIfNegative(preLease);
        _returnMemoryOnDispose = returnMemoryOnDispose;
        if (budget is not null)
        {
            _budget = budget;
        }

        _owner = new NativeOwnerThread(thread);
        _lifecycle = NativeOwnerLifecycle.Active;
        if (returnMemoryOnDispose == NativeMemoryReturn.Reuse
            && preLease == 0
            && preAllocateBytes == 0
            && (budget is null
                ? TryAdoptRetainedStorage(thread)
                : TryAdoptKeptBudgetedStorage(thread, budget)))
        {
            return;
        }

        _guard = NativeFinalizationGuard.Rent(thread, this);

        try
        {
            if (preLease != 0)
            {
                nuint bytes = CalculateByteLength(preLease);
                _ = AddStandaloneBlock(preLease, bytes, "typed reservation", allowBudgetFallback: false, minCapacity: preLease, minBytes: bytes, isReservation: true);
            }

            if (preAllocateBytes != 0)
            {
                nuint elementSize = (nuint)Unsafe.SizeOf<T>();
                nuint elements = preAllocateBytes / elementSize;
                int capacity = elements > int.MaxValue ? int.MaxValue : (int)elements;
                _ = AddStandaloneBlock(capacity, preAllocateBytes, "raw reservation", allowBudgetFallback: false, minCapacity: capacity, minBytes: preAllocateBytes, isReservation: true);
            }
        }
        catch
        {
            FreeAll();
            throw;
        }
    }

    internal int CurrentGenerationActiveOperationsForTest => _activeBorrowCount;

    internal int CurrentInitializationCountForTest => _initializingCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ElementClass(int length) =>
        32 - BitOperations.LeadingZeroCount((uint)(length - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ByteShiftForClass(int elementClass)
    {
        int bytes = Unsafe.SizeOf<T>() << elementClass;
        return 32 - BitOperations.LeadingZeroCount(((uint)bytes - 1) | 63u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref nint Head(int elementClass) =>
        ref Unsafe.Add(ref Unsafe.As<PoolChunkHeads, nint>(ref _heads), elementClass);

    // Every block in [h + 4096, h + 65536) is >= 64-byte aligned, so ((p & 0xFFFF) >> 4)
    // maps each block directly to its own 4-byte uint generation word in [h + 256, h + 4096)
    // with zero loads of h->FirstOffset or h->Shift.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint* ChunkGenSlot(nint p) =>
        (uint*)((p & ~(nint)ChunkMask) + ((p & (nint)ChunkMask) >> 4));

    /// <summary>Initializes and publishes one pooled slab lease.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Pooled<T> Rent(
        int length,
        NativeLeaseInitializer<T> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ValidateOwner(nameof(Rent));
        return RentInitializedCore(length, initializer);
    }

    /// <summary>Fills and publishes one pooled slab without an initializer callback.</summary>
    /// <param name="length">The complete initialized element count.</param>
    /// <param name="value">The value written to every element before publication.</param>
    /// <returns>The owning token-bound slab capability.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Pooled<T> Rent(int length, T value)
    {
        ValidateOwner(nameof(Rent));
        return RentTrusted(length, value);
    }

    /// <summary>Rents one slab without writing its elements.</summary>
    /// <param name="length">The element count.</param>
    /// <returns>The owning token-bound slab capability.</returns>
    /// <remarks>
    /// The contents are unspecified: they may hold values an earlier lease in this process wrote. Write every element before reading it, or use
    /// <see cref="Rent(int, T)"/> for a filled range. This skips the fill for callers that overwrite the range anyway.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Pooled<T> RentUninitialized(int length)
    {
        ValidateOwner(nameof(RentUninitialized));
        return RentUninitializedTrusted(length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Pooled<T> RentTrusted(int length, T value)
    {
        int ec = ElementClass(length);
        if ((uint)ec < (uint)ChunkClassCount())
        {
            ref nint head = ref Head(ec);
            nint p = head;
            if (p != 0)
            {
                head = *(nint*)p;
                uint* g = ChunkGenSlot(p);
                uint gen = *g | LeasedBit;
                *g = gen;
                _liveLeaseCount++;
                _requestedBytes += (long)(uint)length * Unsafe.SizeOf<T>();
                new Span<T>((void*)p, length).Fill(value);
                return new Pooled<T>(this, p, gen, length);
            }
        }

        return RentFilledStandaloneOrSlow(length, ec, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Pooled<T> RentUninitializedTrusted(int length)
    {
        int ec = ElementClass(length);
        if ((uint)ec < (uint)ChunkClassCount())
        {
            ref nint head = ref Head(ec);
            nint p = head;
            if (p != 0)
            {
                head = *(nint*)p;
                uint* g = ChunkGenSlot(p);
                uint gen = *g | LeasedBit;
                *g = gen;
                _liveLeaseCount++;
                _requestedBytes += (long)(uint)length * Unsafe.SizeOf<T>();
                return new Pooled<T>(this, p, gen, length);
            }
        }

        return RentStandaloneOrSlow(length, ec);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Pooled<T> RentFilledStandaloneOrSlow(int length, int ec, T value)
    {
        if (_fastGate == 0 && length > 0)
        {
            int idx = _mruStandaloneIndex;
            StandaloneSlot[]? table = _standalone;
            if (table is not null && (uint)idx < (uint)_standaloneCount)
            {
                ref StandaloneSlot slot = ref table[idx];
                int ceiling = (uint)ec < 31 ? (1 << ec) : int.MaxValue;
                if (!slot.Retired
                    && slot.AllocationBytes != 0
                    && (slot.Gen & (LeasedBit | BorrowBit)) == 0
                    && slot.ElementCapacity >= length
                    && (slot.IsReservation || slot.ElementCapacity <= ceiling))
                {
                    uint gen = (slot.Gen | LeasedBit) | StandaloneBit;
                    slot.Gen = gen;
                    _liveLeaseCount++;
                    _requestedBytes += (long)(uint)length * Unsafe.SizeOf<T>();
                    new Span<T>((void*)slot.Pointer, length).Fill(value);
                    return new Pooled<T>(this, slot.Pointer, gen, length);
                }
            }
        }

        return RentFilledSlow(length, value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Pooled<T> RentStandaloneOrSlow(int length, int ec)
    {
        if (_fastGate == 0 && length > 0)
        {
            int idx = _mruStandaloneIndex;
            StandaloneSlot[]? table = _standalone;
            if (table is not null && (uint)idx < (uint)_standaloneCount)
            {
                ref StandaloneSlot slot = ref table[idx];
                int ceiling = (uint)ec < 31 ? (1 << ec) : int.MaxValue;
                if (!slot.Retired
                    && slot.AllocationBytes != 0
                    && (slot.Gen & (LeasedBit | BorrowBit)) == 0
                    && slot.ElementCapacity >= length
                    && (slot.IsReservation || slot.ElementCapacity <= ceiling))
                {
                    uint gen = (slot.Gen | LeasedBit) | StandaloneBit;
                    slot.Gen = gen;
                    _liveLeaseCount++;
                    _requestedBytes += (long)(uint)length * Unsafe.SizeOf<T>();
                    return new Pooled<T>(this, slot.Pointer, gen, length);
                }
            }
        }

        return RentUninitializedSlow(length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Pooled<T> RentFilledSlow(int length, T value)
    {
        Pooled<T> lease = RentUninitializedSlow(length);
        if (length != 0)
        {
            lease.AsSpan().Fill(value);
        }

        return lease;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Pooled<T> RentUninitializedSlow(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            int zeroIndex = TakeOrAddZeroLengthSlot();
            ref StandaloneSlot zeroSlot = ref _standalone![zeroIndex];
            uint zeroGen = (zeroSlot.Gen | LeasedBit) | StandaloneBit;
            zeroSlot.Gen = zeroGen;
            _liveLeaseCount++;
            return new Pooled<T>(this, ZeroSlotPointer(zeroIndex), zeroGen, 0);
        }

        int standaloneIndex = TryTakeFreeStandalone(length);
        if (standaloneIndex >= 0)
        {
            _mruStandaloneIndex = standaloneIndex;
            ref StandaloneSlot slot = ref _standalone![standaloneIndex];
            uint gen = (slot.Gen | LeasedBit) | StandaloneBit;
            slot.Gen = gen;
            _liveLeaseCount++;
            _requestedBytes += (long)CalculateByteLength(length);
            return new Pooled<T>(this, slot.Pointer, gen, length);
        }

        int ec = ElementClass(length);
        nuint preReservedBytes = 0;
        if ((uint)ec < (uint)ChunkClassCount() && TryAllocateChunk(ec, length, "rent growth", out nint chunkBlock, out preReservedBytes))
        {
            uint* g = ChunkGenSlot(chunkBlock);
            uint gen = *g | LeasedBit;
            *g = gen;
            _liveLeaseCount++;
            _requestedBytes += (long)(uint)length * Unsafe.SizeOf<T>();
            return new Pooled<T>(this, chunkBlock, gen, length);
        }

        int roundedCapacity = RoundCapacity(length);
        nuint preferredBytes = CalculateByteLength(roundedCapacity);
        nuint minBytes = CalculateByteLength(length);
        int addedIndex = AddStandaloneBlock(roundedCapacity, preferredBytes, "rent growth", allowBudgetFallback: true, minCapacity: length, minBytes: minBytes, preReservedBackingBytes: preReservedBytes);
        _mruStandaloneIndex = addedIndex;
        ref StandaloneSlot added = ref _standalone![addedIndex];
        uint addedGen = (added.Gen | LeasedBit) | StandaloneBit;
        added.Gen = addedGen;
        _liveLeaseCount++;
        _requestedBytes += (long)minBytes;
        return new Pooled<T>(this, added.Pointer, addedGen, length);
    }

    private Pooled<T> RentInitializedCore(int length, NativeLeaseInitializer<T> initializer)
    {
        if (length == 0)
        {
            int zeroIndex = TakeOrAddZeroLengthSlot();
            _liveLeaseCount++;
            _initializingCount++;
            _activeBorrowCount++;
            _standalone![zeroIndex].Gen |= BorrowBit;
            int zeroInitialized = 0;
            try
            {
                NativeLeaseWriter<T> writer = new(0, 0, ref zeroInitialized);
                initializer(writer);
                _initializingCount--;
                _activeBorrowCount--;
                ref StandaloneSlot zeroSlot = ref _standalone![zeroIndex];
                uint zeroGen = ((zeroSlot.Gen & ~BorrowBit) | LeasedBit) | StandaloneBit;
                zeroSlot.Gen = zeroGen;
                return new Pooled<T>(this, ZeroSlotPointer(zeroIndex), zeroGen, 0);
            }
            catch
            {
                _initializingCount--;
                _activeBorrowCount--;
                _liveLeaseCount--;
                _standalone![zeroIndex].Gen &= ~BorrowBit;
                throw;
            }
        }

        int ec = ElementClass(length);
        nint chunkPtr = 0;
        if ((uint)ec < (uint)ChunkClassCount())
        {
            ref nint head = ref Head(ec);
            if (head != 0)
            {
                chunkPtr = head;
                head = *(nint*)chunkPtr;
            }
        }

        int standaloneIndex = -1;
        if (chunkPtr == 0)
        {
            standaloneIndex = TryTakeFreeStandalone(length);
            if (standaloneIndex < 0)
            {
                nuint preReservedBytes = 0;
                if ((uint)ec < (uint)ChunkClassCount() && TryAllocateChunk(ec, length, "rent growth", out chunkPtr, out preReservedBytes))
                {
                    // chunkPtr was popped as the first block of the new chunk.
                }
                else
                {
                    int roundedCapacity = RoundCapacity(length);
                    nuint preferredBytes = CalculateByteLength(roundedCapacity);
                    nuint minBytes = CalculateByteLength(length);
                    standaloneIndex = AddStandaloneBlock(roundedCapacity, preferredBytes, "rent growth", allowBudgetFallback: true, minCapacity: length, minBytes: minBytes, preReservedBackingBytes: preReservedBytes);
                }
            }
        }

        if (chunkPtr != 0)
        {
            uint* g = ChunkGenSlot(chunkPtr);
            *g |= BorrowBit;
            _liveLeaseCount++;
            _initializingCount++;
            _activeBorrowCount++;
            int initializedLength = 0;
            try
            {
                NativeLeaseWriter<T> writer = new(chunkPtr, length, ref initializedLength);
                initializer(writer);
                if (initializedLength != length)
                {
                    ThrowIncompleteInitialization(initializedLength, length);
                }

                _initializingCount--;
                _activeBorrowCount--;
                uint gen = (*g & ~BorrowBit) | LeasedBit;
                *g = gen;
                _requestedBytes += (long)CalculateByteLength(length);
                return new Pooled<T>(this, chunkPtr, gen, length);
            }
            catch
            {
                _initializingCount--;
                _activeBorrowCount--;
                _liveLeaseCount--;
                *g &= ~BorrowBit;
                ref nint head = ref Head(ec);
                *(nint*)chunkPtr = head;
                head = chunkPtr;
                throw;
            }
        }
        else
        {
            nint ptr = _standalone![standaloneIndex].Pointer;
            _standalone[standaloneIndex].Gen |= BorrowBit;
            _liveLeaseCount++;
            _initializingCount++;
            _activeBorrowCount++;
            int initializedLength = 0;
            try
            {
                NativeLeaseWriter<T> writer = new(ptr, length, ref initializedLength);
                initializer(writer);
                if (initializedLength != length)
                {
                    ThrowIncompleteInitialization(initializedLength, length);
                }

                _initializingCount--;
                _activeBorrowCount--;
                ref StandaloneSlot slot = ref _standalone![standaloneIndex];
                uint gen = ((slot.Gen & ~BorrowBit) | LeasedBit) | StandaloneBit;
                slot.Gen = gen;
                _requestedBytes += (long)CalculateByteLength(length);
                return new Pooled<T>(this, ptr, gen, length);
            }
            catch
            {
                _initializingCount--;
                _activeBorrowCount--;
                _liveLeaseCount--;
                _standalone![standaloneIndex].Gen &= ~BorrowBit;
                throw;
            }
        }
    }

    /// <summary>Fills a temporary rental, processes it, and returns it before this call completes.</summary>
    /// <param name="length">The complete initialized element count exposed to the processor.</param>
    /// <param name="value">The value written to every element before processing.</param>
    /// <param name="state">Explicit state passed to the synchronous processor.</param>
    /// <param name="processor">The bounded operation; its span cannot escape the callback.</param>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <returns>The processor result after the temporary slab has been returned.</returns>
    /// <remarks>Processor failure also returns the slab. Other rentals may be nested inside the callback.</remarks>
    public TResult Process<TState, TResult>(
        int length,
        T value,
        TState state,
        NativeSpanStateProcessor<T, TState, TResult> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ValidateOwner(nameof(Process));
        EnterPrivateProcess(length, value, out nint chunkPtr, out int ec, out int standaloneIndex, out nint payloadPtr);
        try
        {
            return processor(new Span<T>((void*)payloadPtr, length), state);
        }
        finally
        {
            ExitPrivateProcess(length, chunkPtr, ec, standaloneIndex);
        }
    }

    /// <summary>Fills a temporary rental, runs a compile-time processor, and returns it before this call completes.</summary>
    /// <param name="length">The complete initialized element count exposed to the processor.</param>
    /// <param name="value">The value written to every element before processing.</param>
    /// <param name="state">Explicit state passed to the processor.</param>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    /// <returns>The processor result after the temporary slab has been returned.</returns>
    /// <remarks>Processor failure also returns the slab. Other rentals may be nested inside the processor.</remarks>
    public TResult Process<TState, TResult, TProcessor>(
        int length,
        T value,
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ValidateOwner(nameof(Process));
        EnterPrivateProcess(length, value, out nint chunkPtr, out int ec, out int standaloneIndex, out nint payloadPtr);
        try
        {
            return TProcessor.Invoke(new Span<T>((void*)payloadPtr, length), in state);
        }
        finally
        {
            ExitPrivateProcess(length, chunkPtr, ec, standaloneIndex);
        }
    }

    private void EnterPrivateProcess(
        int length,
        T value,
        out nint chunkPtr,
        out int ec,
        out int standaloneIndex,
        out nint payloadPtr)
    {
        chunkPtr = 0;
        standaloneIndex = -1;
        ec = ElementClass(length);
        if (length == 0)
        {
            standaloneIndex = TakeOrAddZeroLengthSlot();
            _standalone![standaloneIndex].Gen |= BorrowBit;
            payloadPtr = 0;
            _liveLeaseCount++;
            _activeBorrowCount++;
            return;
        }

        if ((uint)ec < (uint)ChunkClassCount())
        {
            ref nint head = ref Head(ec);
            if (head != 0)
            {
                chunkPtr = head;
                head = *(nint*)chunkPtr;
            }
        }

        if (chunkPtr == 0)
        {
            standaloneIndex = TryTakeFreeStandalone(length);
            if (standaloneIndex < 0)
            {
                nuint preReservedBytes = 0;
                if ((uint)ec < (uint)ChunkClassCount() && TryAllocateChunk(ec, length, "rent growth", out chunkPtr, out preReservedBytes))
                {
                }
                else
                {
                    int roundedCapacity = RoundCapacity(length);
                    nuint preferredBytes = CalculateByteLength(roundedCapacity);
                    nuint minBytes = CalculateByteLength(length);
                    standaloneIndex = AddStandaloneBlock(roundedCapacity, preferredBytes, "rent growth", allowBudgetFallback: true, minCapacity: length, minBytes: minBytes, preReservedBackingBytes: preReservedBytes);
                }
            }
        }

        if (chunkPtr != 0)
        {
            *ChunkGenSlot(chunkPtr) |= BorrowBit;
            payloadPtr = chunkPtr;
        }
        else
        {
            _standalone![standaloneIndex].Gen |= BorrowBit;
            payloadPtr = _standalone[standaloneIndex].Pointer;
        }

        new Span<T>((void*)payloadPtr, length).Fill(value);
        _liveLeaseCount++;
        _activeBorrowCount++;
        _requestedBytes += (long)CalculateByteLength(length);
    }

    private void ExitPrivateProcess(int length, nint chunkPtr, int ec, int standaloneIndex)
    {
        _liveLeaseCount--;
        _activeBorrowCount--;
        if (length != 0)
        {
            _requestedBytes -= (long)CalculateByteLength(length);
        }

        if (chunkPtr != 0)
        {
            *ChunkGenSlot(chunkPtr) &= ~BorrowBit;
            ref nint head = ref Head(ec);
            *(nint*)chunkPtr = head;
            head = chunkPtr;
        }
        else if (standaloneIndex >= 0 && _standalone is not null)
        {
            _standalone[standaloneIndex].Gen &= ~BorrowBit;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Return(nint pointer, uint gen, int length)
    {
        if (((uint)_fastGate | (gen & StandaloneBit)) == 0)
        {
            uint* g = ChunkGenSlot(pointer);
            uint cur = *g;
            if (((cur ^ gen) != 0) | (cur >= RetireGen - 1))
            {
                ReturnChunkRare(pointer, gen, length, (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask), g);
                return;
            }

            *g = cur + 1;
            _liveLeaseCount--;
            _requestedBytes -= (long)(uint)length * Unsafe.SizeOf<T>();
            ref nint head = ref Head(ElementClass(length));
            *(nint*)pointer = head;
            head = pointer;
            return;
        }

        ReturnStandaloneOrSlow(pointer, gen, length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnStandaloneOrSlow(nint pointer, uint gen, int length)
    {
        if (_fastGate == 0 && length > 0)
        {
            int idx = _mruStandaloneIndex;
            StandaloneSlot[]? table = _standalone;
            if (table is not null && (uint)idx < (uint)_standaloneCount)
            {
                ref StandaloneSlot slot = ref table[idx];
                uint rawGen = gen & GenMask;
                if (!slot.Retired && slot.Pointer == pointer && slot.Gen == gen && rawGen < RetireGen - 1)
                {
                    slot.Gen = gen + 1;
                    _liveLeaseCount--;
                    _requestedBytes -= (long)(uint)length * Unsafe.SizeOf<T>();
                    return;
                }
            }
        }

        ReturnSlow(pointer, gen, length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnChunkRare(nint pointer, uint gen, int length, NativeBlockChunkHeader* h, uint* g)
    {
        uint cur = *g;
        if (cur != gen)
        {
            if ((cur & ~BorrowBit) == gen && (cur & BorrowBit) != 0)
            {
                ThrowActiveBorrow();
            }

            ThrowStaleGen(gen, cur, nameof(Pooled<T>.Dispose));
        }

        *g = cur + 1;
        _liveLeaseCount--;
        _requestedBytes -= (long)(uint)length * Unsafe.SizeOf<T>();
        if (cur >= RetireGen - 1)
        {
            if (++h->Retired == h->BlockCount)
            {
                FreeChunk(h);
            }

            return;
        }

        ref nint head = ref Head(h->Class);
        *(nint*)pointer = head;
        head = pointer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnSlow(nint pointer, uint gen, int length)
    {
        ValidateLeaseOwner(nameof(Pooled<T>.Dispose));
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask);
            if (!TryGetLiveChunkGenSlot(h, pointer, out uint* g))
            {
                ThrowStaleGen(gen, 0, nameof(Pooled<T>.Dispose));
            }

            ReturnChunkRare(pointer, gen, length, h, g);
            return;
        }

        int index = FindStandaloneSlot(pointer, length);
        if (index < 0)
        {
            ThrowStaleGen(gen, 0, nameof(Pooled<T>.Dispose));
        }

        ref StandaloneSlot slot = ref _standalone![index];
        uint cur = slot.Gen;
        if (cur != gen)
        {
            if ((cur & ~BorrowBit) == gen && (cur & BorrowBit) != 0)
            {
                ThrowActiveBorrow();
            }

            ThrowStaleGen(gen, cur, nameof(Pooled<T>.Dispose));
        }

        uint rawGen = cur & GenMask;
        slot.Gen = ((rawGen + 1) & GenMask) | StandaloneBit;
        _liveLeaseCount--;
        if (length != 0)
        {
            _requestedBytes -= (long)CalculateByteLength(length);
        }

        if (rawGen >= RetireGen - 1)
        {
            slot.Retired = true;
            FreeStandaloneSlot(ref slot);
        }
        else if (length > 0)
        {
            _mruStandaloneIndex = index;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryValidateObjectViewFast(nint pointer, uint gen) =>
        (((uint)_fastGate | (gen & StandaloneBit)) == 0)
        && ((*ChunkGenSlot(pointer) & ~BorrowBit) == gen);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateLease(nint pointer, uint gen, string operation)
    {
        if (((uint)_fastGate | (gen & StandaloneBit)) == 0 && (*ChunkGenSlot(pointer) & ~BorrowBit) == gen)
        {
            GC.KeepAlive(this);
            return;
        }

        if (_fastGate == 0 && (gen & StandaloneBit) != 0)
        {
            int idx = _mruStandaloneIndex;
            StandaloneSlot[]? table = _standalone;
            if (table is not null
                && (uint)idx < (uint)_standaloneCount
                && !table[idx].Retired
                && table[idx].Pointer == pointer
                && (table[idx].Gen & ~BorrowBit) == gen)
            {
                GC.KeepAlive(this);
                return;
            }
        }

        ValidateLeaseSlow(pointer, gen, operation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ValidateLeaseSlow(nint pointer, uint gen, string operation)
    {
        ValidateLeaseOwner(operation);
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask);
            if (!TryGetLiveChunkGenSlot(h, pointer, out uint* g))
            {
                ThrowStaleGen(gen, 0, operation);
            }

            uint cur = *g;
            if ((cur & ~BorrowBit) != gen)
            {
                ThrowStaleGen(gen, cur, operation);
            }

            GC.KeepAlive(this);
            return;
        }

        int index = FindStandaloneSlotByPointer(pointer);
        if (index < 0)
        {
            ThrowStaleGen(gen, 0, operation);
        }

        uint sCur = _standalone![index].Gen;
        if ((sCur & ~BorrowBit) != gen)
        {
            ThrowStaleGen(gen, sCur, operation);
        }

        GC.KeepAlive(this);
    }

    internal int GetLeaseCapacity(nint pointer, uint gen)
    {
        ValidateLease(pointer, gen, nameof(Pooled<T>.Capacity));
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask);
            return 1 << h->Class;
        }

        int index = FindStandaloneSlotByPointer(pointer);
        return _standalone![index].ElementCapacity;
    }

    internal nint EnterBorrow(nint pointer, uint gen, string operation)
    {
        ValidateLeaseOwner(operation);
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask);
            uint* g;
            if (_fastGate != 0)
            {
                if (!TryGetLiveChunkGenSlot(h, pointer, out g))
                {
                    ThrowStaleGen(gen, 0, operation);
                }
            }
            else
            {
                g = ChunkGenSlot(pointer);
            }

            uint cur = *g;
            if ((cur & ~BorrowBit) != gen)
            {
                ThrowStaleGen(gen, cur, operation);
            }

            if ((cur & BorrowBit) == 0)
            {
                *g = cur | BorrowBit;
            }
            else
            {
                IncrementNestedBorrow(pointer);
            }

            _activeBorrowCount++;
            return pointer;
        }

        int index = FindStandaloneSlotByPointer(pointer);
        if (index < 0)
        {
            ThrowStaleGen(gen, 0, operation);
        }

        ref StandaloneSlot slot = ref _standalone![index];
        uint sCur = slot.Gen;
        if ((sCur & ~BorrowBit) != gen)
        {
            ThrowStaleGen(gen, sCur, operation);
        }

        if ((sCur & BorrowBit) == 0)
        {
            slot.Gen = sCur | BorrowBit;
        }
        else
        {
            slot.ExtraBorrows++;
        }

        _activeBorrowCount++;
        return slot.Pointer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitBorrow(nint pointer, uint gen)
    {
        _activeBorrowCount--;
        if ((gen & StandaloneBit) == 0)
        {
            if (_nestedBorrows is not null && DecrementNestedBorrow(pointer))
            {
                GC.KeepAlive(this);
                return;
            }

            *ChunkGenSlot(pointer) &= ~BorrowBit;
            GC.KeepAlive(this);
            return;
        }

        ExitStandaloneBorrow(pointer);
        GC.KeepAlive(this);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExitStandaloneBorrow(nint pointer)
    {
        int index = FindStandaloneSlotByPointer(pointer);
        if (index >= 0)
        {
            ref StandaloneSlot slot = ref _standalone![index];
            if (slot.ExtraBorrows > 0)
            {
                slot.ExtraBorrows--;
            }
            else
            {
                slot.Gen &= ~BorrowBit;
            }
        }
    }

    internal uint Move(nint pointer, uint gen, int length)
    {
        ValidateLeaseOwner(nameof(Pooled<T>.Move));
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(pointer & ~(nint)ChunkMask);
            uint* g;
            if (_fastGate != 0)
            {
                if (!TryGetLiveChunkGenSlot(h, pointer, out g))
                {
                    ThrowStaleGen(gen, 0, nameof(Pooled<T>.Move));
                }
            }
            else
            {
                g = ChunkGenSlot(pointer);
            }

            uint cur = *g;
            if (cur != gen)
            {
                if ((cur & ~BorrowBit) == gen && (cur & BorrowBit) != 0)
                {
                    ThrowActiveMove();
                }

                ThrowStaleGen(gen, cur, nameof(Pooled<T>.Move));
            }

            if (cur >= RetireGen - 1)
            {
                ThrowLeaseTokenExhausted();
            }

            uint nextGen = cur + 2;
            *g = nextGen;
            if (_budget is { TraceEnabled: true } budget)
            {
                budget.RecordOwnershipTransition(NativeMemoryTraceKind.Moved, Id, ((nextGen & GenMask) + 1) >> 1, ChunkBytes, h->Ordinal);
            }

            return nextGen;
        }

        int index = FindStandaloneSlot(pointer, length);
        if (index < 0)
        {
            ThrowStaleGen(gen, 0, nameof(Pooled<T>.Move));
        }

        ref StandaloneSlot slot = ref _standalone![index];
        uint sCur = slot.Gen;
        if (sCur != gen)
        {
            if ((sCur & ~BorrowBit) == gen && (sCur & BorrowBit) != 0)
            {
                ThrowActiveMove();
            }

            ThrowStaleGen(gen, sCur, nameof(Pooled<T>.Move));
        }

        uint raw = sCur & GenMask;
        if (raw >= RetireGen - 1)
        {
            ThrowLeaseTokenExhausted();
        }

        uint next = (raw + 2) | StandaloneBit;
        slot.Gen = next;
        if (_budget is { TraceEnabled: true } standaloneBudget)
        {
            standaloneBudget.RecordOwnershipTransition(NativeMemoryTraceKind.Moved, Id, ((next & GenMask) + 1) >> 1, slot.AllocationBytes, slot.Ordinal);
        }

        return next;
    }

    internal void Clear(nint pointer, uint gen, int length)
    {
        ValidateLease(pointer, gen, nameof(Pooled<T>.Clear));
        if (length != 0)
        {
            NativeMemoryAccounting.ClearStorage(new Span<T>((void*)pointer, length));
        }

        GC.KeepAlive(this);
    }

    internal void CopyFrom(nint pointer, uint gen, scoped ReadOnlySpan<T> source)
    {
        ValidateLease(pointer, gen, nameof(Pooled<T>.CopyFrom));
        if (!source.IsEmpty)
        {
            NativeMemoryAccounting.CopyRange(source, new Span<T>((void*)pointer, source.Length));
        }

        GC.KeepAlive(this);
    }

    internal void CopyTo(nint pointer, uint gen, int length, scoped Span<T> destination)
    {
        ValidateLease(pointer, gen, nameof(Pooled<T>.CopyTo));
        if (length != 0)
        {
            NativeMemoryAccounting.CopyRange(new ReadOnlySpan<T>((void*)pointer, length), destination);
        }

        GC.KeepAlive(this);
    }

    private bool TryAllocateChunk(int ec, int minElements, string operation, out nint firstBlock, out nuint preReservedMinBytes)
    {
        firstBlock = 0;
        preReservedMinBytes = 0;
        long ordinal = checked(_nextAllocationOrdinal + 1);
        if (_budget is not null)
        {
            nuint minBytes = NativeAlignedAllocation.GetBackingByteLength(CalculateByteLength(minElements));
            if (ChunkBytes < minBytes)
            {
                return false;
            }

            nuint preferredFallback = NativeAlignedAllocation.GetBackingByteLength(CalculateByteLength(RoundCapacity(minElements)));
            if (preferredFallback > ChunkBytes)
            {
                preferredFallback = minBytes;
            }

            if (!_budget.TryReservePreferred(ChunkBytes, minBytes, out nuint reserved, out long availableBytes, Id, fallbackByteLength: preferredFallback))
            {
                throw new NativeMemoryBudgetExceededException(_budget.Id, _budget.CapacityBytes, minBytes, availableBytes);
            }

            if (reserved != ChunkBytes)
            {
                // Fewer than 64 KiB remain in the budget; hand the already-admitted reservation directly to standalone fallback.
                preReservedMinBytes = reserved;
                return false;
            }
        }

        int shift = ByteShiftForClass(ec);
        int stride = 1 << shift;
        int n = (ChunkBytes - FirstBlockOffset) >> shift;

        void* mem = null;
        long metricsEpoch = 0;
        bool recorded = false;
        bool acquired = false;
        try
        {
            long prospectiveBytes = checked(_retainedBytes + ChunkBytes);
            if (NativeMemoryTestHooks.ConsumeForcedFailure())
            {
                throw CreateAllocationFailure(ChunkBytes, operation);
            }

            mem = NativeMemory.AlignedAlloc(ChunkBytes, ChunkBytes);
            if (mem == null)
            {
                throw CreateAllocationFailure(ChunkBytes, operation);
            }

            _nextAllocationOrdinal = ordinal;
            _peakRetainedBytes = Math.Max(_peakRetainedBytes, prospectiveBytes);
            metricsEpoch = NativeMemoryAccounting.RecordAllocation(ChunkBytes, zeroed: false);
            recorded = true;

            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)mem;
            h->Class = ec;
            h->Shift = shift;
            h->FirstOffset = FirstBlockOffset;
            h->Live = 0;
            h->BlockCount = n;
            h->Retired = 0;
            h->Prev = 0;
            h->Next = _chunks;
            if (_chunks != 0)
            {
                ((NativeBlockChunkHeader*)_chunks)->Prev = (nint)h;
            }

            h->Epoch = metricsEpoch;
            h->ChunkId = NoEntry;
            h->TableEpoch = 0;
            h->Ordinal = ordinal;

            uint initialGen = _genFloor & ~LeasedBit;
            NativeMemory.Clear((byte*)mem + GenRegionOffset, FirstBlockOffset - GenRegionOffset);
            if (initialGen != 0)
            {
                for (int i = 0; i < n; i++)
                {
                    *ChunkGenSlot((nint)mem + FirstBlockOffset + (i << shift)) = initialGen;
                }
            }

            _chunks = (nint)h;
            _chunkCount++;
            _retainedBytes = prospectiveBytes;
            IncrementHistory(ref _freshSegmentAllocationCount);
            _budget?.Commit(ChunkBytes, Id, allocationOrdinal: ordinal);
            acquired = true;

            byte* blocks = (byte*)mem + FirstBlockOffset;
            if (n > 1)
            {
                for (int i = 1; i < n - 1; i++)
                {
                    *(nint*)(blocks + i * stride) = (nint)(blocks + (i + 1) * stride);
                }

                *(nint*)(blocks + (n - 1) * stride) = Head(ec);
                Head(ec) = (nint)(blocks + stride);
            }

            firstBlock = (nint)blocks;
            return true;
        }
        catch (OutOfMemoryException exception)
        {
            throw new NativeAllocationFailedException(ChunkBytes, OwnerKind, 0, operation, _lifecycle, exception);
        }
        finally
        {
            if (!acquired)
            {
                if (mem != null)
                {
                    NativeMemory.AlignedFree(mem);
                    if (recorded)
                    {
                        NativeMemoryAccounting.RecordFree(ChunkBytes, detached: false, metricsEpoch);
                    }
                }

                _budget?.Cancel(ChunkBytes, Id);
            }
        }
    }

    private int AddStandaloneBlock(
        int preferredCapacity,
        nuint preferredBytes,
        string operation,
        bool allowBudgetFallback,
        int minCapacity,
        nuint minBytes,
        bool isReservation = false,
        nuint preReservedBackingBytes = 0)
    {
        nuint backingBytes;
        nuint allocationBytes;
        int capacity;

        if (preReservedBackingBytes != 0)
        {
            nuint preferredBacking = NativeAlignedAllocation.GetBackingByteLength(preferredBytes);
            backingBytes = preReservedBackingBytes;
            if (preReservedBackingBytes >= preferredBacking)
            {
                allocationBytes = preferredBytes;
                capacity = preferredCapacity;
            }
            else
            {
                allocationBytes = minBytes;
                capacity = minCapacity;
            }
        }
        else
        {
            backingBytes = NativeAlignedAllocation.GetBackingByteLength(preferredBytes);
            allocationBytes = preferredBytes;
            capacity = preferredCapacity;

            if (_budget is not null)
            {
                if (allowBudgetFallback && preferredBytes != minBytes)
                {
                    nuint minBacking = NativeAlignedAllocation.GetBackingByteLength(minBytes);
                    if (!_budget.TryReservePreferred(backingBytes, minBacking, out nuint reserved, out long available, Id))
                    {
                        throw new NativeMemoryBudgetExceededException(_budget.Id, _budget.CapacityBytes, minBacking, available);
                    }

                    if (reserved != backingBytes)
                    {
                        backingBytes = reserved;
                        allocationBytes = minBytes;
                        capacity = minCapacity;
                    }
                }
                else
                {
                    _budget.Reserve(backingBytes, Id);
                }
            }
        }

        void* memory = null;
        long metricsEpoch = 0;
        bool recorded = false;
        bool acquired = false;
        try
        {
            long ordinal = allocationBytes == 0 ? 0 : checked(_nextAllocationOrdinal + 1);
            long prospectiveBytes = checked(_retainedBytes + checked((long)backingBytes));
            if (allocationBytes != 0)
            {
                if (NativeMemoryTestHooks.ConsumeForcedFailure())
                {
                    throw CreateAllocationFailure(allocationBytes, operation);
                }

                memory = NativeLargeBlocks.TryTake(backingBytes, backingBytes, _budget, out nuint keptBytes, out metricsEpoch);
                if (memory != null)
                {
                    backingBytes = keptBytes;
                    prospectiveBytes = checked(_retainedBytes + checked((long)backingBytes));
                    recorded = true;
                }
                else
                {
                    nuint align = allocationBytes >= 2 * 1024 * 1024 ? (nuint)(2 * 1024 * 1024) : SlabAlignment;
                    memory = NativeMemory.AlignedAlloc(allocationBytes, align);
                }

                if (memory == null)
                {
                    throw CreateAllocationFailure(allocationBytes, operation);
                }

                _nextAllocationOrdinal = ordinal;
                _peakRetainedBytes = Math.Max(_peakRetainedBytes, prospectiveBytes);
                if (!recorded)
                {
                    metricsEpoch = NativeMemoryAccounting.RecordAllocation(backingBytes, zeroed: false);
                    recorded = true;
                }
            }

            int slotIndex = ReserveStandaloneSlot();
            uint initialGen = (_genFloor & ~LeasedBit) | StandaloneBit;
            _standalone![slotIndex] = new StandaloneSlot
            {
                Pointer = memory == null ? ZeroSlotPointer(slotIndex) : (nint)memory,
                AllocationBytes = backingBytes,
                ElementCapacity = capacity,
                Gen = initialGen,
                MetricsEpoch = metricsEpoch,
                Ordinal = ordinal,
                IsReservation = isReservation,
                Retired = false
            };

            _retainedBytes = prospectiveBytes;
            if (allocationBytes != 0)
            {
                IncrementHistory(ref _freshSegmentAllocationCount);
            }

            _budget?.Commit(backingBytes, Id, allocationOrdinal: ordinal);
            acquired = true;
            return slotIndex;
        }
        catch (OutOfMemoryException exception)
        {
            throw new NativeAllocationFailedException(allocationBytes, OwnerKind, 0, operation, _lifecycle, exception);
        }
        finally
        {
            if (!acquired)
            {
                if (memory != null)
                {
                    NativeMemory.AlignedFree(memory);
                    if (recorded)
                    {
                        NativeMemoryAccounting.RecordFree(backingBytes, detached: false, metricsEpoch);
                    }
                }

                _budget?.Cancel(backingBytes, Id);
            }
        }
    }

    private int ReserveStandaloneSlot()
    {
        StandaloneSlot[]? table = _standalone;
        if (table is null)
        {
            _standalone = new StandaloneSlot[4];
            _standalone[0].Retired = true;
            _standaloneCount = 1;
            return 0;
        }

        Span<StandaloneSlot> active = table.AsSpan(0, _standaloneCount);
        for (int i = 0; i < active.Length; i++)
        {
            if (active[i].Retired && active[i].AllocationBytes == 0 && active[i].Pointer == 0)
            {
                return i;
            }
        }

        if (_standaloneCount == table.Length)
        {
            Array.Resize(ref _standalone, checked(table.Length * 2));
        }

        int index = _standaloneCount++;
        _standalone![index].Retired = true;
        return index;
    }

    private int TakeOrAddZeroLengthSlot()
    {
        StandaloneSlot[]? table = _standalone;
        if (table is not null)
        {
            Span<StandaloneSlot> active = table.AsSpan(0, _standaloneCount);
            for (int i = 0; i < active.Length; i++)
            {
                ref StandaloneSlot s = ref active[i];
                if (!s.Retired
                    && s.AllocationBytes == 0
                    && s.Pointer != 0
                    && (s.Gen & (LeasedBit | BorrowBit)) == 0
                    && (s.Gen & GenMask) < RetireGen - 1)
                {
                    return i;
                }
            }
        }

        int slotIndex = ReserveStandaloneSlot();
        uint initialGen = (_genFloor & ~LeasedBit) | StandaloneBit;
        _standalone![slotIndex] = new StandaloneSlot
        {
            Pointer = ZeroSlotPointer(slotIndex),
            AllocationBytes = 0,
            ElementCapacity = 0,
            Gen = initialGen,
            Retired = false
        };
        return slotIndex;
    }

    private int TryTakeFreeStandalone(int length)
    {
        StandaloneSlot[]? table = _standalone;
        if (table is null)
        {
            return -1;
        }

        int best = -1;
        int bestCap = int.MaxValue;
        int roundedCeiling = RoundCapacity(length);
        Span<StandaloneSlot> active = table.AsSpan(0, _standaloneCount);
        for (int i = 0; i < active.Length; i++)
        {
            ref StandaloneSlot s = ref active[i];
            if (!s.Retired
                && s.AllocationBytes != 0
                && (s.Gen & (LeasedBit | BorrowBit)) == 0
                && s.ElementCapacity >= length
                && (s.IsReservation || s.ElementCapacity <= roundedCeiling)
                && s.ElementCapacity < bestCap)
            {
                best = i;
                bestCap = s.ElementCapacity;
                if (bestCap == length)
                {
                    break;
                }
            }
        }

        return best;
    }

    private static nint ZeroSlotPointer(int index) => (nint)((index + 1) << 6);

    private int FindStandaloneSlot(nint pointer, int length)
    {
        if (length == 0 && pointer > 0)
        {
            int idx = (int)(pointer >> 6) - 1;
            return (uint)idx < (uint)_standaloneCount && _standalone![idx].Pointer == pointer ? idx : -1;
        }

        return FindStandaloneSlotByPointer(pointer);
    }

    private int FindStandaloneSlotByPointer(nint pointer)
    {
        StandaloneSlot[]? table = _standalone;
        if (table is null || pointer == 0)
        {
            return -1;
        }

        Span<StandaloneSlot> active = table.AsSpan(0, _standaloneCount);
        for (int i = 0; i < active.Length; i++)
        {
            if (!active[i].Retired && active[i].Pointer == pointer)
            {
                return i;
            }
        }

        return -1;
    }

    private bool IsLiveChunk(NativeBlockChunkHeader* target)
    {
        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            if (c == (nint)target)
            {
                return true;
            }
        }

        return false;
    }

    private bool TryGetLiveChunkGenSlot(NativeBlockChunkHeader* h, nint pointer, out uint* genSlot)
    {
        genSlot = null;
        if (!IsLiveChunk(h))
        {
            return false;
        }

        nint rel = pointer - (nint)h - FirstBlockOffset;
        if (rel < 0)
        {
            return false;
        }

        int shift = h->Shift;
        if (((nuint)rel & (((nuint)1 << shift) - 1)) != 0)
        {
            return false;
        }

        nuint slot = (nuint)rel >> shift;
        if (slot >= (nuint)h->BlockCount)
        {
            return false;
        }

        genSlot = ChunkGenSlot(pointer);
        return true;
    }

    private void FreeChunk(NativeBlockChunkHeader* h)
    {
        UnlinkChunkFromList(h);
        ReleaseUnlinkedChunk(h);
    }

    private void UnlinkChunkFromList(NativeBlockChunkHeader* h)
    {
        nint prev = h->Prev;
        nint next = h->Next;
        if (prev != 0)
        {
            ((NativeBlockChunkHeader*)prev)->Next = next;
        }
        else
        {
            _chunks = next;
        }

        if (next != 0)
        {
            ((NativeBlockChunkHeader*)next)->Prev = prev;
        }
    }

    private void ReleaseUnlinkedChunk(NativeBlockChunkHeader* h)
    {
        uint maxGen = 0;
        int shift = h->Shift;
        for (int i = 0; i < h->BlockCount; i++)
        {
            uint g = *ChunkGenSlot((nint)h + FirstBlockOffset + (i << shift)) & GenMask;
            if (g > maxGen)
            {
                maxGen = g;
            }
        }

        if (maxGen + 2 <= RetireGen)
        {
            _genFloor = Math.Max(_genFloor, (maxGen + 2) & ~LeasedBit);
        }

        long epoch = h->Epoch;
        long ordinal = h->Ordinal;
        if (h->ChunkId != NoEntry)
        {
            ReleaseEntry(h->ChunkId);
        }

        NativeMemory.AlignedFree(h);
        _budget?.Release(ChunkBytes, Id, allocationOrdinal: ordinal);
        NativeMemoryAccounting.RecordFree(ChunkBytes, detached: false, epoch);
        _chunkCount--;
        _retainedBytes -= ChunkBytes;
        _fastGate |= GateFreedChunk;
    }

    // Batch-unlinks all blocks belonging to condemned chunks (marked with Live < 0) in a single O(N) pass per touched size class.
    private void UnlinkCondemnedChunkBlocks(ulong touchedClassesMask)
    {
        while (touchedClassesMask != 0)
        {
            int ec = BitOperations.TrailingZeroCount(touchedClassesMask);
            touchedClassesMask &= touchedClassesMask - 1;
            ref nint head = ref Head(ec);
            nint cur = head;
            nint newHead = 0;
            nint tail = 0;
            while (cur != 0)
            {
                nint next = *(nint*)cur;
                if (((NativeBlockChunkHeader*)(cur & ~(nint)ChunkMask))->Live >= 0)
                {
                    *(nint*)cur = 0;
                    if (newHead == 0)
                    {
                        newHead = cur;
                    }
                    else
                    {
                        *(nint*)tail = cur;
                    }

                    tail = cur;
                }

                cur = next;
            }

            head = newHead;
        }
    }

    private void FreeStandaloneSlot(ref StandaloneSlot slot)
    {
        uint g = slot.Gen & GenMask;
        if (g + 2 <= RetireGen)
        {
            _genFloor = Math.Max(_genFloor, (g + 2) & ~LeasedBit);
        }

        if (slot.AllocationBytes != 0 && slot.Pointer != 0)
        {
            nuint bytes = slot.AllocationBytes;
            long epoch = slot.MetricsEpoch;
            long ordinal = slot.Ordinal;
            NativeMemory.AlignedFree((void*)slot.Pointer);
            _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
            NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
            _retainedBytes -= checked((long)bytes);
        }

        slot.Pointer = 0;
        slot.AllocationBytes = 0;
        slot.ElementCapacity = 0;
        slot.Retired = true;
    }

    private NativeBlockChunkEntry* Entry(uint id) =>
        (NativeBlockChunkEntry*)_chunkDirectory[id >> PageShift] + (id & PageMask);

    private uint AllocEntry(nint chunk, out uint epoch)
    {
        uint id;
        NativeBlockChunkEntry* e;
        if (_entryFree != NoEntry)
        {
            id = _entryFree;
            e = Entry(id);
            _entryFree = e->NextFree;
        }
        else
        {
            id = _entryCount;
            if (id >= (uint)PageCount << PageShift)
            {
                throw CreateAllocationFailure(ChunkBytes, "chunk table");
            }

            if (_chunkDirectory == null)
            {
                _chunkDirectory = (nint*)NativeMemory.AllocZeroed(PageCount, (nuint)sizeof(nint));
            }

            if (_chunkDirectory[id >> PageShift] == 0)
            {
                void* page = NativeMemory.AlignedAlloc((nuint)(sizeof(NativeBlockChunkEntry) << PageShift), 64);
                if (page == null)
                {
                    throw CreateAllocationFailure(ChunkBytes, "chunk table");
                }

                NativeMemory.Clear(page, (nuint)(sizeof(NativeBlockChunkEntry) << PageShift));
                _chunkDirectory[id >> PageShift] = (nint)page;
            }

            e = Entry(id);
            e->Epoch = _epochFloor;
            _entryCount = id + 1;
        }

        e->Chunk = chunk;
        e->Epoch++;
        epoch = e->Epoch;
        return id;
    }

    private void ReleaseEntry(uint id)
    {
        NativeBlockChunkEntry* e = Entry(id);
        e->Chunk = 0;
        e->Epoch++;
        if (e->Epoch < 0xFFFFFFFEu)
        {
            e->NextFree = _entryFree;
            _entryFree = id;
        }
    }

    internal void GetOrAssignChunkEntry(NativeBlockChunkHeader* h, out uint chunkId, out uint tableEpoch)
    {
        if (h->ChunkId == NoEntry)
        {
            h->ChunkId = AllocEntry((nint)h, out uint epoch);
            h->TableEpoch = epoch;
        }

        chunkId = h->ChunkId;
        tableEpoch = h->TableEpoch;
    }

    // Table-first resolution for non-owning handles (NativeRef<T>): never touches
    // chunk memory until chunkId and tableEpoch match an active chunk entry.
    internal bool TryResolveChunkSlot(uint chunkId, uint tableEpoch, uint slot, uint gen, out nint pointer)
    {
        pointer = 0;
        if (_lifecycle != NativeOwnerLifecycle.Active || chunkId >= _entryCount)
        {
            return false;
        }

        NativeBlockChunkEntry* e = Entry(chunkId);
        if (e->Epoch != tableEpoch || (tableEpoch & 1u) == 0)
        {
            return false;
        }

        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)e->Chunk;
        if (slot >= (uint)h->BlockCount)
        {
            return false;
        }

        nint candidate = (nint)h + FirstBlockOffset + ((nint)slot << h->Shift);
        uint* g = ChunkGenSlot(candidate);
        if ((*g & ~BorrowBit) != gen || (gen & LeasedBit) == 0)
        {
            return false;
        }

        pointer = candidate;
        return true;
    }

    /// <summary>Reads the current typed slab state.</summary>
    public NativeOwnerStatistics GetStatistics()
    {
        ValidateThread(nameof(GetStatistics));
        ValidateOwner(nameof(GetStatistics));
        var counts = GetStorageCounts();

        return new NativeOwnerStatistics(
            _lifecycle,
            Generation: 0,
            _requestedBytes,
            _retainedBytes,
            RetiredBytes: 0,
            SegmentCount: counts.Retained,
            AvailableSegmentCount: counts.Available,
            RetiredSegmentCount: 0,
            _trimmedBytes,
            _trimCallCount,
            _freshSegmentAllocationCount)
        {
            OwnerId = Id,
            Model = NativeOwnerModel.ThreadConfinedPool,
            HistoryOverflowed = _historyOverflowed,
            OutstandingNativeBytes = _retainedBytes,
            DetachedNativeBytes = 0,
            PeakOutstandingNativeBytes = _peakRetainedBytes,
            UsableCapacityBytes = counts.UsableBytes
        };
    }

    internal NativeOwnerDiagnosticSnapshot GetDiagnosticSnapshot()
    {
        ValidateThread(nameof(CaptureDiagnosticSnapshot));
        var counts = GetStorageCounts();
        int traversal = _lifecycle == NativeOwnerLifecycle.Active && counts.Available > 0 ? 0 : -1;
        NativeOwnerDiagnosticSnapshot snapshot = new(
            _lifecycle, 0, 0, NativeMemoryAccounting.CurrentMetricsEpoch,
            _liveLeaseCount, 0, 0,
            traversal,
            -1, counts.Retained,
            _lifecycle == NativeOwnerLifecycle.Active ? counts.Available : 0,
            0, 0, 0, 0, 0, false)
        {
            OwnerId = Id,
            Model = NativeOwnerModel.ThreadConfinedPool,
            HistoryOverflowed = _historyOverflowed,
            OutstandingNativeBytes = _retainedBytes,
            DetachedNativeBytes = 0,
            PeakOutstandingNativeBytes = _peakRetainedBytes
        };
        GC.KeepAlive(this);
        return snapshot;
    }

    private static bool IsChunkIdle(NativeBlockChunkHeader* h)
    {
        int shift = h->Shift;
        int count = h->BlockCount;
        for (int i = 0; i < count; i++)
        {
            if ((*ChunkGenSlot((nint)h + FirstBlockOffset + (i << shift)) & (LeasedBit | BorrowBit)) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private (int Retained, int Available, long UsableBytes) GetStorageCounts()
    {
        int retained = 0;
        int available = 0;
        long usableBytes = 0;
        int elemSize = Unsafe.SizeOf<T>();

        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)c;
            retained++;
            if (IsChunkIdle(h))
            {
                available++;
            }

            long perBlockUsable = (1L << h->Class) * elemSize;
            usableBytes = checked(usableBytes + (h->BlockCount - h->Retired) * perBlockUsable);
        }

        if (_standalone is not null)
        {
            foreach (ref readonly StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (s.Retired || s.AllocationBytes == 0)
                {
                    continue;
                }

                retained++;
                if ((s.Gen & (LeasedBit | BorrowBit)) == 0)
                {
                    available++;
                }

                usableBytes = checked(usableBytes + (long)s.ElementCapacity * elemSize);
            }
        }

        return (retained, available, usableBytes);
    }

    internal int TotalSlotCapacityForTest()
    {
        int slots = 0;
        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)c;
            slots += h->BlockCount - h->Retired;
        }

        if (_standalone is not null)
        {
            foreach (ref readonly StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (!s.Retired && s.AllocationBytes != 0)
                {
                    slots++;
                }
            }
        }

        return slots;
    }

    internal nint FirstSegmentPointerForTest()
    {
        if (_chunks != 0)
        {
            return _chunks;
        }

        if (_standalone is not null)
        {
            foreach (ref readonly StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (!s.Retired && s.AllocationBytes != 0)
                {
                    return s.Pointer;
                }
            }
        }

        return 0;
    }

    /// <summary>Frees all idle slabs.</summary>
    public nuint TrimRetainedMemory() =>
        TrimRetainedMemory(nuint.MaxValue);

    internal nuint TrimRetainedMemory(nuint byteBudget)
    {
        ValidateThread(nameof(TrimRetainedMemory));
        ValidateOwner(nameof(TrimRetainedMemory));
        IncrementHistory(ref _trimCallCount);
        nuint released = 0;

        nint condemnedHead = 0;
        ulong touchedClasses = 0;
        nint c = _chunks;
        while (c != 0 && released < byteBudget)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)c;
            nint next = h->Next;
            if (IsChunkIdle(h))
            {
                UnlinkChunkFromList(h);
                h->Live = -1;
                touchedClasses |= 1UL << h->Class;
                h->Next = condemnedHead;
                condemnedHead = (nint)h;
                released = checked(released + ChunkBytes);
            }

            c = next;
        }

        if (condemnedHead != 0)
        {
            UnlinkCondemnedChunkBlocks(touchedClasses);
            nint condemned = condemnedHead;
            while (condemned != 0)
            {
                NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)condemned;
                nint nextCondemned = h->Next;
                ReleaseUnlinkedChunk(h);
                condemned = nextCondemned;
            }
        }

        if (_standalone is not null)
        {
            foreach (ref StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (released >= byteBudget)
                {
                    break;
                }

                if (!s.Retired
                    && s.AllocationBytes != 0
                    && (s.Gen & (LeasedBit | BorrowBit)) == 0)
                {
                    nuint bytes = s.AllocationBytes;
                    FreeStandaloneSlot(ref s);
                    released = checked(released + bytes);
                }
            }
        }

        NativeOwnerHistory.Add(ref _trimmedBytes, checked((long)released), ref _historyOverflowed);
        return released;
    }

    private void ForgetShared()
    {
        if (_isShared && ReferenceEquals(t_shared, this))
        {
            t_shared = null;
        }
    }

    /// <summary>Ends worker-thread use and converts this pool into cleanup-only authority.</summary>
    public void Retire()
    {
        ValidateThread(nameof(Retire));
        ValidateOwner(nameof(Retire));
        if (_liveLeaseCount != 0 || _activeBorrowCount != 0 || _initializingCount != 0)
        {
            ThrowLiveRetirementState();
        }

        _lifecycle = NativeOwnerLifecycle.Returned;
        _fastGate |= GateNonActive;
        ForgetShared();
        Volatile.Write(ref _retirementState, 1);
    }

    /// <summary>Releases one retired pool from a coordinator thread.</summary>
    public void ReleaseRetiredStorage()
    {
        int prior = Interlocked.CompareExchange(ref _retirementState, 2, 1);
        if (prior != 1)
        {
            ThrowInvalidRetiredCleanup(prior);
        }

        _lifecycle = NativeOwnerLifecycle.Disposed;
        _fastGate |= GateNonActive;
        FreeAll();
        ReleaseGuard();
    }

    /// <summary>Closes the pool after all leases return.</summary>
    public void Dispose()
    {
        NativeThreadState thread = NativeThreadState.Current;
        if (thread.Serial != _owner.Serial)
        {
            ThrowWrongThread(nameof(Dispose));
        }

        if (Volatile.Read(ref _retirementState) != 0)
        {
            ThrowRetiredDispose();
        }

        if (_lifecycle == NativeOwnerLifecycle.Disposed)
        {
            return;
        }

        if (_liveLeaseCount != 0 || _activeBorrowCount != 0 || _initializingCount != 0)
        {
            ThrowLiveLease();
        }

        _lifecycle = NativeOwnerLifecycle.Disposed;
        _fastGate |= GateNonActive;
        ForgetShared();
        if (_returnMemoryOnDispose == NativeMemoryReturn.Free)
        {
            FreeAll();
            ReleaseGuard(thread);
            return;
        }

        if (_budget?.TraceEnabled != true && _retainedBytes > ReuseLimitBytes)
        {
            KeepLargeStandaloneBlocks();
        }

        if (TryRetainForReuse(thread))
        {
            return;
        }

        if (_budget?.TraceEnabled != true)
        {
            KeepLargeStandaloneBlocks();
        }

        FreeAll();
        ReleaseGuard(thread);
    }

    private void KeepLargeStandaloneBlocks()
    {
        if (_standalone is null)
        {
            return;
        }

        foreach (ref StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
        {
            if (s.Retired
                || s.AllocationBytes == 0
                || (s.Gen & (LeasedBit | BorrowBit)) != 0)
            {
                continue;
            }

            if (NativeLargeBlocks.TryKeep((void*)s.Pointer, s.AllocationBytes, s.MetricsEpoch, _budget, Id, s.Ordinal))
            {
                _retainedBytes -= checked((long)s.AllocationBytes);
                s.Pointer = 0;
                s.AllocationBytes = 0;
                s.ElementCapacity = 0;
                s.Retired = true;
            }
        }
    }

    private bool TryRetainForReuse(NativeThreadState thread)
    {
        if (_budget is not null)
        {
            return TryKeepBudgeted(thread);
        }

        if (_retainedBytes > ReuseLimitBytes)
        {
            return false;
        }

        ReusablePools reuse = thread.GetTyped<ReusablePools>(ReuseSlot.Index) ?? CreateReusablePools(thread);
        if (reuse.Slot is null)
        {
            _retainEpoch = thread.ReuseEpoch;
            reuse.Slot = this;
            return true;
        }

        NativeReuseStack<NativePool<T>> more = reuse.More ??= new();
        if (!more.HasRoom(_retainedBytes))
        {
            return false;
        }

        _retainEpoch = thread.ReuseEpoch;
        more.Push(this, _retainedBytes);
        return true;
    }

    private bool TryKeepBudgeted(NativeThreadState thread)
    {
        if (_budget!.TraceEnabled)
        {
            return false;
        }

        if (_retainedBytes > ReuseLimitBytes)
        {
            FreeStorageOverReuseLimit();
        }

        ReusablePools reuse = thread.GetTyped<ReusablePools>(ReuseSlot.Index) ?? CreateReusablePools(thread);
        _retainEpoch = thread.ReuseEpoch;
        NativeKeptStorage.Keep(ref reuse.Budgeted, this);
        return true;
    }

    private void FreeStorageOverReuseLimit()
    {
        nint condemnedHead = 0;
        ulong touchedClasses = 0;
        long targetRetained = _retainedBytes;
        while (targetRetained > ReuseLimitBytes)
        {
            int largestStandalone = -1;
            nuint largestBytes = 0;
            if (_standalone is not null)
            {
                Span<StandaloneSlot> active = _standalone.AsSpan(0, _standaloneCount);
                for (int i = 0; i < active.Length; i++)
                {
                    ref readonly StandaloneSlot s = ref active[i];
                    if (!s.Retired && s.AllocationBytes > largestBytes && (s.Gen & (LeasedBit | BorrowBit)) == 0)
                    {
                        largestBytes = s.AllocationBytes;
                        largestStandalone = i;
                    }
                }
            }

            if (largestStandalone >= 0 && (largestBytes >= ChunkBytes || _chunks == 0))
            {
                FreeStandaloneSlot(ref _standalone![largestStandalone]);
                targetRetained = _retainedBytes;
                continue;
            }

            if (_chunks != 0)
            {
                NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)_chunks;
                UnlinkChunkFromList(h);
                h->Live = -1;
                touchedClasses |= 1UL << h->Class;
                h->Next = condemnedHead;
                condemnedHead = (nint)h;
                targetRetained -= ChunkBytes;
                continue;
            }

            break;
        }

        if (condemnedHead != 0)
        {
            UnlinkCondemnedChunkBlocks(touchedClasses);
            nint condemned = condemnedHead;
            while (condemned != 0)
            {
                NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)condemned;
                nint nextCondemned = h->Next;
                ReleaseUnlinkedChunk(h);
                condemned = nextCondemned;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReusablePools CreateReusablePools(NativeThreadState thread)
    {
        ReusablePools reuse = new();
        thread.SetTyped(ReuseSlot.Index, reuse);
        return reuse;
    }

    private bool TryAdoptRetainedStorage(NativeThreadState thread)
    {
        ReusablePools? reuse = thread.GetTyped<ReusablePools>(ReuseSlot.Index);
        if (reuse is null)
        {
            return false;
        }

        NativePool<T>? donor = reuse.Slot;
        if (donor is not null)
        {
            reuse.Slot = null;
        }
        else
        {
            donor = reuse.More?.Pop();
            if (donor is null)
            {
                return false;
            }
        }

        if (donor._retainEpoch != thread.ReuseEpoch || !donor.StorageInCurrentMetricsEpoch())
        {
            donor.FreeAll();
            donor.ReleaseGuard(thread);
            return false;
        }

        AdoptStorage(donor);
        return true;
    }

    private bool TryAdoptKeptBudgetedStorage(NativeThreadState thread, NativeMemoryBudget budget)
    {
        ReusablePools? reuse = thread.GetTyped<ReusablePools>(ReuseSlot.Index);
        NativePool<T>? donor = reuse is null ? null : NativeKeptStorage.Take(ref reuse.Budgeted, budget);
        if (donor is null)
        {
            return false;
        }

        if (donor._retainEpoch != thread.ReuseEpoch || !donor.StorageInCurrentMetricsEpoch())
        {
            donor.ReleaseKeptStorage();
            return false;
        }

        AdoptStorage(donor);
        return true;
    }

    private void AdoptStorage(NativePool<T> donor)
    {
        _heads = donor._heads;
        _chunks = donor._chunks;
        _chunkCount = donor._chunkCount;
        _genFloor = donor._genFloor;
        _chunkDirectory = donor._chunkDirectory;
        _entryCount = donor._entryCount;
        _entryFree = donor._entryFree;
        _epochFloor = donor._epochFloor;
        _standalone = donor._standalone;
        _standaloneCount = donor._standaloneCount;
        _retainedBytes = donor._retainedBytes;
        _peakRetainedBytes = _retainedBytes;
        _nextAllocationOrdinal = donor._nextAllocationOrdinal;
        // Every handle created for this new pool has _kernel == this, and none of
        // this pool's chunks have been freed yet during this pool's lifetime.
        _fastGate = 0;

        donor._heads = default;
        donor._chunks = 0;
        donor._chunkCount = 0;
        donor._chunkDirectory = null;
        donor._entryCount = 0;
        donor._entryFree = NoEntry;
        donor._standalone = null;
        donor._standaloneCount = 0;
        donor._retainedBytes = 0;

        _guard = donor._guard;
        donor._guard = null;
        _guard!.Target = this;
    }

    private bool StorageInCurrentMetricsEpoch()
    {
        long epoch = NativeMemoryAccounting.CurrentMetricsEpoch;
        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            if (((NativeBlockChunkHeader*)c)->Epoch != epoch)
            {
                return false;
            }
        }

        if (_standalone is not null)
        {
            foreach (ref readonly StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (!s.Retired && s.AllocationBytes != 0 && s.MetricsEpoch != epoch)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void FreeAll()
    {
        nint c = _chunks;
        while (c != 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)c;
            nint next = h->Next;
            long epoch = h->Epoch;
            long ordinal = h->Ordinal;
            NativeMemory.AlignedFree(h);
            _budget?.Release(ChunkBytes, Id, allocationOrdinal: ordinal);
            NativeMemoryAccounting.RecordFree(ChunkBytes, detached: false, epoch);
            c = next;
        }

        _chunks = 0;
        _chunkCount = 0;
        _heads = default;

        if (_chunkDirectory != null)
        {
            for (int i = 0; i < PageCount; i++)
            {
                if (_chunkDirectory[i] != 0)
                {
                    NativeBlockChunkEntry* page = (NativeBlockChunkEntry*)_chunkDirectory[i];
                    for (int j = 0; j < (1 << PageShift); j++)
                    {
                        _epochFloor = Math.Max(_epochFloor, (page[j].Epoch + 1) & ~1u);
                    }

                    NativeMemory.AlignedFree(page);
                }
            }

            NativeMemory.Free(_chunkDirectory);
            _chunkDirectory = null;
        }

        _entryCount = 0;
        _entryFree = NoEntry;

        if (_standalone is not null)
        {
            foreach (ref StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (!s.Retired && s.AllocationBytes != 0 && s.Pointer != 0)
                {
                    nuint bytes = s.AllocationBytes;
                    long epoch = s.MetricsEpoch;
                    long ordinal = s.Ordinal;
                    NativeMemory.AlignedFree((void*)s.Pointer);
                    _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
                    NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
                }

                s = default;
                s.Retired = true;
            }
        }

        _retainedBytes = 0;
        _budget = null;
    }

    internal long[] GetSegmentOrdinals()
    {
        ValidateThread(nameof(GetSegmentOrdinals));
        long[] result = new long[GetStorageCounts().Retained];
        int index = 0;
        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            result[index++] = ((NativeBlockChunkHeader*)c)->Ordinal;
        }

        if (_standalone is not null)
        {
            foreach (ref readonly StandaloneSlot s in _standalone.AsSpan(0, _standaloneCount))
            {
                if (!s.Retired && s.AllocationBytes != 0)
                {
                    result[index++] = s.Ordinal;
                }
            }
        }

        Array.Sort(result);
        GC.KeepAlive(this);
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void IncrementNestedBorrow(nint pointer)
    {
        Dictionary<nint, int> map = _nestedBorrows ??= [];
        map.TryGetValue(pointer, out int extra);
        map[pointer] = extra + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool DecrementNestedBorrow(nint pointer)
    {
        Dictionary<nint, int> map = _nestedBorrows!;
        if (!map.TryGetValue(pointer, out int extra) || extra <= 0)
        {
            return false;
        }

        if (extra == 1)
        {
            map.Remove(pointer);
        }
        else
        {
            map[pointer] = extra - 1;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateLeaseOwner(string operation)
    {
        if (_lifecycle != NativeOwnerLifecycle.Active)
        {
            ThrowDisposed(operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateOwner(string operation)
    {
        if (_lifecycle != NativeOwnerLifecycle.Active)
        {
            ThrowDisposed(operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateThread(string operation)
    {
        if (_owner.IsCurrent())
        {
            return;
        }

        ThrowWrongThread(operation);
    }

    [DoesNotReturn]
    private static void ThrowActiveBorrow() =>
        throw new InvalidOperationException(
            "A pooled lease cannot return during an active callback.");

    [DoesNotReturn]
    private static void ThrowActiveMove() =>
        throw new InvalidOperationException(
            "A pooled lease cannot move during an active callback; the source remains owning.");

    [DoesNotReturn]
    private static void ThrowLiveLease() =>
        throw new InvalidOperationException(
            "NativePool cannot dispose while a pooled lease is active.");

    [DoesNotReturn]
    private static void ThrowLiveRetirementState() =>
        throw new InvalidOperationException(
            "NativePool cannot retire while a lease, initializer, or callback is active.");

    [DoesNotReturn]
    private static void ThrowRetiredDispose() =>
        throw new InvalidOperationException(
            "NativePool.Dispose cannot release retired storage. Use ReleaseRetiredStorage on the coordinator thread.");

    [DoesNotReturn]
    private static void ThrowInvalidRetiredCleanup(int state) =>
        throw new InvalidOperationException(
            state == 0
                ? "NativePool must retire before coordinator cleanup."
                : "NativePool retired storage was already released.");

    [DoesNotReturn]
    private void ThrowStaleGen(uint expectedGen, uint currentGen, string operation) =>
        throw new NativeAllocationReturnedException(
            "The pooled lease token is stale.",
            OwnerKind,
            generation: expectedGen & GenMask,
            currentGeneration: currentGen & GenMask,
            operation,
            activeOperationCount: (currentGen & BorrowBit) != 0 ? 1 : 0,
            allocationId: 0,
            _lifecycle);

    [DoesNotReturn]
    private void ThrowDisposed(string operation) =>
        throw new NativeAllocationDisposedException(
            "The native pool is disposed.",
            OwnerKind,
            generation: 0,
            currentGeneration: 0,
            operation,
            activeOperationCount: 0,
            allocationId: 0,
            _lifecycle);

    [DoesNotReturn]
    private void ThrowWrongThread(string operation) =>
        throw new NativeAllocationStateException(
            "NativePool is confined to its construction thread.",
            OwnerKind,
            generation: 0,
            currentGeneration: 0,
            operation,
            activeOperationCount: 0,
            allocationId: 0,
            _lifecycle);

    private NativeAllocationFailedException CreateAllocationFailure(nuint bytes, string operation) =>
        new(bytes, OwnerKind, generation: 0, operation, _lifecycle);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint CalculateByteLength(int length)
    {
        if (IntPtr.Size == 4)
        {
            ulong bytes = (ulong)(uint)length * (uint)Unsafe.SizeOf<T>();
            if (bytes > uint.MaxValue)
            {
                throw new OverflowException("The pooled byte count exceeds native addressable storage.");
            }
        }

        return (nuint)(uint)length * (nuint)Unsafe.SizeOf<T>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundCapacity(int length)
    {
        if (length <= 1)
        {
            return length;
        }

        uint rounded = BitOperations.RoundUpToPowerOf2((uint)length);
        return rounded == 0 || rounded > int.MaxValue ? length : (int)rounded;
    }

    [DoesNotReturn]
    private static void ThrowLeaseTokenExhausted() =>
        throw new InvalidOperationException("NativePool exhausted its lease-token authority.");

    [DoesNotReturn]
    private static void ThrowIncompleteInitialization(int initializedLength, int requiredLength) =>
        throw new InvalidOperationException(
            $"The native lease initializer wrote {initializedLength} of {requiredLength} required elements.");

    void INativeFinalizationTarget.FinalizeNativeStorage() => FreeAll();

    private void ReleaseGuard() => ReleaseGuard(NativeThreadState.Current);

    private void ReleaseGuard(NativeThreadState thread)
    {
        NativeFinalizationGuard? guard = _guard;
        if (guard is not null)
        {
            _guard = null;
            guard.Release(thread);
        }
    }

    private void IncrementHistory(ref long counter) =>
        NativeOwnerHistory.Increment(ref counter, ref _historyOverflowed);

    internal void ValidateOwnerForObject(string operation) => ValidateOwner(operation);

    /// <summary>[wording: AllocateObject]</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NativeRef<TObject> AllocateObject<TObject>()
        where TObject : class
    {
        ValidateOwner("New");
        if (ChunkClassCount() > 0)
        {
            ref nint head = ref Head(0);
            nint p = head;
            if (p != 0)
            {
                head = *(nint*)p;
                uint* g = ChunkGenSlot(p);
                uint gen = *g | LeasedBit;
                *g = gen;
                _liveLeaseCount++;
                _requestedBytes += Unsafe.SizeOf<T>();
                NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(p & ~(nint)ChunkMask);
                uint chunkId = h->ChunkId;
                uint tableEpoch;
                if (chunkId == NoEntry)
                {
                    GetOrAssignChunkEntry(h, out chunkId, out tableEpoch);
                }
                else
                {
                    tableEpoch = h->TableEpoch;
                }

                int shift = ByteShiftForClass(0);
                uint slot = (uint)((p - (nint)h - FirstBlockOffset) >> shift);
                Unsafe.AsRef<T>((void*)p) = default;
                (ulong ca, ulong cb) = NativeHandleBits.PackPoolChunked(Id, chunkId, tableEpoch, slot, gen);
                return new NativeRef<TObject>(ca, cb);
            }
        }

        byte* ptr = AllocateRawBytesTrusted(1, out ulong a, out ulong b);
        Unsafe.AsRef<T>(ptr) = default;
        return new NativeRef<TObject>(a, b);
    }

    /// <summary>[wording: ResolveObjectRef]</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T ResolveObjectRef<TObject>(NativeRef<TObject> handle)
        where TObject : class
    {
        ulong a = handle._a;
        ulong b = handle._b;
        uint gen = (uint)b;
        if (ChunkClassCount() > 0
            && _lifecycle == NativeOwnerLifecycle.Active
            && (uint)(a >> 32) == _expectedRefHigh32
            && (gen & (StandaloneBit | LeasedBit)) == LeasedBit)
        {
            NativeHandleBits.UnpackPoolChunked(a, b, out uint chunkId, out uint chunkEpoch, out uint slot, out _);
            int shift = ByteShiftForClass(0);
            uint blockCount = (uint)((ChunkBytes - FirstBlockOffset) >> shift);
            if (chunkId < _entryCount && slot < blockCount)
            {
                NativeBlockChunkEntry* e = Entry(chunkId);
                if (e->Epoch == chunkEpoch && (chunkEpoch & 1u) != 0)
                {
                    nint candidate = e->Chunk + FirstBlockOffset + ((nint)slot << shift);
                    if ((*ChunkGenSlot(candidate) & ~BorrowBit) == gen)
                    {
                        return ref Unsafe.AsRef<T>((void*)candidate);
                    }
                }
            }
        }

        return ref ResolveObjectRefSlow(a, b);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref T ResolveObjectRefSlow(ulong a, ulong b)
    {
        if ((a | b) == 0)
        {
            ThrowUninitializedHandle("Get");
        }

        byte* ptr = ResolveRawBytes(a, b, 1, "Get");
        return ref Unsafe.AsRef<T>(ptr);
    }

    [DoesNotReturn]
    private static void ThrowUninitializedHandle(string operation) =>
        throw new NativeAllocationUninitializedException("NativeRef", operation);

    /// <summary>[wording: FreeObject]</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public void FreeObject<TObject>(NativeRef<TObject> handle)
        where TObject : class
    {
        if (handle.IsNull)
        {
            ThrowUninitializedHandle("Free");
        }

        FreeRawBytes(handle._a, handle._b, 1, "Free");
    }

    internal byte* AllocateRawBytes(int length, out ulong a, out ulong b)
    {
        ValidateOwner("Allocate");
        return AllocateRawBytesTrusted(length, out a, out b);
    }

    private byte* AllocateRawBytesTrusted(int length, out ulong a, out ulong b)
    {
        Pooled<T> lease = RentUninitializedTrusted(length);
        nint ptr = lease._pointer;
        uint gen = lease._gen;
        if ((gen & StandaloneBit) == 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(ptr & ~(nint)ChunkMask);
            GetOrAssignChunkEntry(h, out uint chunkId, out uint tableEpoch);
            uint slot = (uint)((ptr - (nint)h - FirstBlockOffset) >> h->Shift);
            (a, b) = NativeHandleBits.PackPoolChunked(Id, chunkId, tableEpoch, slot, gen);
            return (byte*)ptr;
        }

        int standaloneIndex = FindStandaloneSlotByPointer(ptr);
        (a, b) = NativeHandleBits.PackPoolStandalone(Id, (uint)standaloneIndex, gen);
        return (byte*)ptr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte* ResolveRawBytes(ulong a, ulong b, int length, string operation)
    {
        ValidateOwner(operation);
        if (NativeHandleBits.Kind(a) != NativeHandleBits.KindPool
            || NativeHandleBits.UnpackOwnerId30(a) != NativeHandleBits.OwnerId30(Id))
        {
            ThrowCrossOwnerHandle(operation);
        }

        uint gen = (uint)b;
        if ((gen & StandaloneBit) == 0)
        {
            NativeHandleBits.UnpackPoolChunked(a, b, out uint chunkId, out uint chunkEpoch, out uint slot, out _);
            if (!TryResolveChunkSlot(chunkId, chunkEpoch, slot, gen, out nint ptr))
            {
                ThrowStaleGen(gen, 0, operation);
            }

            return (byte*)ptr;
        }

        uint idx = (uint)a;
        if (_standalone is null || idx >= (uint)_standaloneCount)
        {
            ThrowStaleGen(gen, 0, operation);
        }

        ref StandaloneSlot standalone = ref _standalone[idx];
        if ((standalone.Pointer == 0 && length > 0)
            || (standalone.Gen & ~BorrowBit) != gen
            || length > standalone.ElementCapacity)
        {
            ThrowStaleGen(gen, standalone.Gen, operation);
        }

        return (byte*)standalone.Pointer;
    }

    internal void FreeRawBytes(ulong a, ulong b, int length, string operation)
    {
        byte* ptr = ResolveRawBytes(a, b, length, operation);
        uint gen = (uint)b;
        Return((nint)ptr, gen, length);
    }

    [DoesNotReturn]
    private void ThrowCrossOwnerHandle(string operation) =>
        throw new NativeAllocationStateException(
            $"NativePool.{operation} rejected a handle belonging to another allocator.",
            OwnerKind,
            generation: 0,
            currentGeneration: 0,
            operation,
            activeOperationCount: _activeBorrowCount,
            allocationId: 0,
            _lifecycle);
}
