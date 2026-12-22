using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

[InlineArray(32)]
internal struct NativeBlockHeads
{
    private nint _head;
}

[StructLayout(LayoutKind.Auto)]
internal readonly struct NativeBlockLease
{
    internal readonly nint Pointer;
    internal readonly uint Gen;
    internal readonly int Bytes;

    internal NativeBlockLease(nint pointer, uint gen, int bytes)
    {
        Pointer = pointer;
        Gen = gen;
        Bytes = bytes;
    }
}

[StructLayout(LayoutKind.Sequential, Size = 64)]
internal struct NativeBlockChunkHeader
{
    internal int Class;
    internal int Shift;
    internal int FirstOffset;
    internal int Live;
    internal int BlockCount;
    internal int Retired;
    internal nint Next;
    internal nint Prev;
    internal long Epoch;
    internal uint ChunkId;
    internal uint TableEpoch;
    internal long Ordinal;
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct NativeBlockChunkEntry
{
    internal nint Chunk;
    internal uint Epoch;
    internal uint NextFree;
}

[StructLayout(LayoutKind.Sequential, Size = 64)]
internal struct NativeBlockLargeHeader
{
    internal uint Gen;
    internal int Class;
    internal nint Next;
    internal nint Prev;
    internal long Epoch;
    internal nuint AllocationBytes;
}

// Owner-thread block pool kernel; not thread-safe. Sizes are in bytes (see class computation).
internal sealed unsafe class NativeBlockPoolCore
{
    internal const int ChunkBytes = 65536;
    internal const nuint ChunkMask = ChunkBytes - 1;
    internal const int MinClass = 6;
    internal const int MaxChunkClass = 14;
    internal const int LargeClass = 15;
    internal const int MaxChunkBlockBytes = 1 << MaxChunkClass;
    internal const uint RetireGen = 0xFFFFFFFEu;
    private const int HeaderBytes = 64;

    private NativeBlockHeads _heads;
    private nint _chunks;
    private nint _larges;
    private int _chunkCount;
    private int _largeCount;
    private int _retired;
    private long _allocatedBytes;
    private int _chunkFrees;
    private int _largeFrees;
    internal uint InitialGenForTest;
    internal Action<nint>? BeforeChunkFreeForTest;
    internal List<nint>? ReadLogForTest;

    private const int PageShift = 8;
    private const int PageSize = 1 << PageShift;
    private const uint PageMask = (1u << PageShift) - 1;
    private const int PageCount = 1024;
    private const uint NoEntry = uint.MaxValue;
    private nint* _pages;
    private uint _entryCount;
    private uint _entryFree = NoEntry;
    private uint _epochFloor;

    internal int ChunkCount => _chunkCount;
    internal int LargeCount => _largeCount;
    internal int RetiredBlocks => _retired;
    internal long AllocatedBytes => _allocatedBytes;
    internal int ChunkFrees => _chunkFrees;
    internal int LargeFrees => _largeFrees;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ClassOf(int bytes) => 32 - BitOperations.LeadingZeroCount(((uint)bytes - 1) | 63u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref nint Head(int c) => ref Unsafe.Add(ref Unsafe.As<NativeBlockHeads, nint>(ref _heads), c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NativeBlockLease Rent(int bytes)
    {
        if ((uint)(bytes - 1) >= MaxChunkBlockBytes)
        {
            return RentSlow(bytes);
        }

        ref nint head = ref Head(ClassOf(bytes));
        nint p = head;
        if (p == 0)
        {
            return RentRefill(bytes);
        }

        head = *(nint*)p;
        return Lease(p, bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeBlockLease Lease(nint p, int bytes)
    {
        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(p & ~(nint)ChunkMask);
        uint* gens = (uint*)(h + 1);
        uint* g = gens + ((nuint)(p - (nint)h - h->FirstOffset) >> h->Shift);
        uint gen = *g | 1u;
        *g = gen;
        h->Live++;
        return new NativeBlockLease(p, gen, bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Return(in NativeBlockLease lease)
    {
        int bytes = lease.Bytes;
        if ((uint)(bytes - 1) >= MaxChunkBlockBytes)
        {
            ReturnSlow(lease);
            return;
        }

        nint p = lease.Pointer;
        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(p & ~(nint)ChunkMask);
        uint* g = (uint*)(h + 1) + ((nuint)(p - (nint)h - h->FirstOffset) >> h->Shift);
        uint cur = *g;
        // Mismatch (double or stale return) or a gen whose next value reaches the retire limit.
        if (((cur ^ lease.Gen) != 0) | (cur >= RetireGen - 1))
        {
            ReturnChunkRare(lease, h, g);
            return;
        }

        *g = cur + 1;
        h->Live--;
        ref nint head = ref Head(ClassOf(bytes));
        *(nint*)p = head;
        head = p;
    }

    private void ReturnChunkRare(in NativeBlockLease lease, NativeBlockChunkHeader* h, uint* g)
    {
        uint cur = *g;
        if (cur != lease.Gen)
        {
            ThrowBadReturn();
        }

        *g = cur + 1;
        h->Live--;
        if (cur >= RetireGen - 1)
        {
            _retired++;
            if (++h->Retired == h->BlockCount)
            {
                FreeChunk(h);
            }

            return;
        }

        ref nint head = ref Head(ClassOf(lease.Bytes));
        *(nint*)lease.Pointer = head;
        head = lease.Pointer;
    }

    private NativeBlockLease RentSlow(int bytes)
    {
        if (bytes == 0)
        {
            return default;
        }

        ArgumentOutOfRangeException.ThrowIfNegative(bytes);

        int c = ClassOf(bytes);
        ref nint head = ref Head(c);
        nint p = head;
        if (p != 0)
        {
            head = *(nint*)p;
            NativeBlockLargeHeader* lh = (NativeBlockLargeHeader*)(p - HeaderBytes);
            uint gen = lh->Gen | 1u;
            lh->Gen = gen;
            return new NativeBlockLease(p, gen, bytes);
        }

        nuint size = (nuint)1 << c;
        nuint total = size + HeaderBytes;
        void* mem = NativeMemory.AlignedAlloc(total, HeaderBytes);
        if (mem == null)
        {
            throw AllocationFailure();
        }

        long epoch = NativeMemoryAccounting.RecordAllocation(total, zeroed: false);
        NativeBlockLargeHeader* h = (NativeBlockLargeHeader*)mem;
        h->Gen = InitialGenForTest | 1u;
        h->Class = c;
        h->Prev = 0;
        h->Next = _larges;
        if (_larges != 0)
        {
            ((NativeBlockLargeHeader*)_larges)->Prev = (nint)h;
        }

        h->Epoch = epoch;
        h->AllocationBytes = total;
        _larges = (nint)h;
        _largeCount++;
        _allocatedBytes += (long)total;
        return new NativeBlockLease((nint)mem + HeaderBytes, h->Gen, bytes);
    }

    private void ReturnSlow(in NativeBlockLease lease)
    {
        int bytes = lease.Bytes;
        if (bytes == 0)
        {
            return;
        }

        if (bytes < 0)
        {
            ThrowBadReturn();
        }

        NativeBlockLargeHeader* h = (NativeBlockLargeHeader*)(lease.Pointer - HeaderBytes);
        uint cur = h->Gen;
        if (cur != lease.Gen)
        {
            ThrowBadReturn();
        }

        h->Gen = cur + 1;
        if (cur >= RetireGen - 1)
        {
            _retired++;
            FreeLarge(h);
            return;
        }

        ref nint head = ref Head(h->Class);
        *(nint*)lease.Pointer = head;
        head = lease.Pointer;
    }

    private NativeBlockLease RentRefill(int bytes)
    {
        int c = ClassOf(bytes);
        int size = 1 << c;
        int n = (ChunkBytes - HeaderBytes) / size;
        int first;
        while (true)
        {
            first = HeaderBytes + ((n * 4 + 63) & ~63);
            if (first + n * size <= ChunkBytes)
            {
                break;
            }

            n--;
        }

        void* mem = NativeMemory.AlignedAlloc(ChunkBytes, ChunkBytes);
        if (mem == null)
        {
            throw AllocationFailure();
        }

        uint tableEpoch;
        uint chunkId;
        try
        {
            chunkId = AllocEntry((nint)mem, out tableEpoch);
        }
        catch
        {
            NativeMemory.AlignedFree(mem);
            throw;
        }

        long epoch = NativeMemoryAccounting.RecordAllocation(ChunkBytes, zeroed: false);
        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)mem;
        h->ChunkId = chunkId;
        h->TableEpoch = tableEpoch;
        h->Class = c;
        h->Shift = c;
        h->FirstOffset = first;
        h->Live = 0;
        h->BlockCount = n;
        h->Retired = 0;
        h->Prev = 0;
        h->Next = _chunks;
        if (_chunks != 0)
        {
            ((NativeBlockChunkHeader*)_chunks)->Prev = (nint)h;
        }

        h->Epoch = epoch;
        NativeMemory.Clear(h + 1, (nuint)(first - HeaderBytes));
        if (InitialGenForTest != 0)
        {
            new Span<uint>(h + 1, n).Fill(InitialGenForTest);
        }

        _chunks = (nint)h;
        _chunkCount++;
        _allocatedBytes += ChunkBytes;

        byte* blocks = (byte*)mem + first;
        for (int i = 1; i < n - 1; i++)
        {
            *(nint*)(blocks + i * size) = (nint)(blocks + (i + 1) * size);
        }

        *(nint*)(blocks + (n - 1) * size) = Head(c);
        Head(c) = (nint)(blocks + size);
        return Lease((nint)blocks, bytes);
    }

    private NativeBlockChunkEntry* Entry(uint id) =>
        (NativeBlockChunkEntry*)_pages[id >> PageShift] + (id & PageMask);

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
                throw AllocationFailure();
            }

            if (_pages == null)
            {
                _pages = (nint*)NativeMemory.AllocZeroed(PageCount, (nuint)sizeof(nint));
            }

            if (_pages[id >> PageShift] == 0)
            {
                void* page = NativeMemory.AlignedAlloc((nuint)(sizeof(NativeBlockChunkEntry) << PageShift), 64);
                if (page == null)
                {
                    throw AllocationFailure();
                }

                NativeMemory.Clear(page, (nuint)(sizeof(NativeBlockChunkEntry) << PageShift));
                _pages[id >> PageShift] = (nint)page;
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

    // Reads the table first; chunk memory is read only after the entry's epoch matches.
    internal bool TryResolve(uint chunkId, uint epoch, uint slot, uint gen, out nint pointer)
    {
        pointer = 0;
        if (chunkId >= _entryCount)
        {
            return false;
        }

        NativeBlockChunkEntry* e = Entry(chunkId);
        if (e->Epoch != epoch || (epoch & 1) == 0)
        {
            return false;
        }

        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)e->Chunk;
        List<nint>? log = ReadLogForTest;
        log?.Add((nint)(&h->BlockCount));
        if (slot >= (uint)h->BlockCount)
        {
            return false;
        }

        uint* g = (uint*)(h + 1) + slot;
        log?.Add((nint)g);
        if (*g != gen || (gen & 1) == 0)
        {
            return false;
        }

        log?.Add((nint)(&h->FirstOffset));
        pointer = (nint)h + h->FirstOffset + ((nint)slot << h->Shift);
        return true;
    }

    internal bool DescribeForTest(in NativeBlockLease lease, out uint chunkId, out uint epoch, out uint slot)
    {
        chunkId = epoch = slot = 0;
        if ((uint)(lease.Bytes - 1) >= MaxChunkBlockBytes)
        {
            return false;
        }

        NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(lease.Pointer & ~(nint)ChunkMask);
        chunkId = h->ChunkId;
        epoch = h->TableEpoch;
        slot = (uint)((nuint)(lease.Pointer - (nint)h - h->FirstOffset) >> h->Shift);
        return true;
    }

    private void FreeChunk(NativeBlockChunkHeader* h)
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

        long epoch = h->Epoch;
        ReleaseEntry(h->ChunkId);
        BeforeChunkFreeForTest?.Invoke((nint)h);
        NativeMemory.AlignedFree(h);
        NativeMemoryAccounting.RecordFree(ChunkBytes, detached: false, epoch);
        _chunkCount--;
        _chunkFrees++;
        _allocatedBytes -= ChunkBytes;
    }

    private void FreeLarge(NativeBlockLargeHeader* h)
    {
        nint prev = h->Prev;
        nint next = h->Next;
        if (prev != 0)
        {
            ((NativeBlockLargeHeader*)prev)->Next = next;
        }
        else
        {
            _larges = next;
        }

        if (next != 0)
        {
            ((NativeBlockLargeHeader*)next)->Prev = prev;
        }

        long epoch = h->Epoch;
        nuint total = h->AllocationBytes;
        NativeMemory.AlignedFree(h);
        NativeMemoryAccounting.RecordFree(total, detached: false, epoch);
        _largeCount--;
        _largeFrees++;
        _allocatedBytes -= (long)total;
    }

    internal void FreeAll()
    {
        nint c = _chunks;
        while (c != 0)
        {
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)c;
            nint next = h->Next;
            long epoch = h->Epoch;
            BeforeChunkFreeForTest?.Invoke((nint)h);
            NativeMemory.AlignedFree(h);
            NativeMemoryAccounting.RecordFree(ChunkBytes, detached: false, epoch);
            c = next;
        }

        c = _larges;
        while (c != 0)
        {
            NativeBlockLargeHeader* h = (NativeBlockLargeHeader*)c;
            nint next = h->Next;
            long epoch = h->Epoch;
            nuint total = h->AllocationBytes;
            NativeMemory.AlignedFree(h);
            NativeMemoryAccounting.RecordFree(total, detached: false, epoch);
            c = next;
        }

        if (_pages != null)
        {
            for (int i = 0; i < PageCount; i++)
            {
                if (_pages[i] != 0)
                {
                    NativeBlockChunkEntry* page = (NativeBlockChunkEntry*)_pages[i];
                    for (int j = 0; j < PageSize; j++)
                    {
                        // Later chunks must start above every epoch a stale handle could carry.
                        _epochFloor = Math.Max(_epochFloor, (page[j].Epoch + 1) & ~1u);
                    }

                    NativeMemory.AlignedFree(page);
                }
            }

            NativeMemory.Free(_pages);
            _pages = null;
        }

        _entryCount = 0;
        _entryFree = NoEntry;
        _heads = default;
        _chunks = 0;
        _larges = 0;
        _chunkCount = 0;
        _largeCount = 0;
        _allocatedBytes = 0;
    }

    // Test hooks and slow diagnostics.
    internal int ChunksOfClass(int c)
    {
        int n = 0;
        for (nint h = _chunks; h != 0; h = ((NativeBlockChunkHeader*)h)->Next)
        {
            if (((NativeBlockChunkHeader*)h)->Class == c)
            {
                n++;
            }
        }

        return n;
    }

    internal int LiveBlocks()
    {
        int live = 0;
        for (nint c = _chunks; c != 0; c = ((NativeBlockChunkHeader*)c)->Next)
        {
            live += ((NativeBlockChunkHeader*)c)->Live;
        }

        for (nint c = _larges; c != 0; c = ((NativeBlockLargeHeader*)c)->Next)
        {
            if ((((NativeBlockLargeHeader*)c)->Gen & 1) != 0)
            {
                live++;
            }
        }

        return live;
    }

    internal NativeBlockLease ForceGenForTest(in NativeBlockLease lease, uint gen)
    {
        if ((uint)(lease.Bytes - 1) >= MaxChunkBlockBytes)
        {
            ((NativeBlockLargeHeader*)(lease.Pointer - HeaderBytes))->Gen = gen;
        }
        else
        {
            nint p = lease.Pointer;
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)(p & ~(nint)ChunkMask);
            ((uint*)(h + 1))[(nuint)(p - (nint)h - h->FirstOffset) >> h->Shift] = gen;
        }

        return new NativeBlockLease(lease.Pointer, gen, lease.Bytes);
    }

    private static NativeAllocationFailedException AllocationFailure() =>
        new(ChunkBytes, nameof(NativeBlockPoolCore), 0, "BlockPoolAllocate", NativeOwnerLifecycle.Active);

    private static void ThrowBadReturn() =>
        throw new InvalidOperationException("The block was already returned or the lease is stale.");
}
