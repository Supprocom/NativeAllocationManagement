using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Performance;

// Step A floor: minimal compile-time-only handoff capability (pointer + length, 16 bytes,
// zero runtime control record, zero per-item cross-core control writes).
// - Small/medium buckets (64 B .. 256 KiB): flat unmanaged TLS pointer cursors (0 bounds checks)
//   + 2 MiB THP super-slabs for <= 16 KiB classes (1 DTLB entry, exact 64B+ stride, 0 glibc header/arena scatter).
// - Large buckets (>= 512 KiB): direct LIFO depot reuse keeping active THP blocks L3-hot.
[StructLayout(LayoutKind.Sequential)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "Linear handoff capability has no value-equality contract.")]
internal readonly unsafe struct NativeHandoffFloor<T>
    where T : unmanaged
{
    private readonly nint _pointer;
    private readonly int _length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeHandoffFloor(nint pointer, int length)
    {
        _pointer = pointer;
        _length = length;
    }

    internal int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<T> AsSpan() => new((void*)_pointer, _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativeHandoffFloor<T> CreateUninitialized(int length)
    {
        if (length <= 0)
        {
            if (length == 0)
            {
                return default;
            }

            ThrowNegative(length);
        }

        nuint bytes = (nuint)(uint)length * (nuint)Unsafe.SizeOf<T>();
        return new NativeHandoffFloor<T>(NativeHandoffFloorAllocator.Acquire(bytes), length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativeHandoffFloor<T> Create(int length, T value)
    {
        if (length <= 0)
        {
            if (length == 0)
            {
                return default;
            }

            ThrowNegative(length);
        }

        nuint bytes = (nuint)(uint)length * (nuint)Unsafe.SizeOf<T>();
        nint ptr = NativeHandoffFloorAllocator.Acquire(bytes);
        MemoryMarshal.CreateSpan(ref Unsafe.AsRef<T>((void*)ptr), length).Fill(value);
        return new NativeHandoffFloor<T>(ptr, length);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNegative(int length) =>
        ArgumentOutOfRangeException.ThrowIfNegative(length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Release()
    {
        nint ptr = _pointer;
        if (ptr != 0)
        {
            nuint bytes = (nuint)(uint)_length * (nuint)Unsafe.SizeOf<T>();
            NativeHandoffFloorAllocator.Release(ptr, bytes);
        }
    }
}

internal static unsafe class NativeHandoffFloorAllocator
{
    private const int BucketCount = 19;          // 64 B (2^6) .. 16 MiB (2^24)
    private const int MaxMagazineBucket = 12;    // <= 256 KiB use flat unmanaged TLS cursors
    private const int MaxSuperSlabBucket = 8;    // <= 16 KiB carve blocks from 2 MiB THP super-slabs
    private const nuint MaxPooledBytes = 1u << 24;
    private const int LinuxMadvHugePage = 14;
    private const nuint PageAlignment = 4096;
    private const nuint HugePageAlignment = 2 * 1024 * 1024;
    private const nuint SuperSlabBytes = 2 * 1024 * 1024;

    private static readonly BucketDepot[] s_depots = CreateDepots();
    private static int s_trimmerStarted;
    private static long s_lastTrimMs = Environment.TickCount64;

    // 32-byte power-of-two stride (`bucket << 5`) for single-shift indexing with zero bounds checks.
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    internal struct MagCursor
    {
        internal nint* Cur;
        internal nint* Base;
        internal nint* End;
        internal int BatchSize;
        internal int Pad;
    }

    private static class Tls
    {
        // Direct raw pointer to this thread's 13 MagCursor headers (Cursors[0] is <= 64 B at offset 0).
        [ThreadStatic]
        internal static MagCursor* Cursors;

        [ThreadStatic]
        internal static ThreadCursorOwner? Owner;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BatchSizeForBucket(int bucket)
    {
        if (bucket == 0) return 32;  // 64 B: 2 KiB per magazine stays L1-resident
        if (bucket <= 7) return 32;  // 128 B .. 8 KiB
        if (bucket <= 9) return 16;  // 16 .. 32 KiB
        if (bucket <= 11) return 8;  // 64 .. 128 KiB
        if (bucket == 12) return 4;  // 256 KiB
        return 1;                    // >= 512 KiB: direct LIFO
    }

    private static int MaxDepotSlotsForBucket(int bucket)
    {
        long classBytes = 64L << bucket;
        if (bucket <= MaxSuperSlabBucket)
        {
            // Super-slab backed blocks live inside persistent 2 MiB THP slabs; never discard individual carved slots.
            return 65536;
        }

        if (bucket <= MaxMagazineBucket)
        {
            return (int)Math.Clamp((16L * 1024 * 1024) / classBytes, 192, 4096);
        }

        return bucket <= 15 ? 80 : 16;
    }

    private static BucketDepot[] CreateDepots()
    {
        BucketDepot[] depots = new BucketDepot[BucketCount];
        for (int b = 0; b < BucketCount; b++)
        {
            depots[b] = new BucketDepot(
                bucket: b,
                classBytes: (nuint)64 << b,
                maxSlots: MaxDepotSlotsForBucket(b));
        }

        return depots;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static nint Acquire(nuint byteLength)
    {
        if (byteLength <= 64)
        {
            MagCursor* c0 = Tls.Cursors;
            if (c0 != null)
            {
                nint* cur0 = c0->Cur;
                if (cur0 != c0->Base)
                {
                    nint* prev0 = cur0 - 1;
                    c0->Cur = prev0;
                    return *prev0;
                }

                return RefillAndAcquire(0, c0);
            }

            return InitThreadAndAcquire(0);
        }

        if (byteLength <= MaxPooledBytes)
        {
            uint bucket = (uint)BitOperations.Log2(((uint)byteLength - 1u) | 63u) - 5u;
            if (bucket <= MaxMagazineBucket)
            {
                MagCursor* cursors = Tls.Cursors;
                if (cursors != null)
                {
                    MagCursor* c = cursors + bucket;
                    nint* cur = c->Cur;
                    if (cur != c->Base)
                    {
                        nint* prev = cur - 1;
                        c->Cur = prev;
                        return *prev;
                    }

                    return RefillAndAcquire((int)bucket, c);
                }

                return InitThreadAndAcquire((int)bucket);
            }

            return AcquireDirectLifo((int)bucket);
        }

        return AllocateRaw(byteLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Release(nint pointer, nuint byteLength)
    {
        if (byteLength <= 64)
        {
            MagCursor* c0 = Tls.Cursors;
            if (c0 != null)
            {
                nint* cur0 = c0->Cur;
                if (cur0 != c0->End)
                {
                    *cur0 = pointer;
                    c0->Cur = cur0 + 1;
                    return;
                }

                FlushAndRelease(0, c0, pointer);
                return;
            }

            InitThreadAndRelease(0, pointer);
            return;
        }

        if (byteLength <= MaxPooledBytes)
        {
            uint bucket = (uint)BitOperations.Log2(((uint)byteLength - 1u) | 63u) - 5u;
            if (bucket <= MaxMagazineBucket)
            {
                MagCursor* cursors = Tls.Cursors;
                if (cursors != null)
                {
                    MagCursor* c = cursors + bucket;
                    nint* cur = c->Cur;
                    if (cur != c->End)
                    {
                        *cur = pointer;
                        c->Cur = cur + 1;
                        return;
                    }

                    FlushAndRelease((int)bucket, c, pointer);
                    return;
                }

                InitThreadAndRelease((int)bucket, pointer);
                return;
            }

            ReleaseDirectLifo((int)bucket, pointer);
            return;
        }

        FreeRaw(pointer, byteLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint AcquireDirectLifo(int bucket)
    {
        EnsureTrimmerStarted();
        BucketDepot depot = s_depots[bucket];
        return depot.TryPopOne(out nint ptr) ? ptr : AllocateRaw(depot.ClassBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReleaseDirectLifo(int bucket, nint pointer)
    {
        BucketDepot depot = s_depots[bucket];
        if (!depot.TryPushOne(pointer))
        {
            FreeRaw(pointer, depot.ClassBytes);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MagCursor* EnsureThreadCursors()
    {
        EnsureTrimmerStarted();
        ThreadCursorOwner owner = new();
        Tls.Owner = owner;
        MagCursor* cursors = owner.Cursors;
        Tls.Cursors = cursors;
        return cursors;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint InitThreadAndAcquire(int bucket)
    {
        MagCursor* cursors = EnsureThreadCursors();
        return RefillAndAcquire(bucket, cursors + bucket);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InitThreadAndRelease(int bucket, nint pointer)
    {
        MagCursor* cursors = EnsureThreadCursors();
        MagCursor* c = cursors + bucket;
        *c->Base = pointer;
        c->Cur = c->Base + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint RefillAndAcquire(int bucket, MagCursor* c)
    {
        BucketDepot depot = s_depots[bucket];
        int popped = depot.PopOrCarveBatch(c->Base, c->BatchSize);
        c->Cur = c->Base + (popped - 1);
        return c->Base[popped - 1];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void FlushAndRelease(int bucket, MagCursor* c, nint extraPointer)
    {
        BucketDepot depot = s_depots[bucket];
        int flushCount = c->BatchSize;
        nint* split = c->End - flushCount;
        ReadOnlySpan<nint> flushSpan = new(split, flushCount);
        if (!depot.TryPushBatch(flushSpan))
        {
            nuint classBytes = depot.ClassBytes;
            foreach (ref readonly nint ptr in flushSpan)
            {
                FreeRaw(ptr, classBytes);
            }
        }

        *split = extraPointer;
        c->Cur = split + 1;
    }

    private static void EnsureTrimmerStarted()
    {
        if (Volatile.Read(ref s_trimmerStarted) == 0
            && Interlocked.CompareExchange(ref s_trimmerStarted, 1, 0) == 0)
        {
            _ = new Trimmer();
        }
    }

    private static nint AllocateRaw(nuint bytes)
    {
        nuint alignment = (bytes & (HugePageAlignment - 1)) == 0
            ? HugePageAlignment
            : ((bytes & (PageAlignment - 1)) == 0 ? PageAlignment : 64u);
        void* mem = NativeMemory.AlignedAlloc(bytes, alignment);
        if (mem == null)
        {
#pragma warning disable CA2201
            throw new OutOfMemoryException();
#pragma warning restore CA2201
        }

        if (OperatingSystem.IsLinux() && bytes >= HugePageAlignment)
        {
            _ = UnixMadvise(mem, bytes, LinuxMadvHugePage);
        }

        _ = NativeMemoryAccounting.RecordAllocation(bytes, zeroed: false);
        return (nint)mem;
    }

    private static void FreeRaw(nint ptr, nuint bytes)
    {
        NativeMemory.AlignedFree((void*)ptr);
        NativeMemoryAccounting.RecordFree(bytes, detached: false, NativeMemoryAccounting.CurrentMetricsEpoch);
    }

    internal static void TrimOnFullGc()
    {
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long highThreshold = info.HighMemoryLoadThresholdBytes;
        long load = info.MemoryLoadBytes;
        bool highPressure = highThreshold > 0 && load >= highThreshold * 9 / 10;
        long minIntervalMs = highPressure
            ? 0
            : highThreshold > 0 && load >= highThreshold * 7 / 10
                ? 10_000
                : 30_000;

        long nowMs = Environment.TickCount64;
        long prevMs = Volatile.Read(ref s_lastTrimMs);
        if (!highPressure && nowMs - prevMs < minIntervalMs)
        {
            return;
        }

        Volatile.Write(ref s_lastTrimMs, nowMs);
        foreach (BucketDepot depot in s_depots)
        {
            depot.TrimStep(highPressure);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "madvise", ExactSpelling = true)]
    private static extern int UnixMadvise(void* addr, nuint length, int advice);

    private sealed class BucketDepot
    {
        internal readonly nuint ClassBytes;
        private readonly bool _useSuperSlabs;
        private readonly int _maxSlots;
        private nint[] _stack;
        private SpinLock _lock = new(enableThreadOwnerTracking: false);
        private int _count;
        private int _touched;
        private byte* _carveCur;
        private byte* _carveEnd;

        internal BucketDepot(int bucket, nuint classBytes, int maxSlots)
        {
            ClassBytes = classBytes;
            _useSuperSlabs = bucket <= MaxSuperSlabBucket;
            _maxSlots = maxSlots;
            _stack = new nint[_useSuperSlabs ? 1024 : maxSlots];
        }

        internal bool TryPopOne(out nint ptr)
        {
            ptr = 0;
            if (Volatile.Read(ref _count) == 0)
            {
                return false;
            }

            bool popped = false;
            bool lockTaken = false;
            try
            {
                _lock.Enter(ref lockTaken);
                int avail = _count;
                if (avail > 0)
                {
                    int next = avail - 1;
                    ptr = _stack[next];
                    _count = next;
                    _touched = 1;
                    popped = true;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(useMemoryBarrier: false);
                }
            }

            return popped;
        }

        internal bool TryPushOne(nint ptr)
        {
            if (Volatile.Read(ref _count) >= _maxSlots)
            {
                return false;
            }

            bool pushed = false;
            bool lockTaken = false;
            try
            {
                _lock.Enter(ref lockTaken);
                int cur = _count;
                if ((uint)cur < (uint)_maxSlots)
                {
                    _stack[cur] = ptr;
                    _count = cur + 1;
                    _touched = 1;
                    pushed = true;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(useMemoryBarrier: false);
                }
            }

            return pushed;
        }

        internal int PopOrCarveBatch(nint* destination, int batchCount)
        {
            if (_useSuperSlabs)
            {
                return PopOrCarveSuperSlabLocked(destination, batchCount);
            }

            if (Volatile.Read(ref _count) > 0)
            {
                bool lockTaken = false;
                try
                {
                    _lock.Enter(ref lockTaken);
                    int avail = _count;
                    if (avail > 0)
                    {
                        int take = Math.Min(avail, batchCount);
                        int newCount = avail - take;
                        _stack.AsSpan(newCount, take).CopyTo(new Span<nint>(destination, take));
                        _count = newCount;
                        _touched = 1;
                        return take;
                    }
                }
                finally
                {
                    if (lockTaken)
                    {
                        _lock.Exit(useMemoryBarrier: false);
                    }
                }
            }

            int allocCount = Math.Min(batchCount, 8);
            for (int i = 0; i < allocCount; i++)
            {
                destination[i] = AllocateRaw(ClassBytes);
            }

            return allocCount;
        }

        private int PopOrCarveSuperSlabLocked(nint* destination, int batchCount)
        {
            bool lockTaken = false;
            try
            {
                _lock.Enter(ref lockTaken);
                int avail = _count;
                int taken = 0;
                if (avail > 0)
                {
                    taken = Math.Min(avail, batchCount);
                    int newCount = avail - taken;
                    _stack.AsSpan(newCount, taken).CopyTo(new Span<nint>(destination, taken));
                    _count = newCount;
                    _touched = 1;
                    if (taken == batchCount)
                    {
                        return taken;
                    }
                }

                nuint stride = ClassBytes;
                while (taken < batchCount)
                {
                    if (_carveCur + stride > _carveEnd)
                    {
                        byte* slab = (byte*)AllocateRaw(SuperSlabBytes);
                        _carveCur = slab;
                        _carveEnd = slab + SuperSlabBytes;
                    }

                    destination[taken++] = (nint)_carveCur;
                    _carveCur += stride;
                }

                return taken;
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(useMemoryBarrier: false);
                }
            }
        }

        internal bool TryPushBatch(ReadOnlySpan<nint> batch)
        {
            if (!_useSuperSlabs && Volatile.Read(ref _count) + batch.Length > _maxSlots)
            {
                return false;
            }

            bool pushed = false;
            bool lockTaken = false;
            try
            {
                _lock.Enter(ref lockTaken);
                int cur = _count;
                if (_useSuperSlabs && cur + batch.Length > _stack.Length)
                {
                    int newCap = Math.Max(_stack.Length * 2, cur + batch.Length);
                    Array.Resize(ref _stack, newCap);
                }

                if (_useSuperSlabs || cur + batch.Length <= _maxSlots)
                {
                    batch.CopyTo(_stack.AsSpan(cur, batch.Length));
                    _count = cur + batch.Length;
                    _touched = 1;
                    pushed = true;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(useMemoryBarrier: false);
                }
            }

            return pushed;
        }

        internal void TrimStep(bool forceDrain)
        {
            if (_useSuperSlabs || Volatile.Read(ref _count) == 0)
            {
                return;
            }

            nint[]? toFree = null;
            int freeCount = 0;
            bool lockTaken = false;
            try
            {
                _lock.Enter(ref lockTaken);
                if (_count > 0)
                {
                    if (!forceDrain && _touched != 0)
                    {
                        _touched = 0;
                    }
                    else
                    {
                        freeCount = _count;
                        toFree = new nint[freeCount];
                        _stack.AsSpan(0, freeCount).CopyTo(toFree);
                        _count = 0;
                    }
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(useMemoryBarrier: false);
                }
            }

            if (toFree is not null)
            {
                foreach (ref readonly nint ptr in toFree.AsSpan(0, freeCount))
                {
                    FreeRaw(ptr, ClassBytes);
                }
            }
        }
    }

    private sealed class ThreadCursorOwner
    {
        internal readonly MagCursor* Cursors;
        private readonly void* _rawAlloc;

        internal ThreadCursorOwner()
        {
            int count = MaxMagazineBucket + 1;
            int totalSlots = 0;
            for (int b = 0; b < count; b++)
            {
                totalSlots += BatchSizeForBucket(b) * 2;
            }

            nuint headerBytes = (nuint)(count * sizeof(MagCursor));
            nuint slotsBytes = (nuint)(totalSlots * sizeof(nint));
            void* raw = NativeMemory.AlignedAlloc(headerBytes + slotsBytes, 64);
            NativeMemory.Clear(raw, headerBytes + slotsBytes);
            _rawAlloc = raw;
            Cursors = (MagCursor*)raw;

            nint* slotPtr = (nint*)((byte*)raw + headerBytes);
            for (int b = 0; b < count; b++)
            {
                int batch = BatchSizeForBucket(b);
                int cap = batch * 2;
                Cursors[b] = new MagCursor
                {
                    Cur = slotPtr,
                    Base = slotPtr,
                    End = slotPtr + cap,
                    BatchSize = batch,
                    Pad = 0,
                };
                slotPtr += cap;
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Thread-exit cleanup must never fault the finalizer thread.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Finalizer returns thread-local native blocks after an owning thread exits.")]
        ~ThreadCursorOwner()
        {
            try
            {
                int count = MaxMagazineBucket + 1;
                for (int b = 0; b < count; b++)
                {
                    MagCursor* c = Cursors + b;
                    int held = (int)(c->Cur - c->Base);
                    if (held > 0)
                    {
                        c->Cur = c->Base;
                        ReadOnlySpan<nint> span = new(c->Base, held);
                        if (!s_depots[b].TryPushBatch(span))
                        {
                            nuint bytes = s_depots[b].ClassBytes;
                            foreach (ref readonly nint ptr in span)
                            {
                                FreeRaw(ptr, bytes);
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (_rawAlloc != null)
                {
                    NativeMemory.AlignedFree(_rawAlloc);
                }
            }
        }
    }

    private sealed class Trimmer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "GC trim callback must never terminate the process.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Re-registering finalizer trims idle native depots across full collections.")]
        ~Trimmer()
        {
            try
            {
                TrimOnFullGc();
            }
            catch
            {
            }

            if (!Environment.HasShutdownStarted)
            {
                GC.ReRegisterForFinalize(this);
            }
        }
    }
}
