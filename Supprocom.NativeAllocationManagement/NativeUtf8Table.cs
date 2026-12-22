using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeUtf8Id summary]</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct NativeUtf8Id : IEquatable<NativeUtf8Id>
{
    internal readonly ulong _packed;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeUtf8Id(uint epoch, int index)
    {
        _packed = ((ulong)epoch << 32) | (uint)index;
    }

    /// <summary>[wording: Null]</summary>
    public static NativeUtf8Id Null => default;

    /// <summary>[wording: IsNull]</summary>
    public bool IsNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _packed == 0;
    }

    internal uint Epoch
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (uint)(_packed >> 32);
    }

    internal int Index
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)(uint)_packed;
    }

    /// <summary>[wording: Equals]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(NativeUtf8Id other) => _packed == other._packed;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NativeUtf8Id other && Equals(other);

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public override int GetHashCode() => _packed.GetHashCode();

    /// <summary>[wording: operator ==]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(NativeUtf8Id left, NativeUtf8Id right) => left._packed == right._packed;

    /// <summary>[wording: operator !=]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(NativeUtf8Id left, NativeUtf8Id right) => left._packed != right._packed;

    /// <inheritdoc />
    public override string ToString() =>
        IsNull
            ? "NativeUtf8Id(Null)"
            : string.Create(CultureInfo.InvariantCulture, $"NativeUtf8Id(epoch={Epoch}, index={Index})");
}

/// <summary>[wording: NativeUtf8Table summary]</summary>
public sealed unsafe class NativeUtf8Table : IDisposable, INativeFinalizationTarget
{
    private const string OwnerKind = nameof(NativeUtf8Table);
    private const int PageHeaderBytes = 64;
    // Text whose longest UTF-8 form fits is encoded on the stack.
    private const int StackEncodeBytes = 512;
    private const nuint MinPageAllocationBytes = 16 * 1024;
    private const nuint MaxStandardPageAllocationBytes = 1024 * 1024;
    private const int MinBucketCapacity = 32;
    private const int MinEntryCapacity = 16;

    private static long s_nextTableEpoch;

    [StructLayout(LayoutKind.Sequential)]
    private struct Bucket
    {
        internal uint Hash;
        internal int Index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        internal byte* Pointer;
        internal int Length;
        internal uint Hash;
        internal ulong Prefix8;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PageHeader
    {
        internal PageHeader* Next;
        internal nuint AllocationBytes;
        internal nuint Capacity;
        internal nuint Used;
        internal long MetricsEpoch;
        internal long AllocationOrdinal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackedBlock
    {
        internal void* Pointer;
        internal nuint Bytes;
        internal long MetricsEpoch;
        internal long Ordinal;
    }

    private readonly NativeMemoryBudget? _budget;
    private NativeOwnerThread _owner;
    private NativeFinalizationGuard? _guard;
    private NativeOwnerLifecycle _lifecycle;
    private uint _tableEpoch;
    private long _generation;
    private long _nextOrdinal;

    private Bucket* _buckets;
    private int _bucketCapacity;
    private int _bucketGrowThreshold;
    private TrackedBlock _bucketBlock;

    private Entry* _entries;
    private int _entryCapacity;
    private int _count;
    private TrackedBlock _entryBlock;

    private PageHeader* _firstPage;
    private PageHeader* _currentPage;
    private nuint _nextPageBytes;
    private long _totalUtf8Bytes;
    private long _retainedBytes;

    /// <summary>[wording: NativeUtf8Table default constructor]</summary>
    public NativeUtf8Table()
        : this(budget: null, initialCapacity: 0, isInternal: true)
    {
    }

    /// <summary>[wording: NativeUtf8Table capacity constructor]</summary>
    public NativeUtf8Table(int initialCapacity)
        : this(budget: null, initialCapacity, isInternal: true)
    {
    }

    /// <summary>[wording: NativeUtf8Table budget constructor]</summary>
    public NativeUtf8Table(NativeMemoryBudget budget)
        : this(budget ?? throw new ArgumentNullException(nameof(budget)), initialCapacity: 0, isInternal: true)
    {
    }

    /// <summary>[wording: NativeUtf8Table budget capacity constructor]</summary>
    public NativeUtf8Table(NativeMemoryBudget budget, int initialCapacity)
        : this(budget ?? throw new ArgumentNullException(nameof(budget)), initialCapacity, isInternal: true)
    {
    }

    private NativeUtf8Table(NativeMemoryBudget? budget, int initialCapacity, bool isInternal)
    {
        _ = isInternal;
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        NativeThreadState thread = NativeThreadState.Current;
        Id = NativeOwnerIdentity.Next(thread);
        _budget = budget;
        _owner = new NativeOwnerThread(thread);
        _lifecycle = NativeOwnerLifecycle.Active;
        _tableEpoch = NextTableEpoch();
        _nextPageBytes = MinPageAllocationBytes;
        _guard = NativeFinalizationGuard.Rent(thread, this);

        if (initialCapacity > 0)
        {
            try
            {
                EnsureTableCapacity(initialCapacity);
            }
            catch
            {
                FreeAllStorage();
                _guard.Release(thread);
                _guard = null;
                _lifecycle = NativeOwnerLifecycle.Disposed;
                _tableEpoch = 0;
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
            ValidateActiveOwner(nameof(Count));
            return _count;
        }
    }

    /// <summary>[wording: TotalUtf8Bytes]</summary>
    public long TotalUtf8Bytes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateActiveOwner(nameof(TotalUtf8Bytes));
            return _totalUtf8Bytes;
        }
    }

    /// <summary>[wording: RetainedBytes]</summary>
    public long RetainedBytes
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ValidateActiveOwner(nameof(RetainedBytes));
            return _retainedBytes;
        }
    }

    /// <summary>[wording: IsDisposed]</summary>
    public bool IsDisposed => _lifecycle == NativeOwnerLifecycle.Disposed;

    internal uint TableEpoch => _tableEpoch;

    /// <summary>[wording: indexer]</summary>
    [SuppressMessage("Design", "CA1043:Use Integral Or String Argument For Indexers", Justification = "NativeUtf8Id is the table's generation-checked identifier.")]
    public ReadOnlySpan<byte> this[NativeUtf8Id id]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            uint epoch = _tableEpoch;
            int index = id.Index;
            if (epoch != 0
                && id.Epoch == epoch
                && (uint)index < (uint)_count)
            {
                Entry* e = _entries + index;
                return new ReadOnlySpan<byte>(e->Pointer, e->Length);
            }

            return GetSpanSlow(id, "this[]");
        }
    }

    /// <summary>[wording: Add utf8]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public NativeUtf8Id Add(scoped ReadOnlySpan<byte> utf8)
    {
        if (_tableEpoch == 0)
        {
            ValidateActiveSlow(nameof(Add));
        }

        uint hash = HashAndPrefix(utf8, out ulong prefix);
        return AddCore(utf8, hash, prefix);
    }

    /// <summary>[wording: Add chars]</summary>
    public NativeUtf8Id Add(scoped ReadOnlySpan<char> text)
    {
        ValidateActiveOwner(nameof(Add));
        if (text.IsEmpty)
        {
            uint emptyHash = HashAndPrefix(ReadOnlySpan<byte>.Empty, out ulong emptyPrefix);
            return AddCore(ReadOnlySpan<byte>.Empty, emptyHash, emptyPrefix);
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= StackEncodeBytes)
        {
            Span<byte> scratch = stackalloc byte[StackEncodeBytes];
            int written = Encoding.UTF8.GetBytes(text, scratch);
            ReadOnlySpan<byte> utf8 = scratch.Slice(0, written);
            uint hash = HashAndPrefix(utf8, out ulong prefix);
            return AddCore(utf8, hash, prefix);
        }

        int exactBytes = Encoding.UTF8.GetByteCount(text);
        byte* temp = (byte*)NativeMemory.Alloc((nuint)exactBytes);
        try
        {
            Span<byte> span = new(temp, exactBytes);
            int count = Encoding.UTF8.GetBytes(text, span);
            ReadOnlySpan<byte> encoded = span.Slice(0, count);
            uint h = HashAndPrefix(encoded, out ulong p);
            return AddCore(encoded, h, p);
        }
        finally
        {
            NativeMemory.Free(temp);
        }
    }

    /// <summary>[wording: TryGetId utf8]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetId(scoped ReadOnlySpan<byte> utf8, out NativeUtf8Id id)
    {
        if (_tableEpoch == 0)
        {
            ValidateActiveSlow(nameof(TryGetId));
        }

        uint hash = HashAndPrefix(utf8, out ulong prefix);
        return TryFindExisting(utf8, hash, prefix, out id);
    }

    /// <summary>[wording: TryGetId chars]</summary>
    public bool TryGetId(scoped ReadOnlySpan<char> text, out NativeUtf8Id id)
    {
        ValidateActiveOwner(nameof(TryGetId));
        if (_count == 0)
        {
            id = default;
            return false;
        }

        if (text.IsEmpty)
        {
            uint emptyHash = HashAndPrefix(ReadOnlySpan<byte>.Empty, out ulong emptyPrefix);
            return TryFindExisting(ReadOnlySpan<byte>.Empty, emptyHash, emptyPrefix, out id);
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= StackEncodeBytes)
        {
            Span<byte> scratch = stackalloc byte[StackEncodeBytes];
            int written = Encoding.UTF8.GetBytes(text, scratch);
            ReadOnlySpan<byte> utf8 = scratch.Slice(0, written);
            uint hash = HashAndPrefix(utf8, out ulong prefix);
            return TryFindExisting(utf8, hash, prefix, out id);
        }

        int exactBytes = Encoding.UTF8.GetByteCount(text);
        byte* temp = (byte*)NativeMemory.Alloc((nuint)exactBytes);
        try
        {
            Span<byte> span = new(temp, exactBytes);
            int count = Encoding.UTF8.GetBytes(text, span);
            ReadOnlySpan<byte> encoded = span.Slice(0, count);
            uint h = HashAndPrefix(encoded, out ulong p);
            return TryFindExisting(encoded, h, p, out id);
        }
        finally
        {
            NativeMemory.Free(temp);
        }
    }

    /// <summary>[wording: Contains]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(scoped ReadOnlySpan<byte> utf8) => TryGetId(utf8, out _);

    /// <summary>[wording: Equals id utf8]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(NativeUtf8Id id, scoped ReadOnlySpan<byte> utf8)
    {
        uint epoch = _tableEpoch;
        int index = id.Index;
        if (epoch != 0
            && id.Epoch == epoch
            && (uint)index < (uint)_count)
        {
            Entry* e = _entries + index;
            return e->Length == utf8.Length
                && e->Prefix8 == ReadPrefixOnly(utf8)
                && TailEquals(e->Pointer, utf8);
        }

        ReadOnlySpan<byte> resolved = GetSpanSlow(id, nameof(Equals));
        return resolved.SequenceEqual(utf8);
    }

    /// <summary>[wording: ToString id]</summary>
    public string ToString(NativeUtf8Id id)
    {
        ReadOnlySpan<byte> utf8 = ResolveChecked(id, nameof(ToString));
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    /// <summary>[wording: Reset]</summary>
    public void Reset()
    {
        ValidateActiveOwner(nameof(Reset));
        _generation++;
        _tableEpoch = NextTableEpoch();
        if (_count > 0)
        {
            NativeMemory.Clear(_buckets, (nuint)_bucketCapacity * (nuint)sizeof(Bucket));
            _count = 0;
        }

        for (PageHeader* page = _firstPage; page != null; page = page->Next)
        {
            page->Used = 0;
        }

        _currentPage = _firstPage;
        _totalUtf8Bytes = 0;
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

        _lifecycle = NativeOwnerLifecycle.Disposed;
        _tableEpoch = 0;
        FreeAllStorage();
        _guard?.Release(thread);
        _guard = null;
    }

    void INativeFinalizationTarget.FinalizeNativeStorage()
    {
        _lifecycle = NativeOwnerLifecycle.Disposed;
        _tableEpoch = 0;
        FreeAllStorage();
        _guard = null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateActiveOwner(string operation)
    {
        if (_tableEpoch == 0)
        {
            ValidateActiveSlow(operation);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateIdFast(NativeUtf8Id id, string operation)
    {
        uint epoch = _tableEpoch;
        if (epoch != 0
            && id.Epoch == epoch
            && (uint)id.Index < (uint)_count)
        {
            return;
        }

        _ = GetSpanSlow(id, operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal uint GetCachedHash(NativeUtf8Id id, string operation)
    {
        uint epoch = _tableEpoch;
        int index = id.Index;
        if (epoch != 0
            && id.Epoch == epoch
            && (uint)index < (uint)_count)
        {
            return _entries[index].Hash;
        }

        _ = GetSpanSlow(id, operation);
        return _entries[index].Hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryFindExisting(scoped ReadOnlySpan<byte> utf8, uint hash, ulong prefix, out NativeUtf8Id id)
    {
        int cap = _bucketCapacity;
        if (cap != 0)
        {
            uint mask = (uint)cap - 1;
            uint slot = hash & mask;
            Bucket* buckets = _buckets;
            Entry* entries = _entries;
            while (true)
            {
                Bucket b = buckets[slot];
                if (b.Hash == 0)
                {
                    break;
                }

                if (b.Hash == hash)
                {
                    Entry* e = entries + b.Index;
                    if (e->Length == utf8.Length && e->Prefix8 == prefix && TailEquals(e->Pointer, utf8))
                    {
                        id = new NativeUtf8Id(_tableEpoch, b.Index);
                        return true;
                    }
                }

                slot = (slot + 1) & mask;
            }
        }

        id = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeUtf8Id AddCore(scoped ReadOnlySpan<byte> utf8, uint hash, ulong prefix)
    {
        int cap = _bucketCapacity;
        if (cap != 0)
        {
            uint mask = (uint)cap - 1;
            uint slot = hash & mask;
            Bucket* buckets = _buckets;
            Entry* entries = _entries;
            while (true)
            {
                Bucket b = buckets[slot];
                if (b.Hash == 0)
                {
                    if (_count < _bucketGrowThreshold && _count < _entryCapacity)
                    {
                        return InsertFast(utf8, hash, prefix, slot);
                    }

                    break;
                }

                if (b.Hash == hash)
                {
                    Entry* e = entries + b.Index;
                    if (e->Length == utf8.Length && e->Prefix8 == prefix && TailEquals(e->Pointer, utf8))
                    {
                        return new NativeUtf8Id(_tableEpoch, b.Index);
                    }
                }

                slot = (slot + 1) & mask;
            }
        }

        return InsertWithGrowth(utf8, hash, prefix);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeUtf8Id InsertFast(scoped ReadOnlySpan<byte> utf8, uint hash, ulong prefix, uint slot)
    {
        byte* dst = AllocateUtf8Bytes(utf8);
        int index = _count;
        Entry* e = _entries + index;
        e->Pointer = dst;
        e->Length = utf8.Length;
        e->Hash = hash;
        e->Prefix8 = prefix;
        _buckets[slot] = new Bucket { Hash = hash, Index = index };
        _count = index + 1;
        return new NativeUtf8Id(_tableEpoch, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeUtf8Id InsertWithGrowth(scoped ReadOnlySpan<byte> utf8, uint hash, ulong prefix)
    {
        if (_count == int.MaxValue)
        {
            throw new InvalidOperationException("NativeUtf8Table reached the maximum entry count.");
        }

        EnsureTableCapacity(_count + 1);
        uint mask = (uint)_bucketCapacity - 1;
        uint slot = hash & mask;
        while (_buckets[slot].Hash != 0)
        {
            slot = (slot + 1) & mask;
        }

        return InsertFast(utf8, hash, prefix, slot);
    }

    private void EnsureTableCapacity(int requiredEntries)
    {
        if (requiredEntries > _entryCapacity)
        {
            int newEntryCap = _entryCapacity == 0 ? MinEntryCapacity : _entryCapacity;
            while (newEntryCap < requiredEntries)
            {
                newEntryCap = newEntryCap <= int.MaxValue / 2 ? newEntryCap * 2 : int.MaxValue;
            }

            nuint newEntryBytes = checked((nuint)newEntryCap * (nuint)sizeof(Entry));
            TrackedBlock nextEntries = AllocateTrackedBlock(newEntryBytes, zeroed: false, nameof(Add));
            if (_count > 0)
            {
                Buffer.MemoryCopy(_entries, nextEntries.Pointer, newEntryBytes, (nuint)_count * (nuint)sizeof(Entry));
            }

            FreeTrackedBlock(ref _entryBlock);
            _entryBlock = nextEntries;
            _entries = (Entry*)nextEntries.Pointer;
            _entryCapacity = newEntryCap;
        }

        if (requiredEntries > _bucketGrowThreshold)
        {
            // Keep load factor <= 75%: capacity >= ceil(requiredEntries * 4 / 3).
            long minBuckets = ((long)requiredEntries * 4 + 2) / 3;
            if (minBuckets < MinBucketCapacity)
            {
                minBuckets = MinBucketCapacity;
            }

            ulong pow2 = BitOperations.RoundUpToPowerOf2((ulong)minBuckets);
            if (pow2 > (ulong)(int.MaxValue / 2 + 1))
            {
                throw new InvalidOperationException("NativeUtf8Table bucket capacity overflowed.");
            }

            int newBucketCap = (int)pow2;
            nuint newBucketBytes = checked((nuint)newBucketCap * (nuint)sizeof(Bucket));
            TrackedBlock nextBuckets = AllocateTrackedBlock(newBucketBytes, zeroed: true, nameof(Add));
            Bucket* dst = (Bucket*)nextBuckets.Pointer;
            uint mask = (uint)newBucketCap - 1;
            for (int i = 0; i < _count; i++)
            {
                uint h = _entries[i].Hash;
                uint s = h & mask;
                while (dst[s].Hash != 0)
                {
                    s = (s + 1) & mask;
                }

                dst[s] = new Bucket { Hash = h, Index = i };
            }

            FreeTrackedBlock(ref _bucketBlock);
            _bucketBlock = nextBuckets;
            _buckets = dst;
            _bucketCapacity = newBucketCap;
            _bucketGrowThreshold = (newBucketCap * 3) >> 2;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte* AllocateUtf8Bytes(scoped ReadOnlySpan<byte> utf8)
    {
        int len = utf8.Length;
        if (len == 0)
        {
            return null;
        }

        nuint needed = (nuint)len;
        PageHeader* cur = _currentPage;
        if (cur != null && needed <= cur->Capacity - cur->Used)
        {
            byte* dst = (byte*)cur + PageHeaderBytes + cur->Used;
            cur->Used += needed;
            _totalUtf8Bytes += len;
            utf8.CopyTo(new Span<byte>(dst, len));
            return dst;
        }

        return AllocateUtf8BytesSlow(utf8);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte* AllocateUtf8BytesSlow(scoped ReadOnlySpan<byte> utf8)
    {
        nuint needed = (nuint)utf8.Length;

        // Walk any retained pages from a previous Reset() first before allocating a new native page.
        if (_currentPage != null)
        {
            for (PageHeader* next = _currentPage->Next; next != null; next = next->Next)
            {
                if (needed <= next->Capacity - next->Used)
                {
                    _currentPage = next;
                    byte* reused = (byte*)next + PageHeaderBytes + next->Used;
                    next->Used += needed;
                    _totalUtf8Bytes += utf8.Length;
                    utf8.CopyTo(new Span<byte>(reused, utf8.Length));
                    return reused;
                }
            }
        }

        nuint minAlloc = checked(PageHeaderBytes + needed);
        nuint allocBytes = _nextPageBytes;
        if (allocBytes < minAlloc)
        {
            allocBytes = minAlloc <= MaxStandardPageAllocationBytes
                ? (nuint)BitOperations.RoundUpToPowerOf2(minAlloc)
                : minAlloc;
        }

        TrackedBlock block = AllocateTrackedBlock(allocBytes, zeroed: false, nameof(Add));
        // Grow only after an acquired page, so refused requests do not raise what the next one asks for.
        if (_nextPageBytes < MaxStandardPageAllocationBytes)
        {
            nuint doubled = _nextPageBytes * 2;
            _nextPageBytes = doubled > MaxStandardPageAllocationBytes ? MaxStandardPageAllocationBytes : doubled;
        }

        PageHeader* page = (PageHeader*)block.Pointer;
        page->Next = null;
        page->AllocationBytes = block.Bytes;
        page->Capacity = block.Bytes - PageHeaderBytes;
        page->Used = needed;
        page->MetricsEpoch = block.MetricsEpoch;
        page->AllocationOrdinal = block.Ordinal;

        if (_firstPage == null)
        {
            _firstPage = page;
            _currentPage = page;
        }
        else
        {
            // Link at the tail of the page list so retained pages stay chained for Reset().
            PageHeader* tail = _currentPage != null ? _currentPage : _firstPage;
            while (tail->Next != null)
            {
                tail = tail->Next;
            }

            tail->Next = page;
            _currentPage = page;
        }

        byte* dst = (byte*)page + PageHeaderBytes;
        _totalUtf8Bytes += utf8.Length;
        utf8.CopyTo(new Span<byte>(dst, utf8.Length));
        return dst;
    }

    private TrackedBlock AllocateTrackedBlock(nuint byteLength, bool zeroed, string operation)
    {
        long ordinal = checked(_nextOrdinal + 1);
        _budget?.Reserve(byteLength, Id);
        void* mem = null;
        long metricsEpoch = 0;
        bool recorded = false;
        bool committed = false;
        try
        {
            if (NativeMemoryTestHooks.ConsumeForcedFailure())
            {
                throw new NativeAllocationFailedException(byteLength, OwnerKind, _generation, operation, _lifecycle);
            }

            mem = zeroed ? NativeMemory.AllocZeroed(byteLength) : NativeMemory.Alloc(byteLength);
            if (mem == null)
            {
                throw new NativeAllocationFailedException(byteLength, OwnerKind, _generation, operation, _lifecycle);
            }

            _nextOrdinal = ordinal;
            metricsEpoch = NativeMemoryAccounting.RecordAllocation(byteLength, zeroed);
            recorded = true;
            _budget?.Commit(byteLength, Id, allocationOrdinal: ordinal);
            committed = true;
            _retainedBytes = checked(_retainedBytes + (long)byteLength);
            return new TrackedBlock
            {
                Pointer = mem,
                Bytes = byteLength,
                MetricsEpoch = metricsEpoch,
                Ordinal = ordinal,
            };
        }
        catch (OutOfMemoryException ex)
        {
            throw new NativeAllocationFailedException(byteLength, OwnerKind, _generation, operation, _lifecycle, ex);
        }
        finally
        {
            if (!committed)
            {
                if (mem != null)
                {
                    NativeMemory.Free(mem);
                    if (recorded)
                    {
                        NativeMemoryAccounting.RecordFree(byteLength, detached: false, metricsEpoch);
                    }
                }

                _budget?.Cancel(byteLength, Id);
            }
        }
    }

    private void FreeTrackedBlock(ref TrackedBlock block)
    {
        if (block.Pointer == null)
        {
            return;
        }

        void* ptr = block.Pointer;
        nuint bytes = block.Bytes;
        long epoch = block.MetricsEpoch;
        long ordinal = block.Ordinal;
        block = default;

        NativeMemory.Free(ptr);
        NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
        _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
        _retainedBytes -= (long)bytes;
    }

    private void FreeAllStorage()
    {
        FreeTrackedBlock(ref _bucketBlock);
        _buckets = null;
        _bucketCapacity = 0;
        _bucketGrowThreshold = 0;

        FreeTrackedBlock(ref _entryBlock);
        _entries = null;
        _entryCapacity = 0;
        _count = 0;

        for (PageHeader* page = _firstPage, next; page != null; page = next)
        {
            next = page->Next;
            nuint bytes = page->AllocationBytes;
            long epoch = page->MetricsEpoch;
            long ordinal = page->AllocationOrdinal;
            NativeMemory.Free(page);
            NativeMemoryAccounting.RecordFree(bytes, detached: false, epoch);
            _budget?.Release(bytes, Id, allocationOrdinal: ordinal);
            _retainedBytes -= (long)bytes;
        }

        _firstPage = null;
        _currentPage = null;
        _totalUtf8Bytes = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> ResolveChecked(NativeUtf8Id id, string operation)
    {
        uint epoch = _tableEpoch;
        int index = id.Index;
        if (epoch != 0
            && id.Epoch == epoch
            && (uint)index < (uint)_count)
        {
            Entry* e = _entries + index;
            return new ReadOnlySpan<byte>(e->Pointer, e->Length);
        }

        return GetSpanSlow(id, operation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ReadOnlySpan<byte> GetSpanSlow(NativeUtf8Id id, string operation)
    {
        ValidateActiveSlow(operation);
        if (id.IsNull)
        {
            throw new NativeAllocationUninitializedException(nameof(NativeUtf8Id), operation);
        }

        if (id.Epoch != _tableEpoch || (uint)id.Index >= (uint)_count)
        {
            throw new NativeAllocationStateException(
                $"NativeUtf8Table.{operation} rejected an identifier from another table or a reset generation.",
                OwnerKind,
                generation: 0,
                currentGeneration: _generation,
                operation,
                activeOperationCount: 0,
                allocationId: 0,
                _lifecycle);
        }

        Entry* e = _entries + id.Index;
        return new ReadOnlySpan<byte>(e->Pointer, e->Length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ValidateActiveSlow(string operation)
    {
        if (_lifecycle == NativeOwnerLifecycle.Disposed)
        {
            throw new NativeAllocationDisposedException(
                $"NativeUtf8Table.{operation} cannot run after the table has been disposed.",
                OwnerKind,
                _generation,
                _generation,
                operation,
                activeOperationCount: 0,
                allocationId: 0,
                _lifecycle);
        }
    }

    [DoesNotReturn]
    private void ThrowWrongThread(string operation) =>
        throw new NativeAllocationStateException(
            $"NativeUtf8Table.{operation} must run on the thread that created the table.",
            OwnerKind,
            _generation,
            _generation,
            operation,
            activeOperationCount: 0,
            allocationId: 0,
            _lifecycle);

    private static uint NextTableEpoch()
    {
        long next = Interlocked.Increment(ref s_nextTableEpoch);
        if ((ulong)next >= uint.MaxValue)
        {
            throw new InvalidOperationException("NativeUtf8Table epoch space exhausted.");
        }

        return (uint)next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint HashAndPrefix(scoped ReadOnlySpan<byte> utf8, out ulong prefix)
    {
        int len = utf8.Length;
        if (len == 0)
        {
            prefix = 0;
            return 0x811C_9DC5u;
        }

        ref byte src = ref MemoryMarshal.GetReference(utf8);
        ulong acc;
        if (len >= sizeof(ulong))
        {
            ulong lo = Unsafe.ReadUnaligned<ulong>(ref src);
            prefix = lo;
            if (len <= 2 * sizeof(ulong))
            {
                ulong hi = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, len - sizeof(ulong)));
                acc = (lo * 0xBF58_476D_1CE4_E5B9UL) ^ (hi * 0x94D0_49BB_1331_11EBUL) ^ (uint)len;
            }
            else
            {
                return HashLong(ref src, len, lo);
            }
        }
        else if (len >= sizeof(uint))
        {
            uint lo = Unsafe.ReadUnaligned<uint>(ref src);
            uint hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, len - sizeof(uint)));
            ulong packed = ((ulong)hi << 32) | lo;
            prefix = packed;
            acc = packed ^ ((ulong)(uint)len * 0x9E37_79B9_7F4A_7C15UL);
        }
        else
        {
            uint b0 = src;
            uint b1 = Unsafe.Add(ref src, len >> 1);
            uint b2 = Unsafe.Add(ref src, len - 1);
            ulong packed = b0 | (b1 << 8) | (b2 << 16);
            prefix = packed;
            acc = packed | ((ulong)(uint)len << 24);
        }

        acc ^= acc >> 30;
        acc *= 0xBF58_476D_1CE4_E5B9UL;
        uint h = (uint)(acc >> 32) ^ (uint)acc;
        return h == 0 ? 1u : h;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint HashLong(ref byte src, int len, ulong first8)
    {
        ulong acc1 = first8 * 0xBF58_476D_1CE4_E5B9UL;
        ulong acc2 = (uint)len * 0x9E37_79B9_7F4A_7C15UL;
        int offset = sizeof(ulong);
        while (offset + (2 * sizeof(ulong)) <= len)
        {
            ulong w0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset));
            ulong w1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset + sizeof(ulong)));
            acc1 = BitOperations.RotateLeft(acc1 + w0 * 0xBF58_476D_1CE4_E5B9UL, 27) * 0x94D0_49BB_1331_11EBUL;
            acc2 = BitOperations.RotateLeft(acc2 + w1 * 0x94D0_49BB_1331_11EBUL, 31) * 0xBF58_476D_1CE4_E5B9UL;
            offset += 2 * sizeof(ulong);
        }

        if (offset + sizeof(ulong) <= len)
        {
            ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, offset));
            acc1 ^= w * 0xBF58_476D_1CE4_E5B9UL;
        }

        ulong tail = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, len - sizeof(ulong)));
        ulong mix = acc1 ^ acc2 ^ (tail * 0x9E37_79B9_7F4A_7C15UL);
        mix ^= mix >> 30;
        mix *= 0xBF58_476D_1CE4_E5B9UL;
        uint h = (uint)(mix >> 32) ^ (uint)mix;
        return h == 0 ? 1u : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ReadPrefixOnly(scoped ReadOnlySpan<byte> utf8)
    {
        int len = utf8.Length;
        if (len == 0)
        {
            return 0;
        }

        ref byte src = ref MemoryMarshal.GetReference(utf8);
        if (len >= sizeof(ulong))
        {
            return Unsafe.ReadUnaligned<ulong>(ref src);
        }

        if (len >= sizeof(uint))
        {
            uint lo = Unsafe.ReadUnaligned<uint>(ref src);
            uint hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref src, len - sizeof(uint)));
            return ((ulong)hi << 32) | lo;
        }

        uint b0 = src;
        uint b1 = Unsafe.Add(ref src, len >> 1);
        uint b2 = Unsafe.Add(ref src, len - 1);
        return b0 | (b1 << 8) | (b2 << 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TailEquals(byte* stored, scoped ReadOnlySpan<byte> utf8)
    {
        int len = utf8.Length;
        if (len <= sizeof(ulong))
        {
            return true;
        }

        ref byte src = ref MemoryMarshal.GetReference(utf8);
        if (len <= 2 * sizeof(ulong))
        {
            return Unsafe.ReadUnaligned<ulong>(stored + len - sizeof(ulong))
                == Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref src, len - sizeof(ulong)));
        }

        return new ReadOnlySpan<byte>(stored + sizeof(ulong), len - sizeof(ulong)).SequenceEqual(utf8.Slice(sizeof(ulong)));
    }
}
