using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeMap summary]</summary>
/// <typeparam name="TKey">[wording: key type]</typeparam>
/// <typeparam name="TValue">[wording: value type]</typeparam>
public sealed unsafe class NativeMap<TKey, TValue> : IDisposable, INativeFinalizationTarget
    where TKey : unmanaged
    where TValue : unmanaged
{
    private const string OwnerKind = "NativeMap";
    private const int MinSlotCapacity = 16;
    private const int MaxSlotCapacity = 1 << 30;
    private const byte BackingStandalone = 0;
    private const byte BackingArena = 1;
    private const byte BackingPool = 2;
    private const byte CtrlEmpty = 0x80;
    private const byte CtrlDeleted = 0xFE;

    [StructLayout(LayoutKind.Sequential)]
    private struct Slot
    {
        internal TKey Key;
        internal TValue Value;
    }

    private readonly NativeMemoryBudget? _budget;
    private readonly NativeArenaKernel? _arenaKernel;
    private readonly NativePool<byte>? _pool;
    private readonly NativeUtf8Table? _utf8Keys;
    private readonly byte _backingKind;

    private NativeOwnerThread _owner;
    private NativeFinalizationGuard? _guard;
    private NativeOwnerLifecycle _lifecycle;
    private byte _fastActive;
    private byte _fastStandalone;
    private ulong _arenaStamp;
    private uint _version;
    private int _activeBorrowCount;
    private long _nextOrdinal;

    private Slot* _slots;
    private byte* _ctrl;
    private int _capacity;
    private int _growThreshold;
    private int _growthLeft;
    private int _count;

    // Backing metadata for standalone or pool-backed slot buffers.
    private nuint _standaloneBytes;
    private long _standaloneMetricsEpoch;
    private long _standaloneOrdinal;
    private ulong _poolHandleA;
    private ulong _poolHandleB;
    private int _poolByteLength;

    /// <summary>[wording: NativeMap default constructor]</summary>
    public NativeMap()
        : this(utf8Keys: null, budget: null, arena: null, pool: null, capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap capacity constructor]</summary>
    public NativeMap(int capacity)
        : this(utf8Keys: null, budget: null, arena: null, pool: null, capacity)
    {
    }

    /// <summary>[wording: NativeMap budget constructor]</summary>
    public NativeMap(NativeMemoryBudget budget)
        : this(utf8Keys: null, budget ?? throw new ArgumentNullException(nameof(budget)), arena: null, pool: null, capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap budget capacity constructor]</summary>
    public NativeMap(NativeMemoryBudget budget, int capacity)
        : this(utf8Keys: null, budget ?? throw new ArgumentNullException(nameof(budget)), arena: null, pool: null, capacity)
    {
    }

    /// <summary>[wording: NativeMap arena constructor]</summary>
    public NativeMap(NativeArena arena)
        : this(utf8Keys: null, budget: null, arena ?? throw new ArgumentNullException(nameof(arena)), pool: null, capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap arena capacity constructor]</summary>
    public NativeMap(NativeArena arena, int capacity)
        : this(utf8Keys: null, budget: null, arena ?? throw new ArgumentNullException(nameof(arena)), pool: null, capacity)
    {
    }

    /// <summary>[wording: NativeMap pool constructor]</summary>
    public NativeMap(NativePool<byte> pool)
        : this(utf8Keys: null, budget: null, arena: null, pool ?? throw new ArgumentNullException(nameof(pool)), capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap pool capacity constructor]</summary>
    public NativeMap(NativePool<byte> pool, int capacity)
        : this(utf8Keys: null, budget: null, arena: null, pool ?? throw new ArgumentNullException(nameof(pool)), capacity)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys)
        : this(utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)), budget: null, arena: null, pool: null, capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys capacity constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, int capacity)
        : this(utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)), budget: null, arena: null, pool: null, capacity)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys budget constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativeMemoryBudget budget)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget ?? throw new ArgumentNullException(nameof(budget)),
            arena: null,
            pool: null,
            capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys budget capacity constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativeMemoryBudget budget, int capacity)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget ?? throw new ArgumentNullException(nameof(budget)),
            arena: null,
            pool: null,
            capacity)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys arena constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativeArena arena)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget: null,
            arena ?? throw new ArgumentNullException(nameof(arena)),
            pool: null,
            capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys arena capacity constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativeArena arena, int capacity)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget: null,
            arena ?? throw new ArgumentNullException(nameof(arena)),
            pool: null,
            capacity)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys pool constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativePool<byte> pool)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget: null,
            arena: null,
            pool ?? throw new ArgumentNullException(nameof(pool)),
            capacity: 0)
    {
    }

    /// <summary>[wording: NativeMap utf8Keys pool capacity constructor]</summary>
    public NativeMap(NativeUtf8Table utf8Keys, NativePool<byte> pool, int capacity)
        : this(
            utf8Keys ?? throw new ArgumentNullException(nameof(utf8Keys)),
            budget: null,
            arena: null,
            pool ?? throw new ArgumentNullException(nameof(pool)),
            capacity)
    {
    }

    private NativeMap(
        NativeUtf8Table? utf8Keys,
        NativeMemoryBudget? budget,
        NativeArena? arena,
        NativePool<byte>? pool,
        int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        if (utf8Keys is not null)
        {
            if (typeof(TKey) != typeof(NativeUtf8Id))
            {
                throw new NotSupportedException("A NativeUtf8Table key source requires TKey to be NativeUtf8Id.");
            }

            utf8Keys.ValidateActiveOwner(nameof(NativeMap<TKey, TValue>));
        }

        NativeThreadState thread = NativeThreadState.Current;
        Id = NativeOwnerIdentity.Next(thread);
        _utf8Keys = utf8Keys;
        _budget = budget;
        _owner = new NativeOwnerThread(thread);
        _lifecycle = NativeOwnerLifecycle.Active;
        _version = 1;

        if (arena is not null)
        {
            NativeArenaKernel kernel = arena.KernelFor(nameof(NativeMap<TKey, TValue>));
            kernel.ValidateActiveForObject(nameof(NativeMap<TKey, TValue>));
            _arenaKernel = kernel;
            _arenaStamp = kernel._viewStamp;
            _backingKind = BackingArena;
            _fastActive = 1;
        }
        else if (pool is not null)
        {
            pool.ValidateOwnerForObject(nameof(NativeMap<TKey, TValue>));
            _pool = pool;
            _backingKind = BackingPool;
            _fastActive = 1;
            _guard = NativeFinalizationGuard.Rent(thread, this);
        }
        else
        {
            _backingKind = BackingStandalone;
            _fastActive = 1;
            _fastStandalone = 1;
            _guard = NativeFinalizationGuard.Rent(thread, this);
        }

        if (capacity > 0)
        {
            try
            {
                Resize(ComputeSlotCapacity(capacity), nameof(NativeMap<TKey, TValue>));
            }
            catch
            {
                ReleaseStorageOnFailure(thread);
                throw;
            }
        }
    }

    /// <summary>[wording: Id]</summary>
    public long Id { get; }

    /// <summary>[wording: Count]</summary>
    public int Count
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateActive(nameof(Count));
            return _count;
        }
    }

    /// <summary>[wording: Capacity]</summary>
    public int Capacity
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateActive(nameof(Capacity));
            return _growThreshold;
        }
    }

    /// <summary>[wording: IsDisposed]</summary>
    public bool IsDisposed => _lifecycle == NativeOwnerLifecycle.Disposed;

    /// <summary>[wording: Utf8Keys]</summary>
    public NativeUtf8Table? Utf8Keys => _utf8Keys;

    /// <summary>[wording: indexer]</summary>
    [SuppressMessage("Design", "CA1043:Use Integral Or String Argument For Indexers", Justification = "Generic native hash map indexed by TKey.")]
    public TValue this[TKey key]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateActive("get_Item");
            ValidateKeyIfUtf8Id(key, "get_Item");
            if (TryFindSlot(key, HashKey(key), out Slot* slot))
            {
                return slot->Value;
            }

            ThrowKeyNotFound();
            return default;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            ValidateMutate("set_Item");
            ValidateKeyIfUtf8Id(key, "set_Item");
            SetCore(key, value, overwrite: true, "set_Item");
        }
    }

    /// <summary>[wording: TryGetValue]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TKey key, out TValue value)
    {
        ValidateActive(nameof(TryGetValue));
        ValidateKeyIfUtf8Id(key, nameof(TryGetValue));
        if (TryFindSlot(key, HashKey(key), out Slot* slot))
        {
            value = slot->Value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>[wording: ContainsKey]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(TKey key)
    {
        ValidateActive(nameof(ContainsKey));
        ValidateKeyIfUtf8Id(key, nameof(ContainsKey));
        return TryFindSlot(key, HashKey(key), out _);
    }

    /// <summary>[wording: Add]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(TKey key, TValue value)
    {
        ValidateMutate(nameof(Add));
        ValidateKeyIfUtf8Id(key, nameof(Add));
        if (!SetCore(key, value, overwrite: false, nameof(Add)))
        {
            ThrowDuplicateKey(nameof(key));
        }
    }

    /// <summary>[wording: TryAdd]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(TKey key, TValue value)
    {
        ValidateMutate(nameof(TryAdd));
        ValidateKeyIfUtf8Id(key, nameof(TryAdd));
        return SetCore(key, value, overwrite: false, nameof(TryAdd));
    }

    /// <summary>[wording: GetValueRef]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TValue GetValueRef(TKey key, out bool found)
    {
        ValidateActive(nameof(GetValueRef));
        ValidateKeyIfUtf8Id(key, nameof(GetValueRef));
        if (TryFindSlot(key, HashKey(key), out Slot* slot))
        {
            found = true;
            return ref slot->Value;
        }

        found = false;
        return ref Unsafe.NullRef<TValue>();
    }

    /// <summary>[wording: GetValueRefOrAddDefault]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TValue GetValueRefOrAddDefault(TKey key, out bool exists)
    {
        ValidateMutate(nameof(GetValueRefOrAddDefault));
        ValidateKeyIfUtf8Id(key, nameof(GetValueRefOrAddDefault));
        return ref GetValueRefOrAddDefaultPrevalidated(key, out exists);
    }

    /// <summary>[wording: AccessValue]</summary>
    public void AccessValue<TState>(TKey key, TState state, NativeObjectAction<TValue, TState> action)
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(action);
        ValidateActive(nameof(AccessValue));
        ValidateKeyIfUtf8Id(key, nameof(AccessValue));
        if (!TryFindSlot(key, HashKey(key), out Slot* slot))
        {
            ThrowKeyNotFound();
        }

        _activeBorrowCount++;
        _fastStandalone = 0;
        try
        {
            action(ref slot->Value, state);
        }
        finally
        {
            if (--_activeBorrowCount == 0 && _backingKind == BackingStandalone && _lifecycle == NativeOwnerLifecycle.Active)
            {
                _fastStandalone = 1;
            }
        }
    }

    /// <summary>[wording: Remove]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(TKey key) => Remove(key, out _);

    /// <summary>[wording: Remove out value]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(TKey key, out TValue value)
    {
        ValidateMutate(nameof(Remove));
        ValidateKeyIfUtf8Id(key, nameof(Remove));
        int cap = _capacity;
        if (cap == 0 || _count == 0)
        {
            value = default;
            return false;
        }

        ulong hash = HashKey(key);
        uint mask = (uint)cap - 1u;
        uint idx = (uint)(hash >> 25) & mask;
        Vector128<byte> target = Vector128.Create((byte)(hash >> 57));
        Vector128<byte> empty = Vector128.Create(CtrlEmpty);
        byte* ctrl = _ctrl;
        Slot* slots = _slots;
        uint stride = 0;
        while (true)
        {
            Vector128<byte> group = Vector128.Load(ctrl + idx);
            uint match = Vector128.Equals(group, target).ExtractMostSignificantBits();
            while (match != 0)
            {
                uint bit = (uint)BitOperations.TrailingZeroCount(match);
                uint pos = (idx + bit) & mask;
                if (KeysEqual(slots[pos].Key, key))
                {
                    value = slots[pos].Value;
                    EraseCtrlAt(ctrl, mask, pos);
                    _count--;
                    _version++;
                    return true;
                }

                match &= match - 1u;
            }

            if (Vector128.Equals(group, empty) != Vector128<byte>.Zero)
            {
                value = default;
                return false;
            }

            stride += 16u;
            idx = (idx + stride) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EraseCtrlAt(byte* ctrl, uint mask, uint pos)
    {
        Vector128<byte> empty = Vector128.Create(CtrlEmpty);
        uint maskBefore = Vector128.Equals(Vector128.Load(ctrl + ((pos - 16u) & mask)), empty).ExtractMostSignificantBits();
        uint maskAfter = Vector128.Equals(Vector128.Load(ctrl + pos), empty).ExtractMostSignificantBits();
        int nonEmptyBefore = BitOperations.LeadingZeroCount(maskBefore << 16);
        int distAfter = BitOperations.TrailingZeroCount(maskAfter);
        if (nonEmptyBefore + distAfter < 16)
        {
            SetCtrl(ctrl, mask, pos, CtrlEmpty);
            _growthLeft++;
        }
        else
        {
            SetCtrl(ctrl, mask, pos, CtrlDeleted);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetCtrl(byte* ctrl, uint mask, uint pos, byte tag)
    {
        ctrl[pos] = tag;
        ctrl[((pos - 16u) & mask) + 16u] = tag;
    }

    /// <summary>[wording: Clear]</summary>
    public void Clear()
    {
        ValidateMutate(nameof(Clear));
        _version++;
        if (_capacity > 0 && (_count > 0 || _growthLeft < _growThreshold))
        {
            NativeMemory.Fill(_ctrl, (nuint)_capacity + 16u, CtrlEmpty);
            _count = 0;
            _growthLeft = _growThreshold;
        }
    }

    /// <summary>[wording: EnsureCapacity]</summary>
    public void EnsureCapacity(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacity);
        ValidateMutate(nameof(EnsureCapacity));
        if (capacity <= _growThreshold)
        {
            return;
        }

        _version++;
        Resize(ComputeSlotCapacity(capacity), nameof(EnsureCapacity));
    }

    /// <summary>[wording: GetEnumerator]</summary>
    public NativeMapEnumerator<TKey, TValue> GetEnumerator()
    {
        ValidateActive(nameof(GetEnumerator));
        return new NativeMapEnumerator<TKey, TValue>(this);
    }

    /// <summary>[wording: Dispose]</summary>
    public void Dispose()
    {
        NativeThreadState thread = NativeThreadState.Current;
        if (thread.Serial != _owner.Serial)
        {
            ThrowWrongThread(nameof(Dispose));
        }

        if (_lifecycle == NativeOwnerLifecycle.Disposed)
        {
            return;
        }

        if (_activeBorrowCount != 0)
        {
            ThrowActiveBorrow(nameof(Dispose));
        }

        _lifecycle = NativeOwnerLifecycle.Disposed;
        _fastActive = 0;
        _fastStandalone = 0;
        _version++;
        ReleaseActiveSlots();
        _guard?.Release(thread);
        _guard = null;
    }

    void INativeFinalizationTarget.FinalizeNativeStorage()
    {
        _lifecycle = NativeOwnerLifecycle.Disposed;
        _fastActive = 0;
        _fastStandalone = 0;
        if (_backingKind == BackingStandalone && _slots != null)
        {
            void* ptr = _slots;
            nuint bytes = _standaloneBytes;
            long epoch = _standaloneMetricsEpoch;
            long ordinal = _standaloneOrdinal;
            _slots = null;
            _ctrl = null;
            _standaloneBytes = 0;
            NativeMemory.AlignedFree(ptr);
            NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
            _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
        }

        _guard = null;
    }

    internal uint CurrentVersion => _version;

    internal int CurrentSlotCapacity => _capacity;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetSlotAt(int index, out KeyValuePair<TKey, TValue> entry)
    {
        if ((_ctrl[index] & 0x80) == 0)
        {
            entry = new KeyValuePair<TKey, TValue>(_slots[index].Key, _slots[index].Value);
            return true;
        }

        entry = default;
        return false;
    }

    internal void ValidateEnumeratorStep() => ValidateActive("MoveNext");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeUtf8Table RequireUtf8KeysActive(string operation)
    {
        ValidateActive(operation);
        return _utf8Keys ?? throw new InvalidOperationException($"NativeMap.{operation} requires a map constructed with a NativeUtf8Table.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeUtf8Table RequireUtf8KeysMutate(string operation)
    {
        ValidateMutate(operation);
        return _utf8Keys ?? throw new InvalidOperationException($"NativeMap.{operation} requires a map constructed with a NativeUtf8Table.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetValuePrevalidated(TKey key, out TValue value)
    {
        if (TryFindSlot(key, HashKey(key), out Slot* slot))
        {
            value = slot->Value;
            return true;
        }

        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool ContainsKeyPrevalidated(TKey key) => TryFindSlot(key, HashKey(key), out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetPrevalidated(TKey key, TValue value, string operation) =>
        SetCore(key, value, overwrite: true, operation);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref TValue GetValueRefPrevalidated(TKey key, out bool found)
    {
        if (TryFindSlot(key, HashKey(key), out Slot* slot))
        {
            found = true;
            return ref slot->Value;
        }

        found = false;
        return ref Unsafe.NullRef<TValue>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref TValue GetValueRefOrAddDefaultPrevalidated(TKey key, out bool exists)
    {
        ulong hash = HashKey(key);
        int cap = _capacity;
        if (cap != 0)
        {
            uint mask = (uint)cap - 1u;
            uint idx = (uint)(hash >> 25) & mask;
            byte h2 = (byte)(hash >> 57);
            Vector128<byte> target = Vector128.Create(h2);
            Vector128<byte> empty = Vector128.Create(CtrlEmpty);
            byte* ctrl = _ctrl;
            Slot* slots = _slots;
            uint firstAvail = uint.MaxValue;
            uint stride = 0;
            while (true)
            {
                Vector128<byte> group = Vector128.Load(ctrl + idx);
                uint match = Vector128.Equals(group, target).ExtractMostSignificantBits();
                while (match != 0)
                {
                    uint bit = (uint)BitOperations.TrailingZeroCount(match);
                    uint pos = (idx + bit) & mask;
                    if (KeysEqual(slots[pos].Key, key))
                    {
                        exists = true;
                        return ref slots[pos].Value;
                    }

                    match &= match - 1u;
                }

                if (firstAvail == uint.MaxValue)
                {
                    uint avail = group.ExtractMostSignificantBits();
                    if (avail != 0)
                    {
                        firstAvail = (idx + (uint)BitOperations.TrailingZeroCount(avail)) & mask;
                    }
                }

                if (Vector128.Equals(group, empty) != Vector128<byte>.Zero)
                {
                    if (ctrl[firstAvail] == CtrlEmpty)
                    {
                        if (_growthLeft == 0)
                        {
                            break;
                        }

                        _growthLeft--;
                    }

                    Slot* s = slots + firstAvail;
                    s->Key = key;
                    s->Value = default;
                    SetCtrl(ctrl, mask, firstAvail, h2);
                    _count++;
                    _version++;
                    exists = false;
                    return ref s->Value;
                }

                stride += 16u;
                idx = (idx + stride) & mask;
            }
        }

        return ref InsertDefaultWithGrowth(key, hash, out exists);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RemovePrevalidated(TKey key)
    {
        int cap = _capacity;
        if (cap == 0 || _count == 0)
        {
            return false;
        }

        ulong hash = HashKey(key);
        uint mask = (uint)cap - 1u;
        uint idx = (uint)(hash >> 25) & mask;
        Vector128<byte> target = Vector128.Create((byte)(hash >> 57));
        Vector128<byte> empty = Vector128.Create(CtrlEmpty);
        byte* ctrl = _ctrl;
        Slot* slots = _slots;
        uint stride = 0;
        while (true)
        {
            Vector128<byte> group = Vector128.Load(ctrl + idx);
            uint match = Vector128.Equals(group, target).ExtractMostSignificantBits();
            while (match != 0)
            {
                uint bit = (uint)BitOperations.TrailingZeroCount(match);
                uint pos = (idx + bit) & mask;
                if (KeysEqual(slots[pos].Key, key))
                {
                    EraseCtrlAt(ctrl, mask, pos);
                    _count--;
                    _version++;
                    return true;
                }

                match &= match - 1u;
            }

            if (Vector128.Equals(group, empty) != Vector128<byte>.Zero)
            {
                return false;
            }

            stride += 16u;
            idx = (idx + stride) & mask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFindSlot(TKey key, ulong hash, out Slot* found)
    {
        int cap = _capacity;
        if (cap != 0)
        {
            uint mask = (uint)cap - 1u;
            uint idx = (uint)(hash >> 25) & mask;
            Vector128<byte> target = Vector128.Create((byte)(hash >> 57));
            Vector128<byte> empty = Vector128.Create(CtrlEmpty);
            byte* ctrl = _ctrl;
            Slot* slots = _slots;
            uint stride = 0;
            while (true)
            {
                Vector128<byte> group = Vector128.Load(ctrl + idx);
                uint match = Vector128.Equals(group, target).ExtractMostSignificantBits();
                while (match != 0)
                {
                    uint bit = (uint)BitOperations.TrailingZeroCount(match);
                    uint pos = (idx + bit) & mask;
                    if (KeysEqual(slots[pos].Key, key))
                    {
                        found = slots + pos;
                        return true;
                    }

                    match &= match - 1u;
                }

                if (Vector128.Equals(group, empty) != Vector128<byte>.Zero)
                {
                    break;
                }

                stride += 16u;
                idx = (idx + stride) & mask;
            }
        }

        found = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool SetCore(TKey key, TValue value, bool overwrite, string operation)
    {
        ulong hash = HashKey(key);
        int cap = _capacity;
        if (cap != 0)
        {
            uint mask = (uint)cap - 1u;
            uint idx = (uint)(hash >> 25) & mask;
            byte h2 = (byte)(hash >> 57);
            Vector128<byte> target = Vector128.Create(h2);
            Vector128<byte> empty = Vector128.Create(CtrlEmpty);
            byte* ctrl = _ctrl;
            Slot* slots = _slots;
            uint firstAvail = uint.MaxValue;
            uint stride = 0;
            while (true)
            {
                Vector128<byte> group = Vector128.Load(ctrl + idx);
                uint match = Vector128.Equals(group, target).ExtractMostSignificantBits();
                while (match != 0)
                {
                    uint bit = (uint)BitOperations.TrailingZeroCount(match);
                    uint pos = (idx + bit) & mask;
                    if (KeysEqual(slots[pos].Key, key))
                    {
                        if (!overwrite)
                        {
                            return false;
                        }

                        slots[pos].Value = value;
                        _version++;
                        return true;
                    }

                    match &= match - 1u;
                }

                if (firstAvail == uint.MaxValue)
                {
                    uint avail = group.ExtractMostSignificantBits();
                    if (avail != 0)
                    {
                        firstAvail = (idx + (uint)BitOperations.TrailingZeroCount(avail)) & mask;
                    }
                }

                if (Vector128.Equals(group, empty) != Vector128<byte>.Zero)
                {
                    if (ctrl[firstAvail] == CtrlEmpty)
                    {
                        if (_growthLeft == 0)
                        {
                            break;
                        }

                        _growthLeft--;
                    }

                    Slot* s = slots + firstAvail;
                    s->Key = key;
                    s->Value = value;
                    SetCtrl(ctrl, mask, firstAvail, h2);
                    _count++;
                    _version++;
                    return true;
                }

                stride += 16u;
                idx = (idx + stride) & mask;
            }
        }

        InsertWithGrowth(key, value, hash, operation);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InsertWithGrowth(TKey key, TValue value, ulong hash, string operation)
    {
        int nextCap;
        if (_capacity == 0)
        {
            nextCap = MinSlotCapacity;
        }
        else if (_count <= (_growThreshold >> 1))
        {
            nextCap = _capacity;
        }
        else
        {
            nextCap = checked(_capacity * 2);
            if (nextCap > MaxSlotCapacity)
            {
                throw new InvalidOperationException("NativeMap reached the maximum slot capacity.");
            }
        }

        Resize(nextCap, operation);
        uint pos = FindEmptySlot(_ctrl, (uint)_capacity - 1u, hash);
        _slots[pos].Key = key;
        _slots[pos].Value = value;
        SetCtrl(_ctrl, (uint)_capacity - 1u, pos, (byte)(hash >> 57));
        _growthLeft--;
        _count++;
        _version++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref TValue InsertDefaultWithGrowth(TKey key, ulong hash, out bool exists)
    {
        int nextCap;
        if (_capacity == 0)
        {
            nextCap = MinSlotCapacity;
        }
        else if (_count <= (_growThreshold >> 1))
        {
            nextCap = _capacity;
        }
        else
        {
            nextCap = checked(_capacity * 2);
            if (nextCap > MaxSlotCapacity)
            {
                throw new InvalidOperationException("NativeMap reached the maximum slot capacity.");
            }
        }

        Resize(nextCap, nameof(GetValueRefOrAddDefault));
        uint pos = FindEmptySlot(_ctrl, (uint)_capacity - 1u, hash);
        Slot* s = _slots + pos;
        s->Key = key;
        s->Value = default;
        SetCtrl(_ctrl, (uint)_capacity - 1u, pos, (byte)(hash >> 57));
        _growthLeft--;
        _count++;
        _version++;
        exists = false;
        return ref s->Value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FindEmptySlot(byte* ctrl, uint mask, ulong hash)
    {
        uint idx = (uint)(hash >> 25) & mask;
        Vector128<byte> empty = Vector128.Create(CtrlEmpty);
        uint stride = 0;
        while (true)
        {
            uint m = Vector128.Equals(Vector128.Load(ctrl + idx), empty).ExtractMostSignificantBits();
            if (m != 0)
            {
                return (idx + (uint)BitOperations.TrailingZeroCount(m)) & mask;
            }

            stride += 16u;
            idx = (idx + stride) & mask;
        }
    }

    private static int ComputeSlotCapacity(int requestedEntries)
    {
        // Load factor <= 87.5% (7/8): slots >= ceil(requestedEntries * 8 / 7).
        long minSlots = ((long)requestedEntries * 8 + 6) / 7;
        if (minSlots < MinSlotCapacity)
        {
            minSlots = MinSlotCapacity;
        }

        ulong pow2 = BitOperations.RoundUpToPowerOf2((ulong)minSlots);
        if (pow2 > MaxSlotCapacity)
        {
            throw new InvalidOperationException("NativeMap requested capacity exceeds the maximum slot count.");
        }

        return (int)pow2;
    }

    private void Resize(int newSlotCapacity, string operation)
    {
        nuint slotsBytes = checked((nuint)newSlotCapacity * (nuint)sizeof(Slot));
        nuint ctrlBytes = (nuint)newSlotCapacity + 16u;
        nuint newBytes = checked(slotsBytes + ctrlBytes);
        Slot* oldSlots = _slots;
        byte* oldCtrl = _ctrl;
        int oldCapacity = _capacity;

        if (_backingKind == BackingStandalone)
        {
            long ordinal = checked(_nextOrdinal + 1);
            _budget?.Reserve(newBytes, Id);
            void* mem = null;
            nuint allocBytes = newBytes;
            long metricsEpoch = 0;
            bool tookKept = false;
            bool recorded = false;
            bool committed = false;
            try
            {
                if (NativeMemoryTestHooks.ConsumeForcedFailure())
                {
                    throw new NativeAllocationFailedException(newBytes, OwnerKind, generation: 0, operation, _lifecycle);
                }

                mem = NativeLargeBlocks.TryTake(newBytes, extraBytes: 0, _budget, out nuint keptBytes, out metricsEpoch);
                if (mem != null)
                {
                    allocBytes = keptBytes;
                    tookKept = true;
                }
                else
                {
                    mem = NativeMemory.AlignedAlloc(newBytes, NativeSegment.Alignment);
                    if (mem == null)
                    {
                        throw new NativeAllocationFailedException(newBytes, OwnerKind, generation: 0, operation, _lifecycle);
                    }

                    metricsEpoch = NativeMemoryAccounting.RecordAllocation(newBytes, zeroed: false);
                }

                _nextOrdinal = ordinal;
                recorded = true;
                _budget?.Commit(allocBytes, Id, allocationOrdinal: ordinal);
                committed = true;

                byte* newCtrl = (byte*)mem + slotsBytes;
                NativeMemory.Fill(newCtrl, ctrlBytes, CtrlEmpty);
                RehashInto(oldSlots, oldCtrl, oldCapacity, (Slot*)mem, newCtrl, newSlotCapacity);
                if (oldSlots != null)
                {
                    if (!NativeLargeBlocks.TryKeep(oldSlots, _standaloneBytes, _standaloneMetricsEpoch, _budget, Id, _standaloneOrdinal))
                    {
                        NativeMemory.AlignedFree(oldSlots);
                        NativeMemoryAccounting.RecordFree(_standaloneBytes, detached: false, _standaloneMetricsEpoch);
                        _budget?.Release(_standaloneBytes, Id, allocationOrdinal: _standaloneOrdinal);
                    }
                }

                _slots = (Slot*)mem;
                _ctrl = newCtrl;
                _standaloneBytes = allocBytes;
                _standaloneMetricsEpoch = metricsEpoch;
                _standaloneOrdinal = ordinal;
            }
            catch (OutOfMemoryException ex)
            {
                throw new NativeAllocationFailedException(newBytes, OwnerKind, generation: 0, operation, _lifecycle, ex);
            }
            finally
            {
                if (!committed)
                {
                    if (mem != null)
                    {
                        if (!tookKept || !NativeLargeBlocks.TryKeep(mem, allocBytes, metricsEpoch))
                        {
                            NativeMemory.AlignedFree(mem);
                            if (recorded || tookKept)
                            {
                                NativeMemoryAccounting.RecordFree(allocBytes, detached: false, metricsEpoch);
                            }
                        }
                    }

                    _budget?.Cancel(newBytes, Id);
                }
            }
        }
        else if (_backingKind == BackingArena)
        {
            byte* mem = _arenaKernel!.AllocateRawBytes(newBytes, 8u, out _, out _);
            byte* newCtrl = mem + slotsBytes;
            NativeMemory.Fill(newCtrl, ctrlBytes, CtrlEmpty);
            RehashInto(oldSlots, oldCtrl, oldCapacity, (Slot*)mem, newCtrl, newSlotCapacity);
            _slots = (Slot*)mem;
            _ctrl = newCtrl;
        }
        else
        {
            if (newBytes > int.MaxValue)
            {
                throw new InvalidOperationException("Pool-backed NativeMap buffer exceeds int.MaxValue bytes; use standalone or arena backing for multi-gigabyte tables.");
            }

            int intBytes = (int)newBytes;
            byte* mem = _pool!.AllocateRawBytes(intBytes, out ulong newA, out ulong newB);
            byte* newCtrl = mem + slotsBytes;
            NativeMemory.Fill(newCtrl, ctrlBytes, CtrlEmpty);
            RehashInto(oldSlots, oldCtrl, oldCapacity, (Slot*)mem, newCtrl, newSlotCapacity);
            if (oldSlots != null)
            {
                _pool.FreeRawBytes(_poolHandleA, _poolHandleB, _poolByteLength, operation);
            }

            _slots = (Slot*)mem;
            _ctrl = newCtrl;
            _poolHandleA = newA;
            _poolHandleB = newB;
            _poolByteLength = intBytes;
        }

        _capacity = newSlotCapacity;
        _growThreshold = (int)(((long)newSlotCapacity * 7) >> 3);
        _growthLeft = _growThreshold - _count;
    }

    private static void RehashInto(Slot* oldSlots, byte* oldCtrl, int oldCapacity, Slot* newSlots, byte* newCtrl, int newCapacity)
    {
        if (oldSlots == null)
        {
            return;
        }

        uint mask = (uint)newCapacity - 1u;
        for (int i = 0; i < oldCapacity; i++)
        {
            if ((oldCtrl[i] & 0x80) == 0)
            {
                ulong h = HashKey(oldSlots[i].Key);
                uint pos = FindEmptySlot(newCtrl, mask, h);
                newSlots[pos] = oldSlots[i];
                SetCtrl(newCtrl, mask, pos, (byte)(h >> 57));
            }
        }
    }

    private void ReleaseActiveSlots()
    {
        if (_slots == null)
        {
            return;
        }

        if (_backingKind == BackingStandalone)
        {
            void* ptr = _slots;
            nuint bytes = _standaloneBytes;
            long epoch = _standaloneMetricsEpoch;
            long ordinal = _standaloneOrdinal;
            _slots = null;
            _ctrl = null;
            _capacity = 0;
            _growThreshold = 0;
            _growthLeft = 0;
            _count = 0;
            _standaloneBytes = 0;
            if (!NativeLargeBlocks.TryKeep(ptr, bytes, epoch, _budget, Id, ordinal))
            {
                NativeMemory.AlignedFree(ptr);
                NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
                _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
            }

            return;
        }

        if (_backingKind == BackingPool)
        {
            ulong a = _poolHandleA;
            ulong b = _poolHandleB;
            int len = _poolByteLength;
            _slots = null;
            _ctrl = null;
            _capacity = 0;
            _growThreshold = 0;
            _growthLeft = 0;
            _count = 0;
            _poolByteLength = 0;
            if (_pool is { CurrentLifecycle: NativeOwnerLifecycle.Active })
            {
                _pool.FreeRawBytes(a, b, len, nameof(Dispose));
            }

            return;
        }

        // Arena-backed maps own no standalone block; arena.Reset() or arena.Dispose() reclaims segment memory.
        _slots = null;
        _ctrl = null;
        _capacity = 0;
        _growThreshold = 0;
        _growthLeft = 0;
        _count = 0;
    }

    private void ReleaseStorageOnFailure(NativeThreadState thread)
    {
        _lifecycle = NativeOwnerLifecycle.Disposed;
        _fastActive = 0;
        _fastStandalone = 0;
        ReleaseActiveSlots();
        _guard?.Release(thread);
        _guard = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateActive(string operation)
    {
        if (_fastStandalone != 0)
        {
            return;
        }

        ValidateActiveNonStandalone(operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateMutate(string operation)
    {
        if (_fastStandalone != 0)
        {
            return;
        }

        ValidateMutateNonStandalone(operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateActiveNonStandalone(string operation)
    {
        if (_fastActive != 0
            && (_arenaKernel is null || _arenaKernel._viewStamp == _arenaStamp)
            && (_pool is null || _pool.CurrentLifecycle == NativeOwnerLifecycle.Active))
        {
            return;
        }

        ValidateActiveExtended(operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateMutateNonStandalone(string operation)
    {
        if (_fastActive != 0
            && _activeBorrowCount == 0
            && (_arenaKernel is null || _arenaKernel._viewStamp == _arenaStamp)
            && (_pool is null || _pool.CurrentLifecycle == NativeOwnerLifecycle.Active))
        {
            return;
        }

        ValidateMutateExtended(operation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ValidateActiveExtended(string operation)
    {
        if (_lifecycle == NativeOwnerLifecycle.Disposed)
        {
            throw new NativeAllocationDisposedException(
                $"NativeMap.{operation} cannot run after the map has been disposed.",
                OwnerKind,
                0,
                0,
                operation,
                _activeBorrowCount,
                allocationId: 0,
                _lifecycle);
        }

        if (_backingKind == BackingArena)
        {
            if (_arenaKernel!._viewStamp != _arenaStamp)
            {
                _arenaKernel.ValidateHandle(_arenaStamp & ~(3UL << 62), scopeEpoch: 0, scoped: false, operation);
            }
        }
        else if (_backingKind == BackingPool)
        {
            _pool!.ValidateOwnerForObject(operation);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ValidateMutateExtended(string operation)
    {
        ValidateActiveExtended(operation);
        if (_activeBorrowCount != 0)
        {
            ThrowActiveBorrow(operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateKeyIfUtf8Id(TKey key, string operation)
    {
        if (typeof(TKey) == typeof(NativeUtf8Id) && _utf8Keys is not null)
        {
            NativeUtf8Id id = Unsafe.BitCast<TKey, NativeUtf8Id>(key);
            _utf8Keys.ValidateIdFast(id, operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashKey(TKey key)
    {
        if (typeof(TKey) == typeof(float) || typeof(TKey) == typeof(double) || typeof(TKey) == typeof(decimal))
        {
            ulong hc = (uint)EqualityComparer<TKey>.Default.GetHashCode(key);
            ulong m = hc * 0x9E37_79B9_7F4A_7C15UL;
            return (m ^ (m >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        }

        if (sizeof(TKey) == 8)
        {
            ulong k = Unsafe.BitCast<TKey, ulong>(key);
            k = (k ^ (k >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
            return (k ^ (k >> 27)) * 0x94D0_49BB_1331_11EBUL;
        }

        if (sizeof(TKey) == 4)
        {
            ulong k = Unsafe.BitCast<TKey, uint>(key);
            k = (k ^ (k >> 16)) * 0x9E37_79B9_7F4A_7C15UL;
            return (k ^ (k >> 29)) * 0xBF58_476D_1CE4_E5B9UL;
        }

        if (sizeof(TKey) == 2)
        {
            ulong k = Unsafe.BitCast<TKey, ushort>(key);
            return k * 0x9E37_79B9_7F4A_7C15UL;
        }

        if (sizeof(TKey) == 1)
        {
            ulong k = Unsafe.BitCast<TKey, byte>(key);
            return k * 0x9E37_79B9_7F4A_7C15UL;
        }

        if (sizeof(TKey) == 16)
        {
            ReadOnlySpan<ulong> words = MemoryMarshal.Cast<TKey, ulong>(MemoryMarshal.CreateReadOnlySpan(ref key, 1));
            ulong mix = (words[0] * 0xBF58_476D_1CE4_E5B9UL) ^ (words[1] * 0x94D0_49BB_1331_11EBUL);
            return (mix ^ (mix >> 30)) * 0x9E37_79B9_7F4A_7C15UL;
        }

        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref key, 1));
        ulong h32 = NativeUtf8Table.HashAndPrefix(bytes, out _);
        return (h32 ^ (h32 >> 16)) * 0x9E37_79B9_7F4A_7C15UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool KeysEqual(TKey left, TKey right)
    {
        if (typeof(TKey) == typeof(float) || typeof(TKey) == typeof(double) || typeof(TKey) == typeof(decimal))
        {
            return EqualityComparer<TKey>.Default.Equals(left, right);
        }

        if (sizeof(TKey) == 8)
        {
            return Unsafe.BitCast<TKey, ulong>(left) == Unsafe.BitCast<TKey, ulong>(right);
        }

        if (sizeof(TKey) == 4)
        {
            return Unsafe.BitCast<TKey, uint>(left) == Unsafe.BitCast<TKey, uint>(right);
        }

        if (sizeof(TKey) == 2)
        {
            return Unsafe.BitCast<TKey, ushort>(left) == Unsafe.BitCast<TKey, ushort>(right);
        }

        if (sizeof(TKey) == 1)
        {
            return Unsafe.BitCast<TKey, byte>(left) == Unsafe.BitCast<TKey, byte>(right);
        }

        if (sizeof(TKey) == 16)
        {
            ReadOnlySpan<ulong> a = MemoryMarshal.Cast<TKey, ulong>(MemoryMarshal.CreateReadOnlySpan(ref left, 1));
            ReadOnlySpan<ulong> b = MemoryMarshal.Cast<TKey, ulong>(MemoryMarshal.CreateReadOnlySpan(ref right, 1));
            return a[0] == b[0] && a[1] == b[1];
        }

        return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref left, 1))
            .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref right, 1)));
    }

    [DoesNotReturn]
    private void ThrowWrongThread(string operation) =>
        throw new NativeAllocationStateException(
            $"NativeMap.{operation} must run on the thread that created the map.",
            OwnerKind,
            0,
            0,
            operation,
            _activeBorrowCount,
            allocationId: 0,
            _lifecycle);

    [DoesNotReturn]
    private void ThrowActiveBorrow(string operation) =>
        throw new NativeAllocationInUseException(
            $"NativeMap.{operation} cannot mutate or dispose the map while an AccessValue borrow is active.",
            OwnerKind,
            0,
            0,
            operation,
            _activeBorrowCount,
            allocationId: 0,
            _lifecycle);

    [DoesNotReturn]
    private static void ThrowKeyNotFound() =>
        throw new KeyNotFoundException("The given key was not present in the NativeMap.");

    [DoesNotReturn]
    private static void ThrowDuplicateKey(string paramName) =>
        throw new ArgumentException("An item with the same key has already been added to the NativeMap.", paramName);
}

/// <summary>[wording: NativeMapEnumerator summary]</summary>
/// <typeparam name="TKey">[wording: key type]</typeparam>
/// <typeparam name="TValue">[wording: value type]</typeparam>
public ref struct NativeMapEnumerator<TKey, TValue>
    where TKey : unmanaged
    where TValue : unmanaged
{
    private readonly NativeMap<TKey, TValue> _map;
    private readonly uint _version;
    private int _index;
    private KeyValuePair<TKey, TValue> _current;

    internal NativeMapEnumerator(NativeMap<TKey, TValue> map)
    {
        _map = map;
        _version = map.CurrentVersion;
        _index = -1;
        _current = default;
    }

    /// <summary>[wording: Current]</summary>
    public readonly KeyValuePair<TKey, TValue> Current => _current;

    /// <summary>[wording: MoveNext]</summary>
    public bool MoveNext()
    {
        NativeMap<TKey, TValue> map = _map;
        if (map is null)
        {
            return false;
        }

        map.ValidateEnumeratorStep();
        if (_version != map.CurrentVersion)
        {
            throw new InvalidOperationException("NativeMap was modified during enumeration.");
        }

        int cap = map.CurrentSlotCapacity;
        int next = _index + 1;
        while (next < cap)
        {
            if (map.TryGetSlotAt(next, out KeyValuePair<TKey, TValue> entry))
            {
                _index = next;
                _current = entry;
                return true;
            }

            next++;
        }

        _index = cap;
        _current = default;
        return false;
    }
}

/// <summary>[wording: NativeMapUtf8Extensions summary]</summary>
public static class NativeMapUtf8Extensions
{
    /// <summary>[wording: Increment int]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Increment(this NativeMap<NativeUtf8Id, int> map, scoped ReadOnlySpan<byte> utf8)
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(Increment)).Add(utf8);
        ref int slot = ref map.GetValueRefOrAddDefaultPrevalidated(id, out _);
        return ++slot;
    }

    /// <summary>[wording: Increment int delta]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Increment(this NativeMap<NativeUtf8Id, int> map, scoped ReadOnlySpan<byte> utf8, int delta)
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(Increment)).Add(utf8);
        ref int slot = ref map.GetValueRefOrAddDefaultPrevalidated(id, out _);
        slot += delta;
        return slot;
    }

    /// <summary>[wording: Increment long]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Increment(this NativeMap<NativeUtf8Id, long> map, scoped ReadOnlySpan<byte> utf8)
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(Increment)).Add(utf8);
        ref long slot = ref map.GetValueRefOrAddDefaultPrevalidated(id, out _);
        return ++slot;
    }

    /// <summary>[wording: Increment long delta]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Increment(this NativeMap<NativeUtf8Id, long> map, scoped ReadOnlySpan<byte> utf8, long delta)
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(Increment)).Add(utf8);
        ref long slot = ref map.GetValueRefOrAddDefaultPrevalidated(id, out _);
        slot += delta;
        return slot;
    }

    /// <summary>[wording: Set utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8, TValue value)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(Set)).Add(utf8);
        map.SetPrevalidated(id, value, nameof(Set));
    }

    /// <summary>[wording: TryGetValue utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGetValue<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8, out TValue value)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        if (map.RequireUtf8KeysActive(nameof(TryGetValue)).TryGetId(utf8, out NativeUtf8Id id))
        {
            return map.TryGetValuePrevalidated(id, out value);
        }

        value = default;
        return false;
    }

    /// <summary>[wording: ContainsKey utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsKey<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        return map.RequireUtf8KeysActive(nameof(ContainsKey)).TryGetId(utf8, out NativeUtf8Id id) && map.ContainsKeyPrevalidated(id);
    }

    /// <summary>[wording: GetValueRef utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref TValue GetValueRef<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8, out bool found)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        if (map.RequireUtf8KeysActive(nameof(GetValueRef)).TryGetId(utf8, out NativeUtf8Id id))
        {
            return ref map.GetValueRefPrevalidated(id, out found);
        }

        found = false;
        return ref Unsafe.NullRef<TValue>();
    }

    /// <summary>[wording: GetValueRefOrAddDefault utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref TValue GetValueRefOrAddDefault<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8, out bool exists)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        NativeUtf8Id id = map.RequireUtf8KeysMutate(nameof(GetValueRefOrAddDefault)).Add(utf8);
        return ref map.GetValueRefOrAddDefaultPrevalidated(id, out exists);
    }

    /// <summary>[wording: Remove utf8]</summary>
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Remove<TValue>(this NativeMap<NativeUtf8Id, TValue> map, scoped ReadOnlySpan<byte> utf8)
        where TValue : unmanaged
    {
        ArgumentNullException.ThrowIfNull(map);
        return map.RequireUtf8KeysMutate(nameof(Remove)).TryGetId(utf8, out NativeUtf8Id id) && map.RemovePrevalidated(id);
    }
}
