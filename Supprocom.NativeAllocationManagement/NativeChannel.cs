using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;

using static Supprocom.NativeAllocationManagement.NativeChannelMemory;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Represents unique linear ownership of one native buffer rented from or received through a <see cref="NativeChannel{T}"/>.</summary>
/// <typeparam name="T">The unmanaged element type.</typeparam>
[StructLayout(LayoutKind.Sequential)]
[SuppressMessage("Performance", "CA1815", Justification = "A linear channel lease deliberately has no value-equality contract; copying it acquires no independent ownership.")]
public readonly unsafe struct NativeChannelLease<T> : IDisposable
    where T : unmanaged
{
    internal readonly NativeChannel<T>? _channel;
    internal readonly nint _pointer;
    private readonly int _length;
    internal readonly int _cookie;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeChannelLease(NativeChannel<T> channel, nint pointer, int length, int cookie)
    {
        _channel = channel;
        _pointer = pointer;
        _length = length;
        _cookie = cookie;
    }

    /// <summary>Gets the element count of this leased buffer.</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length;
    }

    /// <summary>Returns a writable span over the leased elements.</summary>
    /// <returns>A span covering <see cref="Length"/> elements.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan()
    {
        if (_channel is null)
        {
            ThrowDefaultLease();
        }

        return MemoryMarshal.CreateSpan(ref Unsafe.AsRef<T>((void*)_pointer), _length);
    }

    /// <summary>Clears all elements in this leased buffer to their default value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clear() => AsSpan().Clear();

    /// <summary>Returns this buffer to its owning <see cref="NativeChannel{T}"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() => _channel?.ReturnBuffer(_pointer, _cookie);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDefaultLease() =>
        throw new InvalidOperationException("The native channel lease does not own an active buffer.");
}

internal static unsafe class NativeChannelMemory
{
    internal const int SmallClassCount = 13; // 64 B .. 256 KiB

    // The byte length of a rent. On a 32-bit process the product can pass the
    // address range, and rounding to pages needs 4095 bytes above it. The
    // pointer size is a parameter so both widths are testable; with IntPtr.Size
    // the check is compiled away on 64-bit.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nuint ByteLength(int length, int elementSize, int pointerSize)
    {
        if (pointerSize == sizeof(int) && (ulong)(uint)length * (uint)elementSize > uint.MaxValue - 4095u)
        {
            ThrowByteLength();
        }

        return (nuint)(uint)length * (nuint)elementSize;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowByteLength() =>
        throw new OverflowException("The channel byte count exceeds native addressable storage.");

    [StructLayout(LayoutKind.Explicit, Size = 640)]
    internal struct ControlBlock
    {
        [FieldOffset(0)] internal long WriteHead;
        [FieldOffset(8)] internal long CachedReadTail;

        [FieldOffset(128)] internal long ReadTail;
        [FieldOffset(136)] internal long CachedWriteHead;

        [FieldOffset(256)] internal int WriterWaiting;
        [FieldOffset(260)] internal int ReaderWaiting;
        [FieldOffset(264)] internal int Completed;
        [FieldOffset(268)] internal int Disposed;

        [FieldOffset(384)] internal long ReturnHead;

        [FieldOffset(512)] internal long ReturnTail;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ForwardSlot
    {
        internal long Sequence;
        internal nint Pointer;
        internal int Length;
        internal int Cookie;
        internal long Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ReturnSlot
    {
        internal long Sequence;
        internal nint Pointer;
        internal int Cookie;
        internal long Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct BufferEntry(nint pointer, int cookie)
    {
        internal readonly nint Pointer = pointer;
        internal readonly int Cookie = cookie;
    }

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    internal struct LocalStack
    {
        internal BufferEntry* Entries;
        internal int Count;
        internal int Capacity;
        internal int Gate;
    }

    // Owns the small unmanaged ring & stack-header metadata until GC collects the channel,
    // so lock-free ring/cursor loads can never fault against a concurrent Dispose().
    // An abandoned channel becomes unreachable together with this: the channel's
    // emergency finalizer reads the metadata, so this finalizer is critical,
    // which the runtime runs after the ordinary ones of the same collection.
    internal sealed class MetaArena : CriticalFinalizerObject
    {
        internal nint Arena;
        internal LocalStack* LocalStacks;

        [SuppressMessage("Design", "MA0055", Justification = "Releases internal ring metadata after all managed references to the channel are unreachable.")]
        ~MetaArena()
        {
            LocalStack* stacks = LocalStacks;
            if (stacks != null)
            {
                for (int c = 0; c < SmallClassCount; c++)
                {
                    if (stacks[c].Entries != null)
                    {
                        NativeMemory.AlignedFree(stacks[c].Entries);
                        stacks[c].Entries = null;
                    }
                }

                LocalStacks = null;
            }

            nint arena = Arena;
            if (arena != 0)
            {
                Arena = 0;
                NativeMemory.AlignedFree((void*)arena);
            }
        }
    }
}

/// <summary>Owns a bounded cross-thread producer-consumer queue and native buffer depot for one unmanaged element type.</summary>
/// <typeparam name="T">The unmanaged element type.</typeparam>
public sealed unsafe class NativeChannel<T> : IDisposable, INativeFinalizationTarget
    where T : unmanaged
{
    private const string OwnerKind = "NativeChannel";
    private const nuint SuperSlabBytes = 2 * 1024 * 1024;
    private const int SmallClassCount = NativeChannelMemory.SmallClassCount;
    private const nuint MaxSmallSlotBytes = 256 * 1024;
    private const int ZeroCookie = -1;
    private const int LargeCookieBit = 1 << 30;
    private const nint ZeroSentinelPointer = 64;
    private const int SpinIterations = 32;
    // Set in WriteHead of a multi-writer or multi-reader ring by TryComplete, so
    // a writer's claim either came first or fails.
    private const long ClosedBit = long.MinValue;

    [StructLayout(LayoutKind.Auto)]
    private struct SuperSlab
    {
        internal nint Pointer;
        internal nuint BackingBytes;
        internal nuint BumpOffset;
        internal int CarvedSlots;
        internal int DepotIdleSlots;
        internal long MetricsEpoch;
        internal long Ordinal;
    }

    [StructLayout(LayoutKind.Auto)]
    private struct LargeSlot
    {
        internal nint Pointer;
        internal nuint BackingBytes;
        internal long MetricsEpoch;
        internal long Ordinal;
        internal bool Free;
    }

    private sealed class SignalWaiter : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> _core;
        private readonly NativeChannel<T> _owner;
        private readonly bool _isReader;
        private readonly bool _reusable;
        private CancellationTokenRegistration _registration;
        private int _completed;
        internal SignalWaiter? Next;

        internal SignalWaiter(NativeChannel<T> owner, bool isReader, bool reusable)
        {
            _owner = owner;
            _isReader = isReader;
            _reusable = reusable;
            _core.RunContinuationsAsynchronously = true;
        }

        internal short Version => _core.Version;

        internal void Arm()
        {
            _core.Reset();
            Next = null;
            Volatile.Write(ref _completed, 0);
        }

        // Only after the waiter is queued: a token that is already canceled runs
        // the callback during the registration, and it must find the waiter in
        // the queue to remove it.
        internal void RegisterCancellation(CancellationToken cancellationToken)
        {
            if (cancellationToken.CanBeCanceled)
            {
                _registration = cancellationToken.UnsafeRegister(
                    static (state, token) => ((SignalWaiter)(state ?? throw new InvalidOperationException("A cancellation registration carries its waiter."))).TryCancel(token),
                    this);
            }
        }

        internal void TryWake()
        {
            if (Interlocked.CompareExchange(ref _completed, 1, 0) == 0)
            {
                _registration.Dispose();
                _registration = default;
                _core.SetResult(true);
            }
        }

        // A waiter a wake already took off the queue is left to that wake: were
        // it completed here, it could be recycled while the wake still walks the
        // list it is on. The woken caller checks its token again.
        private void TryCancel(CancellationToken token)
        {
            if (_owner.RemoveCanceledWaiter(this, _isReader)
                && Interlocked.CompareExchange(ref _completed, 1, 0) == 0)
            {
                _registration = default;
                _core.SetException(new OperationCanceledException(token));
            }
        }

        public bool GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if (_reusable)
                {
                    _owner.RecycleWaiter(_isReader);
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private readonly NativeMemoryBudget? _budget;
    private readonly NativeMemoryReturn _returnPolicy;
    private readonly int _capacity;
    private readonly bool _singleWriter;
    private readonly bool _spsc;
    private readonly bool _mpmcPow2;
    private readonly int _ringSlotCount;
    private readonly int _ringMask;
    private readonly int _returnRingCap;
    private readonly int _returnRingMask;
    private readonly int _maxIdleLargeSlots;

    private readonly MetaArena _metaArena;
    private readonly ControlBlock* _ctrl;
    private readonly ForwardSlot* _ring;
    private readonly ReturnSlot* _returnRing;
    private readonly LocalStack* _localStacks;

    private readonly Lock _depotGate = new();
    private readonly object _waitGate = new();
    // Guards the async waiter lists against cancellation. Never held while a
    // waiter completes: completing disposes its registration, which waits for a
    // running cancellation callback, and the completing thread may hold _waitGate.
    private readonly Lock _queueGate = new();
    private NativeFinalizationGuard? _guard;

    private BufferEntry[]? _overflowReturns;
    private int _overflowCount;

    private readonly List<BufferEntry>?[] _depotSmallStacks = new List<BufferEntry>?[SmallClassCount];
    private SuperSlab[] _superSlabs = [];
    private int _superSlabCount;
    private int _activeSuperSlab = -1;

    private LargeSlot[] _largeSlots = [];
    private int _largeSlotCount;
    private int[] _largeIdleIndices = [];
    private int _largeIdleCount;
    private long _nextOrdinal;

    // Single-writer, single-reader ring of a disposed channel, under _depotGate:
    // items from _disposeDrainStart on belong to the drain, which has taken
    // those below _disposeDrainNext. Only Dispose sets them.
    private long _disposeDrainStart = long.MaxValue;
    private long _disposeDrainNext;
    internal Action? DrainCopiedForTest;

    private int _syncReaderWaiters;
    private int _syncWriterWaiters;
    private SignalWaiter? _asyncReaderHead;
    private SignalWaiter? _asyncReaderTail;
    private SignalWaiter? _asyncWriterHead;
    private SignalWaiter? _asyncWriterTail;
    private readonly SignalWaiter _reusableReaderWaiter;
    private readonly SignalWaiter _reusableWriterWaiter;
    private int _readerWaiterBusy;
    private int _writerWaiterBusy;

    /// <summary>Creates a bounded single-writer, single-reader cross-thread native buffer channel.</summary>
    /// <param name="capacity">The maximum number of buffered leases allowed in flight in the queue.</param>
    public NativeChannel(int capacity)
        : this(budget: null, requireBudget: false, capacity, singleWriter: true, singleReader: true, NativeMemoryReturn.Reuse)
    {
    }

    /// <summary>Creates a bounded single-writer, single-reader cross-thread native buffer channel with an explicit disposal return policy.</summary>
    /// <param name="capacity">The maximum number of buffered leases allowed in flight in the queue.</param>
    /// <param name="returnMemoryOnDispose">How retained native slabs are released when this channel is disposed.</param>
    public NativeChannel(int capacity, NativeMemoryReturn returnMemoryOnDispose)
        : this(budget: null, requireBudget: false, capacity, singleWriter: true, singleReader: true, returnMemoryOnDispose)
    {
    }

    /// <summary>Creates a bounded cross-thread native buffer channel with explicit concurrency and return options.</summary>
    /// <param name="capacity">The maximum number of buffered leases allowed in flight in the queue.</param>
    /// <param name="singleWriter">Whether at most one producer rents and writes at a time.</param>
    /// <param name="singleReader">Whether at most one consumer reads at a time.</param>
    /// <param name="returnMemoryOnDispose">How retained native slabs are released when this channel is disposed.</param>
    public NativeChannel(
        int capacity,
        bool singleWriter,
        bool singleReader,
        NativeMemoryReturn returnMemoryOnDispose)
        : this(budget: null, requireBudget: false, capacity, singleWriter, singleReader, returnMemoryOnDispose)
    {
    }

    /// <summary>Creates a bounded cross-thread native buffer channel charged to a shared memory budget.</summary>
    /// <param name="budget">The shared native memory budget governing backing slab admissions.</param>
    /// <param name="capacity">The maximum number of buffered leases allowed in flight in the queue.</param>
    public NativeChannel(NativeMemoryBudget budget, int capacity)
        : this(budget, requireBudget: true, capacity, singleWriter: true, singleReader: true, NativeMemoryReturn.Reuse)
    {
    }

    /// <summary>Creates a bounded cross-thread native buffer channel charged to a shared memory budget with explicit concurrency and return options.</summary>
    /// <param name="budget">The shared native memory budget governing backing slab admissions.</param>
    /// <param name="capacity">The maximum number of buffered leases allowed in flight in the queue.</param>
    /// <param name="singleWriter">Whether at most one producer rents and writes at a time.</param>
    /// <param name="singleReader">Whether at most one consumer reads at a time.</param>
    /// <param name="returnMemoryOnDispose">How retained native slabs are released when this channel is disposed.</param>
    public NativeChannel(
        NativeMemoryBudget budget,
        int capacity,
        bool singleWriter,
        bool singleReader,
        NativeMemoryReturn returnMemoryOnDispose)
        : this(budget, requireBudget: true, capacity, singleWriter, singleReader, returnMemoryOnDispose)
    {
    }

    private NativeChannel(
        NativeMemoryBudget? budget,
        bool requireBudget,
        int capacity,
        bool singleWriter,
        bool singleReader,
        NativeMemoryReturn returnMemoryOnDispose)
    {
        if (requireBudget)
        {
            ArgumentNullException.ThrowIfNull(budget);
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        NativeMemoryReturnValidation.Validate(returnMemoryOnDispose, nameof(returnMemoryOnDispose));

        NativeThreadState thread = NativeThreadState.Current;
        Id = NativeOwnerIdentity.Next(thread);
        _budget = budget;
        _returnPolicy = returnMemoryOnDispose;
        _capacity = capacity;
        _singleWriter = singleWriter;
        _spsc = singleWriter && singleReader;
        _maxIdleLargeSlots = Math.Max(8, capacity + 2);

        if (_spsc)
        {
            _ringSlotCount = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
            _ringMask = _ringSlotCount - 1;
            _mpmcPow2 = true;
        }
        else
        {
            _ringSlotCount = capacity;
            _mpmcPow2 = BitOperations.IsPow2((uint)capacity);
            _ringMask = _mpmcPow2 ? capacity - 1 : 0;
        }

        uint desiredReturnCap = (uint)Math.Max(256, Math.Min(1 << 20, (long)capacity * 4));
        _returnRingCap = (int)BitOperations.RoundUpToPowerOf2(desiredReturnCap);
        _returnRingMask = _returnRingCap - 1;

        nuint ctrlBytes = (nuint)sizeof(ControlBlock);
        nuint forwardBytes = checked((nuint)_ringSlotCount * (nuint)sizeof(ForwardSlot));
        nuint returnBytes = checked((nuint)_returnRingCap * (nuint)sizeof(ReturnSlot));
        nuint localStackHeaderBytes = (nuint)(SmallClassCount * sizeof(LocalStack));
        nuint totalMetaBytes = checked(ctrlBytes + forwardBytes + returnBytes + localStackHeaderBytes);

        _guard = NativeFinalizationGuard.Rent(thread, this);
        void* meta = NativeMemory.AlignedAlloc(totalMetaBytes, 128);
        if (meta == null)
        {
            _guard.Release(thread);
            _guard = null;
            throw new NativeAllocationFailedException(totalMetaBytes, OwnerKind, generation: 0, nameof(NativeChannel<T>), NativeOwnerLifecycle.Active);
        }

        NativeMemory.Clear(meta, totalMetaBytes);
        _ctrl = (ControlBlock*)meta;
        _ring = (ForwardSlot*)((byte*)meta + ctrlBytes);
        _returnRing = (ReturnSlot*)((byte*)_ring + forwardBytes);
        _localStacks = (LocalStack*)((byte*)_returnRing + returnBytes);
        _metaArena = new MetaArena
        {
            Arena = (nint)meta,
            LocalStacks = _localStacks,
        };

        if (!_spsc)
        {
            for (int i = 0; i < _ringSlotCount; i++)
            {
                _ring[i].Sequence = (long)i << 1;
            }
        }

        for (int i = 0; i < _returnRingCap; i++)
        {
            _returnRing[i].Sequence = (long)i << 1;
        }

        _reusableReaderWaiter = new SignalWaiter(this, isReader: true, reusable: true);
        _reusableWriterWaiter = new SignalWaiter(this, isReader: false, reusable: true);
    }

    /// <summary>Gets the stable process-local channel identifier.</summary>
    public long Id { get; }

    /// <summary>Gets the maximum number of leases buffered in this channel at one time.</summary>
    public int Capacity => _capacity;

    /// <summary>Gets a value indicating whether this channel has been marked complete for writing.</summary>
    public bool IsCompleted => Volatile.Read(ref _ctrl->Completed) != 0;

    /// <summary>Rents one buffer from this channel's native depot and fills every element with <paramref name="value"/>.</summary>
    /// <param name="length">The element count to rent.</param>
    /// <param name="value">The fill value written to every element.</param>
    /// <returns>A linear lease bound to this channel.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NativeChannelLease<T> Rent(int length, T value)
    {
        NativeChannelLease<T> lease = RentUninitialized(length);
        if (length != 0)
        {
            MemoryMarshal.CreateSpan(ref Unsafe.AsRef<T>((void*)lease._pointer), length).Fill(value);
        }

        return lease;
    }

    /// <summary>Rents one buffer from this channel's native depot without initializing its elements.</summary>
    /// <param name="length">The element count to rent.</param>
    /// <returns>A linear lease bound to this channel.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NativeChannelLease<T> RentUninitialized(int length)
    {
        EnsureNotDisposed(nameof(RentUninitialized));
        ArgumentOutOfRangeException.ThrowIfNegative(length);

        nuint byteLength = NativeChannelMemory.ByteLength(length, Unsafe.SizeOf<T>(), IntPtr.Size);
        if (byteLength == 0)
        {
            return new NativeChannelLease<T>(this, ZeroSentinelPointer, length, ZeroCookie);
        }

        if (byteLength <= MaxSmallSlotBytes)
        {
            int classIdx = byteLength <= 64 ? 0 : 26 - BitOperations.LeadingZeroCount((uint)(byteLength - 1));
            if (_singleWriter)
            {
                LocalStack* stack = _localStacks + classIdx;
                if (stack->Count != 0 && Interlocked.Exchange(ref stack->Gate, 1) == 0)
                {
                    int count = stack->Count;
                    if (count != 0)
                    {
                        int top = count - 1;
                        BufferEntry entry = stack->Entries[top];
                        stack->Count = top;
                        Volatile.Write(ref stack->Gate, 0);
                        return new NativeChannelLease<T>(this, entry.Pointer, length, entry.Cookie);
                    }

                    Volatile.Write(ref stack->Gate, 0);
                }
            }

            return RentSmallSlow(length, classIdx);
        }

        return RentLargeSlow(length, byteLength);
    }

    /// <summary>Attempts to hand off <paramref name="lease"/> into the queue without waiting.</summary>
    /// <param name="lease">The active lease to send; cleared to <see langword="default"/> when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if the lease was enqueued; otherwise <see langword="false"/> while leaving <paramref name="lease"/> active.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWrite(scoped ref NativeChannelLease<T> lease)
    {
        EnsureNotDisposed(nameof(TryWrite));
        if (!ReferenceEquals(lease._channel, this))
        {
            ThrowInvalidLeaseOwner();
        }

        if (TryWriteCore(lease._pointer, lease.Length, lease._cookie, out bool closed, out bool disposed))
        {
            lease = default;
            return true;
        }

        if (disposed)
        {
            ThrowDisposed(nameof(TryWrite));
        }

        _ = closed;
        return false;
    }

    /// <summary>Hands off <paramref name="lease"/> into the queue, waiting if the queue is full.</summary>
    /// <param name="lease">The active lease to send; cleared to <see langword="default"/>.</param>
    /// <param name="cancellationToken">A token that cancels waiting for space.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(scoped ref NativeChannelLease<T> lease, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed(nameof(Write));
        if (!ReferenceEquals(lease._channel, this))
        {
            ThrowInvalidLeaseOwner();
        }

        nint ptr = lease._pointer;
        int len = lease.Length;
        int cookie = lease._cookie;
        lease = default;

        if (!cancellationToken.IsCancellationRequested && TryWriteCore(ptr, len, cookie, out _, out _))
        {
            return;
        }

        WriteSlow(ptr, len, cookie, cancellationToken);
    }

    /// <summary>Asynchronously hands off <paramref name="lease"/> into the queue, waiting if the queue is full.</summary>
    /// <param name="lease">The active lease to send.</param>
    /// <param name="cancellationToken">A token that cancels waiting for space.</param>
    /// <returns>A task that completes once the lease is enqueued.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask WriteAsync(NativeChannelLease<T> lease, CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed(nameof(WriteAsync));
        if (!ReferenceEquals(lease._channel, this))
        {
            ThrowInvalidLeaseOwner();
        }

        nint ptr = lease._pointer;
        int len = lease.Length;
        int cookie = lease._cookie;

        if (cancellationToken.IsCancellationRequested)
        {
            ReturnBuffer(ptr, cookie);
            return ValueTask.FromCanceled(cancellationToken);
        }

        if (TryWriteCore(ptr, len, cookie, out bool closed, out bool disposed))
        {
            return ValueTask.CompletedTask;
        }

        return WriteSpinAndParkAsync(ptr, len, cookie, closed, disposed, cancellationToken);
    }

    /// <summary>[wording: Marks this channel as complete so no further items may be written. On a single-writer, single-reader channel this is the writer's operation: call it from the writer.]</summary>
    /// <returns><see langword="true"/> if this call transitioned the channel to completed; otherwise <see langword="false"/>.</returns>
    public bool TryComplete()
    {
        EnsureNotDisposed(nameof(TryComplete));
        if (_spsc)
        {
            if (Interlocked.CompareExchange(ref _ctrl->Completed, 1, 0) != 0)
            {
                return false;
            }
        }
        else
        {
            long before = Interlocked.Or(ref _ctrl->WriteHead, ClosedBit);
            Volatile.Write(ref _ctrl->Completed, 1);
            if (before < 0)
            {
                return false;
            }
        }

        Thread.MemoryBarrier();
        WakeAllWaiters();
        return true;
    }

    /// <summary>Marks this channel as complete, throwing if it was already completed.</summary>
    public void Complete()
    {
        if (!TryComplete())
        {
            ThrowAlreadyCompleted();
        }
    }

    /// <summary>Attempts to dequeue the next available lease without waiting.</summary>
    /// <param name="lease">Receives the dequeued lease when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if an item was read; otherwise <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryRead(out NativeChannelLease<T> lease)
    {
        EnsureNotDisposed(nameof(TryRead));
        ControlBlock* c = _ctrl;
        if (_spsc)
        {
            long t = c->ReadTail;
            if (t == c->CachedWriteHead)
            {
                c->CachedWriteHead = Volatile.Read(ref c->WriteHead);
                if (t == c->CachedWriteHead)
                {
                    lease = default;
                    return false;
                }
            }

            ForwardSlot* slot = _ring + ((int)t & _ringMask);
            nint ptr = slot->Pointer;
            int len = slot->Length;
            int cookie = slot->Cookie;
            AdvanceSingleReader(c, t);
            if (Volatile.Read(ref c->WriterWaiting) != 0 && !KeepsReadItem(t))
            {
                lease = default;
                ThrowDisposed(nameof(TryRead));
            }

            lease = new NativeChannelLease<T>(this, ptr, len, cookie);
            return true;
        }

        return TryReadMpmc(out lease);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceSingleReader(ControlBlock* c, long t)
    {
        Volatile.Write(ref c->ReadTail, t + 1);
        Thread.MemoryBarrier();
    }

    // A writer waits, or the channel is disposed and its drain may have taken
    // the item just read; false if it did.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool KeepsReadItem(long index)
    {
        WakeWriters();
        if (Volatile.Read(ref _ctrl->Disposed) == 0)
        {
            return true;
        }

        // With the start not yet set, ReadTail is already past the item and
        // Dispose will start after it.
        lock (_depotGate)
        {
            return index < _disposeDrainStart;
        }
    }

    // The two halves of a single reader's commit, for tests to interleave.
    internal void AdvanceReaderForTest() => AdvanceSingleReader(_ctrl, Volatile.Read(ref _ctrl->ReadTail));

    internal bool KeepsReadItemForTest(long index) =>
        Volatile.Read(ref _ctrl->WriterWaiting) == 0 || KeepsReadItem(index);

    /// <summary>Waits synchronously until an item is available to read or the channel completes empty.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns><see langword="true"/> if an item is available to read; <see langword="false"/> if the channel completed with no remaining items.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool WaitToRead(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed(nameof(WaitToRead));
        if (!cancellationToken.IsCancellationRequested && HasReadableItem())
        {
            return true;
        }

        return WaitToReadSlow(cancellationToken);
    }

    /// <summary>Waits asynchronously until an item is available to read or the channel completes empty.</summary>
    /// <param name="cancellationToken">A token that cancels the wait.</param>
    /// <returns>A task resolving to <see langword="true"/> when data can be read, or <see langword="false"/> when completed and drained.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
    {
        EnsureNotDisposed(nameof(WaitToReadAsync));
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        if (HasReadableItem())
        {
            return new ValueTask<bool>(true);
        }

        return WaitToReadSpinAndParkAsync(cancellationToken);
    }

    /// <summary>Releases all idle retained slabs back to native memory.</summary>
    /// <returns>The number of native backing bytes released.</returns>
    public nuint TrimRetainedMemory() => TrimRetainedMemoryByBytes(nuint.MaxValue);

    /// <summary>Releases idle retained slabs back to native memory up to <paramref name="bytesToRelease"/>.</summary>
    /// <param name="bytesToRelease">The target byte budget to release.</param>
    /// <returns>The number of native backing bytes released.</returns>
    public nuint TrimRetainedMemoryByBytes(nuint bytesToRelease)
    {
        EnsureNotDisposed(nameof(TrimRetainedMemoryByBytes));
        if (bytesToRelease == 0)
        {
            return 0;
        }

        nuint released = 0;
        lock (_depotGate)
        {
            EnsureNotDisposed(nameof(TrimRetainedMemoryByBytes));
            DrainReturnsUnderLock();
            FlushLocalStacksToDepotUnderLock();

            while (_largeIdleCount > 0 && released < bytesToRelease)
            {
                int slotIdx = _largeIdleIndices[--_largeIdleCount];
                ref LargeSlot slot = ref _largeSlots[slotIdx];
                if (slot.Pointer != 0)
                {
                    nuint bytes = slot.BackingBytes;
                    FreeBackingBlock((void*)slot.Pointer, bytes, slot.MetricsEpoch, slot.Ordinal, allowKeep: false);
                    slot = default;
                    released += bytes;
                }
            }

            if (released < bytesToRelease && _superSlabCount > 0)
            {
                for (int s = 0; s < _superSlabCount && released < bytesToRelease; s++)
                {
                    ref SuperSlab slab = ref _superSlabs[s];
                    if (slab.Pointer != 0 && slab.CarvedSlots > 0 && slab.DepotIdleSlots == slab.CarvedSlots)
                    {
                        PurgeSuperSlabEntriesUnderLock(s);
                        nuint bytes = slab.BackingBytes;
                        FreeBackingBlock((void*)slab.Pointer, bytes, slab.MetricsEpoch, slab.Ordinal, allowKeep: false);
                        slab = default;
                        if (_activeSuperSlab == s)
                        {
                            _activeSuperSlab = -1;
                        }

                        released += bytes;
                    }
                }
            }
        }

        return released;
    }

    /// <summary>[wording: Closes this channel and wakes blocked operations. Leases held elsewhere stay valid, and their memory is released when they are disposed.]</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _ctrl->Disposed, 1, 0) != 0)
        {
            return;
        }

        Thread.MemoryBarrier();
        WakeAllWaiters();

        // Both waiting flags now stay set, and every write and read does a full
        // fence between moving its cursor and reading its flag. So either the
        // code below sees the operation's cursor, or the operation sees the
        // flag and takes its slow path.
        Thread.MemoryBarrier();
        lock (_depotGate)
        {
            FlushLocalStacksToDepotUnderLock();
            DrainReturnsUnderLock();
            if (_spsc)
            {
                StartSingleDrainUnderLock();
            }

            DrainQueueUnderLock();
            ReleaseIdleStorageUnderLock();
        }

        GC.KeepAlive(_metaArena);
    }

    // Runs for a channel nothing refers to, disposed or not: whatever is still
    // allocated was dropped with it.
    void INativeFinalizationTarget.FinalizeNativeStorage()
    {
        Volatile.Write(ref _ctrl->Disposed, 1);
        ReleaseAllNativeStorage();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWriteCore(nint ptr, int len, int cookie, out bool closed, out bool disposed)
    {
        ControlBlock* c = _ctrl;
        if (Volatile.Read(ref c->Disposed) != 0)
        {
            closed = false;
            disposed = true;
            return false;
        }

        if (Volatile.Read(ref c->Completed) != 0)
        {
            closed = true;
            disposed = false;
            return false;
        }

        if (_spsc)
        {
            long h = c->WriteHead;
            if (h - c->CachedReadTail >= _capacity)
            {
                c->CachedReadTail = Volatile.Read(ref c->ReadTail);
                if (h - c->CachedReadTail >= _capacity)
                {
                    closed = false;
                    disposed = false;
                    return false;
                }
            }

            PublishSingle(c, h, ptr, len, cookie);
            closed = false;
            disposed = false;
            return true;
        }

        return TryWriteMpmc(ptr, len, cookie, out closed, out disposed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryWriteMpmc(nint ptr, int len, int cookie, out bool closed, out bool disposed)
    {
        ControlBlock* c = _ctrl;
        long pos = Volatile.Read(ref c->WriteHead);
        while (true)
        {
            if (Volatile.Read(ref c->Disposed) != 0)
            {
                closed = false;
                disposed = true;
                return false;
            }

            if (pos < 0)
            {
                closed = true;
                disposed = false;
                return false;
            }

            int idx = _mpmcPow2 ? ((int)pos & _ringMask) : (int)((ulong)pos % (uint)_ringSlotCount);
            ForwardSlot* slot = _ring + idx;
            long seq = Volatile.Read(ref slot->Sequence);
            long diff = seq - (pos << 1);
            if (diff == 0)
            {
                if (Interlocked.CompareExchange(ref c->WriteHead, pos + 1, pos) == pos)
                {
                    PublishClaimed(c, slot, pos, ptr, len, cookie);
                    closed = false;
                    disposed = false;
                    return true;
                }

                pos = Volatile.Read(ref c->WriteHead);
            }
            else if (diff < 0)
            {
                closed = false;
                disposed = false;
                return false;
            }
            else
            {
                pos = Volatile.Read(ref c->WriteHead);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishSingle(ControlBlock* c, long h, nint ptr, int len, int cookie)
    {
        ForwardSlot* slot = _ring + ((int)h & _ringMask);
        slot->Pointer = ptr;
        slot->Length = len;
        slot->Cookie = cookie;
        Volatile.Write(ref c->WriteHead, h + 1);
        Thread.MemoryBarrier();
        if (Volatile.Read(ref c->ReaderWaiting) != 0)
        {
            AfterPublishWhileWaiting();
        }
    }

    // Publishes into a single-writer, single-reader ring as a writer does once
    // it has passed its checks.
    internal void PublishSingleForTest(NativeChannelLease<T> lease) =>
        PublishSingle(_ctrl, _ctrl->WriteHead, lease._pointer, lease.Length, lease._cookie);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PublishClaimed(ControlBlock* c, ForwardSlot* slot, long pos, nint ptr, int len, int cookie)
    {
        slot->Pointer = ptr;
        slot->Length = len;
        slot->Cookie = cookie;
        Volatile.Write(ref slot->Sequence, (pos << 1) | 1);
        Thread.MemoryBarrier();
        if (Volatile.Read(ref c->ReaderWaiting) != 0)
        {
            AfterPublishWhileWaiting();
        }
    }

    // Claims the next slot of a multi-writer ring as a writer does and returns
    // the publication that the writer runs next.
    internal Action ClaimWriteForTest(NativeChannelLease<T> lease)
    {
        long pos = Interlocked.Increment(ref _ctrl->WriteHead) - 1;
        nint ptr = lease._pointer;
        int len = lease.Length;
        int cookie = lease._cookie;
        return () => PublishClaimed(_ctrl, _ring + (int)((ulong)pos % (uint)_ringSlotCount), pos, ptr, len, cookie);
    }

    // A reader waits, or the channel is disposed and the item just published
    // may have no reader left.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AfterPublishWhileWaiting()
    {
        WakeReaders();
        if (Volatile.Read(ref _ctrl->Disposed) != 0)
        {
            lock (_depotGate)
            {
                // Before Dispose has set the start of a single ring's drain
                // there is nothing to do: that drain runs later under this gate
                // and sees this write.
                if (!_spsc || _disposeDrainStart != long.MaxValue)
                {
                    DrainQueueUnderLock();
                    ReleaseIdleStorageUnderLock();
                }
            }
        }
    }

    // Decides where the drain of a single ring starts, without moving ReadTail.
    // Disposed is set and fenced, so ReadTail ends at its value s or at s + 1,
    // and a write reaches at most s + capacity: slot s alone can be refilled,
    // and only once ReadTail is s + 1. So if ReadTail is still s after the slot
    // was copied, the copy is item s.
    private void StartSingleDrainUnderLock()
    {
        ControlBlock* c = _ctrl;
        long tail = Volatile.Read(ref c->ReadTail);
        if (tail == Volatile.Read(ref c->WriteHead))
        {
            _disposeDrainStart = tail;
            _disposeDrainNext = tail;
            return;
        }

        ForwardSlot* slot = _ring + ((int)tail & _ringMask);
        nint ptr = slot->Pointer;
        int cookie = slot->Cookie;
        DrainCopiedForTest?.Invoke();
        Thread.MemoryBarrier();
        if (Volatile.Read(ref c->ReadTail) == tail)
        {
            if (cookie >= 0)
            {
                AcceptReturnedSlotUnderLock(ptr, cookie);
            }

            _disposeDrainStart = tail;
        }
        else
        {
            _disposeDrainStart = tail + 1;
        }

        _disposeDrainNext = tail + 1;
    }

    // Returns the items queued in a disposed channel. A multi ring's are taken
    // as a reader does but waking nobody: a thread that holds _waitGate may be
    // waiting for _depotGate, and Dispose has already woken every waiter.
    private void DrainQueueUnderLock()
    {
        if (_spsc)
        {
            long head = Volatile.Read(ref _ctrl->WriteHead);
            for (; _disposeDrainNext < head; _disposeDrainNext++)
            {
                ForwardSlot* slot = _ring + ((int)_disposeDrainNext & _ringMask);
                if (slot->Cookie >= 0)
                {
                    AcceptReturnedSlotUnderLock(slot->Pointer, slot->Cookie);
                }
            }

            return;
        }

        while (TryDequeueMpmc(_ctrl, out nint ptr, out _, out int cookie))
        {
            if (cookie >= 0)
            {
                AcceptReturnedSlotUnderLock(ptr, cookie);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryReadMpmc(out NativeChannelLease<T> lease)
    {
        ControlBlock* c = _ctrl;
        if (!TryDequeueMpmc(c, out nint ptr, out int len, out int cookie))
        {
            lease = default;
            return false;
        }

        Thread.MemoryBarrier();
        if (Volatile.Read(ref c->WriterWaiting) != 0)
        {
            WakeWriters();
        }

        lease = new NativeChannelLease<T>(this, ptr, len, cookie);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryDequeueMpmc(ControlBlock* c, out nint ptr, out int len, out int cookie)
    {
        long pos = Volatile.Read(ref c->ReadTail);
        while (true)
        {
            int idx = _mpmcPow2 ? ((int)pos & _ringMask) : (int)((ulong)pos % (uint)_ringSlotCount);
            ForwardSlot* slot = _ring + idx;
            long seq = Volatile.Read(ref slot->Sequence);
            long diff = seq - ((pos << 1) | 1);
            if (diff == 0)
            {
                if (Interlocked.CompareExchange(ref c->ReadTail, pos + 1, pos) == pos)
                {
                    ptr = slot->Pointer;
                    len = slot->Length;
                    cookie = slot->Cookie;
                    Volatile.Write(ref slot->Sequence, (pos + _ringSlotCount) << 1);
                    return true;
                }

                pos = Volatile.Read(ref c->ReadTail);
            }
            else if (diff < 0)
            {
                ptr = 0;
                len = 0;
                cookie = 0;
                return false;
            }
            else
            {
                pos = Volatile.Read(ref c->ReadTail);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasReadableItem()
    {
        ControlBlock* c = _ctrl;
        if (_spsc)
        {
            long t = c->ReadTail;
            return t != c->CachedWriteHead || t != (c->CachedWriteHead = Volatile.Read(ref c->WriteHead));
        }

        long pos = Volatile.Read(ref c->ReadTail);
        int idx = _mpmcPow2 ? ((int)pos & _ringMask) : (int)((ulong)pos % (uint)_ringSlotCount);
        return Volatile.Read(ref _ring[idx].Sequence) == ((pos << 1) | 1);
    }

    // Whether completion decides a reader's wait, and if so whether an item is
    // readable. A multi ring is finished only when every claimed slot was read:
    // an item claimed before TryComplete and not yet published is waited for.
    private bool TryGetCompletedState(out bool readable)
    {
        ControlBlock* c = _ctrl;
        if (_spsc)
        {
            bool completed = Volatile.Read(ref c->Completed) != 0;
            readable = completed && HasReadableItem();
            return completed;
        }

        long head = Volatile.Read(ref c->WriteHead);
        if (head >= 0)
        {
            readable = false;
            return false;
        }

        readable = HasReadableItem();
        return readable || Volatile.Read(ref c->ReadTail) == (head & ~ClosedBit);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteSlow(nint ptr, int len, int cookie, CancellationToken cancellationToken)
    {
        bool committed = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            SpinWait sw = default;
            while (sw.Count < SpinIterations)
            {
                if (TryWriteCore(ptr, len, cookie, out bool closed, out bool disposed))
                {
                    committed = true;
                    return;
                }

                if (disposed)
                {
                    ThrowDisposed(nameof(Write));
                }

                if (closed)
                {
                    ThrowClosed();
                }

                cancellationToken.ThrowIfCancellationRequested();
                sw.SpinOnce(sleep1Threshold: -1);
            }

            CancellationTokenRegistration ctr = default;
            bool registered = false;
            try
            {
                lock (_waitGate)
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (TryWriteCore(ptr, len, cookie, out bool closed, out bool disposed))
                        {
                            committed = true;
                            return;
                        }

                        if (disposed)
                        {
                            ThrowDisposed(nameof(Write));
                        }

                        if (closed)
                        {
                            ThrowClosed();
                        }

                        if (!registered && cancellationToken.CanBeCanceled)
                        {
                            registered = true;
                            ctr = cancellationToken.UnsafeRegister(
                                static state =>
                                {
                                    object gate = state ?? throw new InvalidOperationException("A cancellation registration carries its wait gate.");
                                    lock (gate)
                                    {
                                        Monitor.PulseAll(gate);
                                    }
                                },
                                _waitGate);
                        }

                        _syncWriterWaiters++;
                        Volatile.Write(ref _ctrl->WriterWaiting, 1);
                        Thread.MemoryBarrier();
                        try
                        {
                            if (TryWriteCore(ptr, len, cookie, out closed, out disposed))
                            {
                                committed = true;
                                return;
                            }

                            if (disposed)
                            {
                                ThrowDisposed(nameof(Write));
                            }

                            if (closed)
                            {
                                ThrowClosed();
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            _ = Monitor.Wait(_waitGate);
                        }
                        finally
                        {
                            _syncWriterWaiters--;
                            UpdateWriterWaitingFlagUnderLock();
                        }
                    }
                }
            }
            finally
            {
                if (registered)
                {
                    ctr.Dispose();
                }
            }
        }
        finally
        {
            if (!committed)
            {
                ReturnBuffer(ptr, cookie);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask WriteSpinAndParkAsync(nint ptr, int len, int cookie, bool closed, bool disposed, CancellationToken cancellationToken)
    {
        if (disposed)
        {
            ReturnBuffer(ptr, cookie);
            return ValueTask.FromException(CreateDisposedException(nameof(WriteAsync)));
        }

        if (closed)
        {
            ReturnBuffer(ptr, cookie);
            return ValueTask.FromException(CreateClosedException());
        }

        SpinWait sw = default;
        while (sw.Count < SpinIterations)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                ReturnBuffer(ptr, cookie);
                return ValueTask.FromCanceled(cancellationToken);
            }

            sw.SpinOnce(sleep1Threshold: -1);
            if (TryWriteCore(ptr, len, cookie, out closed, out disposed))
            {
                return ValueTask.CompletedTask;
            }

            if (disposed)
            {
                ReturnBuffer(ptr, cookie);
                return ValueTask.FromException(CreateDisposedException(nameof(WriteAsync)));
            }

            if (closed)
            {
                ReturnBuffer(ptr, cookie);
                return ValueTask.FromException(CreateClosedException());
            }
        }

        return NativeChannelAsyncPark.WriteParkCoreAsync(this, ptr, len, cookie, cancellationToken);
    }

    internal bool TryPrepareWriteWait(nint ptr, int len, int cookie, CancellationToken cancellationToken, out ValueTask<bool> waitTask)
    {
        lock (_waitGate)
        {
            if (TryWriteCore(ptr, len, cookie, out bool closed, out bool disposed))
            {
                waitTask = default;
                return true;
            }

            if (disposed)
            {
                ThrowDisposed(nameof(WriteAsync));
            }

            if (closed)
            {
                ThrowClosed();
            }

            SignalWaiter waiter = RentWaiterUnderLock(isReader: false);
            EnqueueAsyncWriterUnderLock(waiter);
            waiter.RegisterCancellation(cancellationToken);
            Volatile.Write(ref _ctrl->WriterWaiting, 1);
            Thread.MemoryBarrier();

            if (Volatile.Read(ref _ctrl->Disposed) != 0 || Volatile.Read(ref _ctrl->Completed) != 0 || HasWritableSpace())
            {
                WakeWritersUnderLock(out SignalWaiter? list);
                CompleteWaiterList(list);
            }

            waitTask = new ValueTask<bool>(waiter, waiter.Version);
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool HasWritableSpace()
    {
        ControlBlock* c = _ctrl;
        if (_spsc)
        {
            return c->WriteHead - Volatile.Read(ref c->ReadTail) < _capacity;
        }

        long pos = Volatile.Read(ref c->WriteHead) & ~ClosedBit;
        int idx = _mpmcPow2 ? ((int)pos & _ringMask) : (int)((ulong)pos % (uint)_ringSlotCount);
        return Volatile.Read(ref _ring[idx].Sequence) == (pos << 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WaitToReadSlow(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        SpinWait sw = default;
        while (sw.Count < SpinIterations)
        {
            EnsureNotDisposed(nameof(WaitToRead));
            if (HasReadableItem())
            {
                return true;
            }

            if (TryGetCompletedState(out bool readable))
            {
                return readable;
            }

            cancellationToken.ThrowIfCancellationRequested();
            sw.SpinOnce(sleep1Threshold: -1);
        }

        CancellationTokenRegistration ctr = default;
        bool registered = false;
        try
        {
            lock (_waitGate)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureNotDisposed(nameof(WaitToRead));

                    if (HasReadableItem())
                    {
                        return true;
                    }

                    if (TryGetCompletedState(out bool readable))
                    {
                        return readable;
                    }

                    if (!registered && cancellationToken.CanBeCanceled)
                    {
                        registered = true;
                        ctr = cancellationToken.UnsafeRegister(
                            static state =>
                            {
                                object gate = state ?? throw new InvalidOperationException("A cancellation registration carries its wait gate.");
                                lock (gate)
                                {
                                    Monitor.PulseAll(gate);
                                }
                            },
                            _waitGate);
                    }

                    _syncReaderWaiters++;
                    Volatile.Write(ref _ctrl->ReaderWaiting, 1);
                    Thread.MemoryBarrier();
                    try
                    {
                        EnsureNotDisposed(nameof(WaitToRead));
                        if (HasReadableItem())
                        {
                            return true;
                        }

                        if (TryGetCompletedState(out readable))
                        {
                            return readable;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        _ = Monitor.Wait(_waitGate);
                    }
                    finally
                    {
                        _syncReaderWaiters--;
                        UpdateReaderWaitingFlagUnderLock();
                    }
                }
            }
        }
        finally
        {
            if (registered)
            {
                ctr.Dispose();
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ValueTask<bool> WaitToReadSpinAndParkAsync(CancellationToken cancellationToken)
    {
        if (TryGetCompletedState(out bool readable))
        {
            return new ValueTask<bool>(readable);
        }

        SpinWait sw = default;
        while (sw.Count < SpinIterations)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<bool>(cancellationToken);
            }

            sw.SpinOnce(sleep1Threshold: -1);
            if (Volatile.Read(ref _ctrl->Disposed) != 0)
            {
                return ValueTask.FromException<bool>(CreateDisposedException(nameof(WaitToReadAsync)));
            }

            if (HasReadableItem())
            {
                return new ValueTask<bool>(true);
            }

            if (TryGetCompletedState(out readable))
            {
                return new ValueTask<bool>(readable);
            }
        }

        return NativeChannelAsyncPark.WaitToReadParkCoreAsync(this, cancellationToken);
    }

    internal bool TryPrepareReadWait(CancellationToken cancellationToken, out bool result, out ValueTask<bool> waitTask)
    {
        EnsureNotDisposed(nameof(WaitToReadAsync));
        lock (_waitGate)
        {
            EnsureNotDisposed(nameof(WaitToReadAsync));
            if (HasReadableItem())
            {
                result = true;
                waitTask = default;
                return true;
            }

            if (TryGetCompletedState(out bool readable))
            {
                result = readable;
                waitTask = default;
                return true;
            }

            SignalWaiter waiter = RentWaiterUnderLock(isReader: true);
            EnqueueAsyncReaderUnderLock(waiter);
            waiter.RegisterCancellation(cancellationToken);
            Volatile.Write(ref _ctrl->ReaderWaiting, 1);
            Thread.MemoryBarrier();

            if (Volatile.Read(ref _ctrl->Disposed) != 0 || TryGetCompletedState(out _) || HasReadableItem())
            {
                WakeReadersUnderLock(out SignalWaiter? list);
                CompleteWaiterList(list);
            }

            result = false;
            waitTask = new ValueTask<bool>(waiter, waiter.Version);
            return false;
        }
    }

    private SignalWaiter RentWaiterUnderLock(bool isReader)
    {
        SignalWaiter waiter;
        if (isReader)
        {
            if (Interlocked.CompareExchange(ref _readerWaiterBusy, 1, 0) == 0)
            {
                waiter = _reusableReaderWaiter;
            }
            else
            {
                waiter = new SignalWaiter(this, isReader: true, reusable: false);
            }
        }
        else
        {
            if (Interlocked.CompareExchange(ref _writerWaiterBusy, 1, 0) == 0)
            {
                waiter = _reusableWriterWaiter;
            }
            else
            {
                waiter = new SignalWaiter(this, isReader: false, reusable: false);
            }
        }

        waiter.Arm();
        return waiter;
    }

    private void RecycleWaiter(bool isReader)
    {
        if (isReader)
        {
            Volatile.Write(ref _readerWaiterBusy, 0);
        }
        else
        {
            Volatile.Write(ref _writerWaiterBusy, 0);
        }
    }

    private void EnqueueAsyncReaderUnderLock(SignalWaiter waiter)
    {
        lock (_queueGate)
        {
            if (_asyncReaderTail is null)
            {
                _asyncReaderHead = waiter;
                _asyncReaderTail = waiter;
            }
            else
            {
                _asyncReaderTail.Next = waiter;
                _asyncReaderTail = waiter;
            }
        }
    }

    private void EnqueueAsyncWriterUnderLock(SignalWaiter waiter)
    {
        lock (_queueGate)
        {
            if (_asyncWriterTail is null)
            {
                _asyncWriterHead = waiter;
                _asyncWriterTail = waiter;
            }
            else
            {
                _asyncWriterTail.Next = waiter;
                _asyncWriterTail = waiter;
            }
        }
    }

    // The waiting flag may stay set after this; the next wake recomputes it.
    private bool RemoveCanceledWaiter(SignalWaiter target, bool isReader)
    {
        lock (_queueGate)
        {
            return isReader
                ? RemoveFromQueue(ref _asyncReaderHead, ref _asyncReaderTail, target)
                : RemoveFromQueue(ref _asyncWriterHead, ref _asyncWriterTail, target);
        }
    }

    private static bool RemoveFromQueue(ref SignalWaiter? head, ref SignalWaiter? tail, SignalWaiter target)
    {
        SignalWaiter? prev = null;
        SignalWaiter? cur = head;
        while (cur is not null)
        {
            if (ReferenceEquals(cur, target))
            {
                if (prev is null)
                {
                    head = cur.Next;
                }
                else
                {
                    prev.Next = cur.Next;
                }

                if (ReferenceEquals(tail, cur))
                {
                    tail = prev;
                }

                cur.Next = null;
                return true;
            }

            prev = cur;
            cur = cur.Next;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WakeReaders()
    {
        SignalWaiter? readers;
        lock (_waitGate)
        {
            WakeReadersUnderLock(out readers);
        }

        CompleteWaiterList(readers);
    }

    private void WakeReadersUnderLock(out SignalWaiter? readers)
    {
        if (_syncReaderWaiters > 0)
        {
            Monitor.PulseAll(_waitGate);
        }

        lock (_queueGate)
        {
            readers = _asyncReaderHead;
            _asyncReaderHead = null;
            _asyncReaderTail = null;
        }

        UpdateReaderWaitingFlagUnderLock();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WakeWriters()
    {
        SignalWaiter? writers;
        lock (_waitGate)
        {
            WakeWritersUnderLock(out writers);
        }

        CompleteWaiterList(writers);
    }

    private void WakeWritersUnderLock(out SignalWaiter? writers)
    {
        if (_syncWriterWaiters > 0)
        {
            Monitor.PulseAll(_waitGate);
        }

        lock (_queueGate)
        {
            writers = _asyncWriterHead;
            _asyncWriterHead = null;
            _asyncWriterTail = null;
        }

        UpdateWriterWaitingFlagUnderLock();
    }

    // Takes the async writers off their queue as a wake does and returns the
    // completion that the wake runs next.
    internal Action DetachAsyncWritersForTest()
    {
        SignalWaiter? writers;
        lock (_waitGate)
        {
            WakeWritersUnderLock(out writers);
        }

        return () => CompleteWaiterList(writers);
    }

    private void WakeAllWaiters()
    {
        SignalWaiter? readers;
        SignalWaiter? writers;
        lock (_waitGate)
        {
            WakeReadersUnderLock(out readers);
            WakeWritersUnderLock(out writers);
        }

        CompleteWaiterList(readers);
        CompleteWaiterList(writers);
    }

    private static void CompleteWaiterList(SignalWaiter? cur)
    {
        while (cur is not null)
        {
            SignalWaiter? next = cur.Next;
            cur.Next = null;
            cur.TryWake();
            cur = next;
        }
    }

    private void UpdateReaderWaitingFlagUnderLock() =>
        Volatile.Write(ref _ctrl->ReaderWaiting, (_syncReaderWaiters > 0 || _asyncReaderHead is not null || Volatile.Read(ref _ctrl->Disposed) != 0) ? 1 : 0);

    private void UpdateWriterWaitingFlagUnderLock() =>
        Volatile.Write(ref _ctrl->WriterWaiting, (_syncWriterWaiters > 0 || _asyncWriterHead is not null || Volatile.Read(ref _ctrl->Disposed) != 0) ? 1 : 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ReturnBuffer(nint pointer, int cookie)
    {
        if (cookie < 0 || Volatile.Read(ref _ctrl->Disposed) != 0)
        {
            ReturnAfterDispose(pointer, cookie);
            return;
        }

        // A return that passes the check above and publishes after Dispose has
        // drained the ring stays there until a later return or finalization.
        ControlBlock* c = _ctrl;
        long pos = Volatile.Read(ref c->ReturnHead);
        while (true)
        {
            ReturnSlot* slot = _returnRing + ((int)pos & _returnRingMask);
            long seq = Volatile.Read(ref slot->Sequence);
            long diff = seq - (pos << 1);
            if (diff == 0)
            {
                if (Interlocked.CompareExchange(ref c->ReturnHead, pos + 1, pos) == pos)
                {
                    slot->Pointer = pointer;
                    slot->Cookie = cookie;
                    Volatile.Write(ref slot->Sequence, (pos << 1) | 1);
                    return;
                }

                pos = Volatile.Read(ref c->ReturnHead);
            }
            else if (diff < 0)
            {
                PushOverflowReturn(pointer, cookie);
                return;
            }
            else
            {
                pos = Volatile.Read(ref c->ReturnHead);
            }
        }
    }

    // A zero-length lease owns nothing. Any other return to a disposed channel
    // frees whatever it leaves idle.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnAfterDispose(nint pointer, int cookie)
    {
        if (cookie < 0)
        {
            return;
        }

        lock (_depotGate)
        {
            ReturnToDisposedUnderLock(pointer, cookie);
        }
    }

    private void ReturnToDisposedUnderLock(nint pointer, int cookie)
    {
        DrainReturnsUnderLock();
        AcceptReturnedSlotUnderLock(pointer, cookie);
        ReleaseIdleStorageUnderLock();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PushOverflowReturn(nint pointer, int cookie)
    {
        lock (_depotGate)
        {
            if (Volatile.Read(ref _ctrl->Disposed) != 0)
            {
                ReturnToDisposedUnderLock(pointer, cookie);
                return;
            }

            BufferEntry[]? arr = _overflowReturns;
            if (arr is null)
            {
                arr = new BufferEntry[64];
                _overflowReturns = arr;
            }
            else if (_overflowCount == arr.Length)
            {
                Array.Resize(ref arr, arr.Length * 2);
                _overflowReturns = arr;
            }

            arr[_overflowCount++] = new BufferEntry(pointer, cookie);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeChannelLease<T> RentSmallSlow(int length, int classIdx)
    {
        lock (_depotGate)
        {
            EnsureNotDisposed(nameof(RentUninitialized));
            DrainReturnsUnderLock();

            List<BufferEntry>? depotList = _depotSmallStacks[classIdx];
            if (depotList is { Count: > 0 })
            {
                if (_singleWriter)
                {
                    LocalStack* stack = _localStacks + classIdx;
                    int moveCount = Math.Min(depotList.Count, 64);
                    int startIdx = depotList.Count - moveCount;
                    int keepInLocal = moveCount - 1;
                    if (keepInLocal > 0 && Interlocked.Exchange(ref stack->Gate, 1) == 0)
                    {
                        try
                        {
                            EnsureLocalStackCapacity(stack, keepInLocal);
                            for (int i = 0; i < keepInLocal; i++)
                            {
                                BufferEntry moved = depotList[startIdx + i];
                                _superSlabs[moved.Cookie >> 4].DepotIdleSlots--;
                                stack->Entries[stack->Count++] = moved;
                            }
                        }
                        finally
                        {
                            Volatile.Write(ref stack->Gate, 0);
                        }
                    }
                    else
                    {
                        moveCount = 1;
                        startIdx = depotList.Count - 1;
                    }

                    BufferEntry newest = depotList[depotList.Count - 1];
                    _superSlabs[newest.Cookie >> 4].DepotIdleSlots--;
                    depotList.RemoveRange(startIdx, moveCount);
                    return new NativeChannelLease<T>(this, newest.Pointer, length, newest.Cookie);
                }

                int last = depotList.Count - 1;
                BufferEntry entry = depotList[last];
                depotList.RemoveAt(last);
                _superSlabs[entry.Cookie >> 4].DepotIdleSlots--;
                return new NativeChannelLease<T>(this, entry.Pointer, length, entry.Cookie);
            }

            nuint slotBytes = 64u << classIdx;
            nint carved = CarveFromSuperSlabUnderLock(slotBytes, classIdx, out int cookie);
            return new NativeChannelLease<T>(this, carved, length, cookie);
        }
    }

    private static void EnsureLocalStackCapacity(LocalStack* stack, int additional)
    {
        int needed = stack->Count + additional;
        if (needed <= stack->Capacity)
        {
            return;
        }

        int newCap = Math.Max(128, Math.Max(stack->Capacity * 2, (int)BitOperations.RoundUpToPowerOf2((uint)needed)));
        nuint bytes = checked((nuint)newCap * (nuint)sizeof(BufferEntry));
        void* mem = stack->Entries == null
            ? NativeMemory.AlignedAlloc(bytes, 64)
            : NativeMemory.AlignedRealloc(stack->Entries, bytes, 64);
        if (mem == null)
        {
            throw new NativeAllocationFailedException(bytes, OwnerKind, generation: 0, nameof(RentUninitialized), NativeOwnerLifecycle.Active);
        }

        stack->Entries = (BufferEntry*)mem;
        stack->Capacity = newCap;
    }

    private nint CarveFromSuperSlabUnderLock(nuint slotBytes, int classIdx, out int cookie)
    {
        if (_activeSuperSlab >= 0)
        {
            ref SuperSlab cur = ref _superSlabs[_activeSuperSlab];
            nuint offset = cur.BumpOffset;
            if (offset + slotBytes <= cur.BackingBytes)
            {
                cur.BumpOffset = offset + slotBytes;
                cur.CarvedSlots++;
                cookie = (_activeSuperSlab << 4) | classIdx;
                return cur.Pointer + (nint)offset;
            }
        }

        nuint preferredBytes = SuperSlabBytes;
        nuint minBytes = slotBytes;
        void* block = AllocateBackingBlock(preferredBytes, minBytes, nameof(RentUninitialized), out nuint actualBytes, out long epoch, out long ordinal);

        int slabIndex = _superSlabCount;
        if (slabIndex == _superSlabs.Length)
        {
            Array.Resize(ref _superSlabs, slabIndex == 0 ? 4 : slabIndex * 2);
        }

        _superSlabCount = slabIndex + 1;
        _superSlabs[slabIndex] = new SuperSlab
        {
            Pointer = (nint)block,
            BackingBytes = actualBytes,
            BumpOffset = slotBytes,
            CarvedSlots = 1,
            DepotIdleSlots = 0,
            MetricsEpoch = epoch,
            Ordinal = ordinal,
        };
        _activeSuperSlab = slabIndex;
        cookie = (slabIndex << 4) | classIdx;
        return (nint)block;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeChannelLease<T> RentLargeSlow(int length, nuint byteLength)
    {
        lock (_depotGate)
        {
            EnsureNotDisposed(nameof(RentUninitialized));
            DrainReturnsUnderLock();

            for (int i = _largeIdleCount - 1; i >= 0; i--)
            {
                int idx = _largeIdleIndices[i];
                ref LargeSlot candidate = ref _largeSlots[idx];
                if (candidate.BackingBytes >= byteLength && candidate.BackingBytes <= checked(byteLength * 2))
                {
                    candidate.Free = false;
                    int tail = --_largeIdleCount - i;
                    if (tail > 0)
                    {
                        Array.Copy(_largeIdleIndices, i + 1, _largeIdleIndices, i, tail);
                    }

                    return new NativeChannelLease<T>(this, candidate.Pointer, length, LargeCookieBit | idx);
                }
            }

            nuint preferredBytes = byteLength <= 64 * 1024 * 1024
                ? BitOperations.RoundUpToPowerOf2(byteLength)
                : (byteLength + 4095u) & ~(nuint)4095;
            nuint minBytes = (byteLength + 63u) & ~(nuint)63;
            void* block = AllocateBackingBlock(preferredBytes, minBytes, nameof(RentUninitialized), out nuint actualBytes, out long epoch, out long ordinal);

            int slotIndex = -1;
            for (int i = 0; i < _largeSlotCount; i++)
            {
                if (_largeSlots[i].Pointer == 0)
                {
                    slotIndex = i;
                    break;
                }
            }

            if (slotIndex < 0)
            {
                slotIndex = _largeSlotCount;
                if (slotIndex == _largeSlots.Length)
                {
                    Array.Resize(ref _largeSlots, slotIndex == 0 ? 8 : slotIndex * 2);
                }

                _largeSlotCount = slotIndex + 1;
            }

            _largeSlots[slotIndex] = new LargeSlot
            {
                Pointer = (nint)block,
                BackingBytes = actualBytes,
                MetricsEpoch = epoch,
                Ordinal = ordinal,
                Free = false,
            };
            return new NativeChannelLease<T>(this, (nint)block, length, LargeCookieBit | slotIndex);
        }
    }

    private void DrainReturnsUnderLock()
    {
        ControlBlock* c = _ctrl;
        long tail = c->ReturnTail;
        while (true)
        {
            ReturnSlot* slot = _returnRing + ((int)tail & _returnRingMask);
            long seq = Volatile.Read(ref slot->Sequence);
            if (seq != ((tail << 1) | 1))
            {
                break;
            }

            nint ptr = slot->Pointer;
            int cookie = slot->Cookie;
            Volatile.Write(ref slot->Sequence, (tail + _returnRingCap) << 1);
            tail++;
            AcceptReturnedSlotUnderLock(ptr, cookie);
        }

        c->ReturnTail = tail;

        if (_overflowCount > 0 && _overflowReturns is not null)
        {
            foreach (ref readonly BufferEntry entry in _overflowReturns.AsSpan(0, _overflowCount))
            {
                AcceptReturnedSlotUnderLock(entry.Pointer, entry.Cookie);
            }

            _overflowCount = 0;
        }
    }

    private void FlushLocalStacksToDepotUnderLock()
    {
        if (!_singleWriter)
        {
            return;
        }

        for (int c = 0; c < SmallClassCount; c++)
        {
            LocalStack* stack = _localStacks + c;
            if (Volatile.Read(ref stack->Count) == 0)
            {
                continue;
            }

            SpinWait spin = default;
            while (Interlocked.Exchange(ref stack->Gate, 1) != 0)
            {
                spin.SpinOnce();
            }

            int count = stack->Count;
            for (int i = 0; i < count; i++)
            {
                BufferEntry entry = stack->Entries[i];
                AcceptReturnedSlotUnderLock(entry.Pointer, entry.Cookie);
            }

            stack->Count = 0;
            Volatile.Write(ref stack->Gate, 0);
        }
    }

    private void AcceptReturnedSlotUnderLock(nint pointer, int cookie)
    {
        if ((cookie & LargeCookieBit) == 0)
        {
            int classIdx = cookie & 0xF;
            int slabIdx = cookie >> 4;
            List<BufferEntry>? list = _depotSmallStacks[classIdx];
            if (list is null)
            {
                list = new List<BufferEntry>(64);
                _depotSmallStacks[classIdx] = list;
            }

            list.Add(new BufferEntry(pointer, cookie));
            _superSlabs[slabIdx].DepotIdleSlots++;
            return;
        }

        int largeIdx = cookie & ~LargeCookieBit;
        ref LargeSlot slot = ref _largeSlots[largeIdx];
        if (slot.Pointer == 0 || slot.Free)
        {
            return;
        }

        if (_largeIdleCount >= _maxIdleLargeSlots)
        {
            int oldestIdx = _largeIdleIndices[0];
            Array.Copy(_largeIdleIndices, 1, _largeIdleIndices, 0, --_largeIdleCount);
            ref LargeSlot evicted = ref _largeSlots[oldestIdx];
            if (evicted.Pointer != 0)
            {
                FreeBackingBlock((void*)evicted.Pointer, evicted.BackingBytes, evicted.MetricsEpoch, evicted.Ordinal, allowKeep: false);
                evicted = default;
            }
        }

        slot.Free = true;
        if (_largeIdleCount == _largeIdleIndices.Length)
        {
            Array.Resize(ref _largeIdleIndices, _largeIdleCount == 0 ? 8 : _largeIdleCount * 2);
        }

        _largeIdleIndices[_largeIdleCount++] = largeIdx;
    }

    private void PurgeSuperSlabEntriesUnderLock(int superSlabIdx)
    {
        foreach (List<BufferEntry>? list in _depotSmallStacks)
        {
            if (list is not { Count: > 0 })
            {
                continue;
            }

            int write = 0;
            for (int read = 0; read < list.Count; read++)
            {
                BufferEntry entry = list[read];
                if ((entry.Cookie >> 4) != superSlabIdx)
                {
                    list[write++] = entry;
                }
            }

            if (write < list.Count)
            {
                list.RemoveRange(write, list.Count - write);
            }
        }
    }

    private void* AllocateBackingBlock(
        nuint preferredBytes,
        nuint minBytes,
        string operation,
        out nuint actualBytes,
        out long metricsEpoch,
        out long ordinal)
    {
        nuint admittedBytes = preferredBytes;
        if (_budget is not null)
        {
            if (!_budget.TryReservePreferred(preferredBytes, minBytes, out admittedBytes, out long available, Id))
            {
                throw new NativeMemoryBudgetExceededException(_budget.Id, _budget.CapacityBytes, minBytes, available);
            }
        }

        void* memory = null;
        metricsEpoch = 0;
        bool recorded = false;
        bool committed = false;
        ordinal = checked(++_nextOrdinal);
        try
        {
            if (NativeMemoryTestHooks.ConsumeForcedFailure())
            {
                throw new NativeAllocationFailedException(admittedBytes, OwnerKind, generation: 0, operation, NativeOwnerLifecycle.Active);
            }

            memory = NativeLargeBlocks.TryTake(admittedBytes, extraBytes: 0, _budget, out nuint keptBytes, out metricsEpoch);
            if (memory != null)
            {
                admittedBytes = keptBytes;
                recorded = true;
            }
            else
            {
                memory = NativeMemory.AlignedAlloc(admittedBytes, NativeBlockAllocator.BlockAlignment);
                if (memory == null)
                {
                    throw new NativeAllocationFailedException(admittedBytes, OwnerKind, generation: 0, operation, NativeOwnerLifecycle.Active);
                }

                metricsEpoch = NativeMemoryAccounting.RecordAllocation(admittedBytes, zeroed: false);
                recorded = true;
            }

            _budget?.Commit(admittedBytes, Id, allocationOrdinal: ordinal);
            committed = true;
            actualBytes = admittedBytes;
            return memory;
        }
        finally
        {
            if (!committed)
            {
                if (memory != null)
                {
                    NativeMemory.AlignedFree(memory);
                    if (recorded)
                    {
                        NativeMemoryAccounting.RecordFree(admittedBytes, detached: false, metricsEpoch);
                    }
                }

                _budget?.Cancel(admittedBytes, Id);
            }
        }
    }

    private void FreeBackingBlock(void* pointer, nuint backingBytes, long metricsEpoch, long ordinal, bool allowKeep)
    {
        if (allowKeep && NativeLargeBlocks.TryKeep(pointer, backingBytes, metricsEpoch, _budget, Id, ordinal))
        {
            return;
        }

        NativeMemory.AlignedFree(pointer);
        _budget?.Release(backingBytes, Id, allocationOrdinal: ordinal);
        NativeMemoryAccounting.RecordFree(backingBytes, detached: false, metricsEpoch);
    }

    // Frees each slab and block of a disposed channel that no lease, local stack
    // or queued item holds. The finalization guard stays armed while any is left.
    private void ReleaseIdleStorageUnderLock()
    {
        bool allowKeep = _returnPolicy == NativeMemoryReturn.Reuse;
        bool held = false;
        foreach (ref SuperSlab slab in _superSlabs.AsSpan(0, _superSlabCount))
        {
            if (slab.Pointer == 0)
            {
                continue;
            }

            if (slab.DepotIdleSlots != slab.CarvedSlots)
            {
                held = true;
                continue;
            }

            FreeBackingBlock((void*)slab.Pointer, slab.BackingBytes, slab.MetricsEpoch, slab.Ordinal, allowKeep);
            slab = default;
        }

        foreach (ref LargeSlot slot in _largeSlots.AsSpan(0, _largeSlotCount))
        {
            if (slot.Pointer == 0)
            {
                continue;
            }

            if (!slot.Free)
            {
                held = true;
                continue;
            }

            FreeBackingBlock((void*)slot.Pointer, slot.BackingBytes, slot.MetricsEpoch, slot.Ordinal, allowKeep);
            slot = default;
        }

        _activeSuperSlab = -1;
        _largeIdleCount = 0;

        NativeFinalizationGuard? guard = _guard;
        if (!held && guard is not null)
        {
            _guard = null;
            guard.Release(NativeThreadState.Current);
        }
    }

    // Finalization only: nothing can reach what is left.
    private void ReleaseAllNativeStorage()
    {
        lock (_depotGate)
        {
            foreach (ref SuperSlab slab in _superSlabs.AsSpan(0, _superSlabCount))
            {
                if (slab.Pointer != 0)
                {
                    FreeBackingBlock((void*)slab.Pointer, slab.BackingBytes, slab.MetricsEpoch, slab.Ordinal, allowKeep: false);
                    slab = default;
                }
            }

            foreach (ref LargeSlot slot in _largeSlots.AsSpan(0, _largeSlotCount))
            {
                if (slot.Pointer != 0)
                {
                    FreeBackingBlock((void*)slot.Pointer, slot.BackingBytes, slot.MetricsEpoch, slot.Ordinal, allowKeep: false);
                    slot = default;
                }
            }

            _activeSuperSlab = -1;
            _largeIdleCount = 0;
            _guard?.Disarm();
            _guard = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureNotDisposed(string operation)
    {
        if (Volatile.Read(ref _ctrl->Disposed) != 0)
        {
            ThrowDisposed(operation);
        }
    }

    private static NativeAllocationDisposedException CreateDisposedException(string operation) =>
        new(
            "The native channel is disposed.",
            OwnerKind,
            generation: 0,
            currentGeneration: 0,
            operation,
            activeOperationCount: 0,
            allocationId: 0,
            NativeOwnerLifecycle.Disposed);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDisposed(string operation) =>
        throw CreateDisposedException(operation);

    private static ChannelClosedException CreateClosedException() =>
        new("The native channel has been closed.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowClosed() =>
        throw CreateClosedException();

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowAlreadyCompleted() =>
        throw new ChannelClosedException("The native channel has already been marked complete.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalidLeaseOwner() =>
        throw new InvalidOperationException("The lease does not belong to this native channel or is inactive.");
}

internal static class NativeChannelAsyncPark
{
    internal static async ValueTask WriteParkCoreAsync<T>(
        NativeChannel<T> channel,
        nint ptr,
        int len,
        int cookie,
        CancellationToken cancellationToken)
        where T : unmanaged
    {
        bool committed = false;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (channel.TryPrepareWriteWait(ptr, len, cookie, cancellationToken, out ValueTask<bool> waitTask))
                {
                    committed = true;
                    return;
                }

                _ = await waitTask.ConfigureAwait(false);
            }
        }
        finally
        {
            if (!committed)
            {
                channel.ReturnBuffer(ptr, cookie);
            }
        }
    }

    internal static async ValueTask<bool> WaitToReadParkCoreAsync<T>(
        NativeChannel<T> channel,
        CancellationToken cancellationToken)
        where T : unmanaged
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (channel.TryPrepareReadWait(cancellationToken, out bool result, out ValueTask<bool> waitTask))
            {
                return result;
            }

            _ = await waitTask.ConfigureAwait(false);
        }
    }
}
