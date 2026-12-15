using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeList summary]</summary>
/// <typeparam name="T">[wording: element type]</typeparam>
[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct NativeList<T> : IEquatable<NativeList<T>>
    where T : unmanaged
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        internal int Count;
        internal int Capacity;
        internal ulong DataA;
        internal ulong DataB;
    }

    private readonly ulong _a;
    private readonly ulong _b;

    private NativeList(ulong a, ulong b)
    {
        _a = a;
        _b = b;
    }

    /// <summary>[wording: Null]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Typed null list handle for T.")]
    public static NativeList<T> Null => default;

    /// <summary>[wording: IsNull]</summary>
    public bool IsNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_a | _b) == 0;
    }

    /// <summary>[wording: Create pool]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(NativePool<byte> pool) => Create(pool, 0);

    /// <summary>[wording: Create pool with capacity]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(NativePool<byte> pool, int initialCapacity)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        Header* hdr = (Header*)pool.AllocateRawBytes(sizeof(Header), out ulong a, out ulong b);
        *hdr = default;
        if (initialCapacity > 0)
        {
            int bytes = checked(initialCapacity * sizeof(T));
            try
            {
                _ = pool.AllocateRawBytes(bytes, out hdr->DataA, out hdr->DataB);
                hdr->Capacity = initialCapacity;
            }
            catch
            {
                pool.FreeRawBytes(a, b, sizeof(Header), nameof(Create));
                throw;
            }
        }

        return new NativeList<T>(a, b);
    }

    /// <summary>[wording: Create arena]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(NativeArena arena) => Create(arena, 0);

    /// <summary>[wording: Create arena with capacity]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(NativeArena arena, int initialCapacity)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        NativeArenaKernel kernel = arena.KernelFor(nameof(Create));
        Header* hdr = (Header*)kernel.AllocateRawBytes((nuint)sizeof(Header), 8u, out ulong a, out ulong b);
        *hdr = default;
        if (initialCapacity > 0)
        {
            nuint bytes = checked((nuint)initialCapacity * (nuint)sizeof(T));
            _ = kernel.AllocateRawBytes(bytes, ElementAlignment(), out hdr->DataA, out hdr->DataB);
            hdr->Capacity = initialCapacity;
        }

        return new NativeList<T>(a, b);
    }

    /// <summary>[wording: Create region]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(scoped in NativeRegion region) => Create(in region, 0);

    /// <summary>[wording: Create region with capacity]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Factory for NativeList<T>.")]
    public static NativeList<T> Create(scoped in NativeRegion region, int initialCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        NativeRegionKernel kernel = region.KernelForObject(nameof(Create));
        Header* hdr = (Header*)kernel.AllocateRawBytes((nuint)sizeof(Header), 8u, out ulong a, out ulong b);
        *hdr = default;
        if (initialCapacity > 0)
        {
            nuint bytes = checked((nuint)initialCapacity * (nuint)sizeof(T));
            _ = kernel.AllocateRawBytes(bytes, ElementAlignment(), out hdr->DataA, out hdr->DataB);
            hdr->Capacity = initialCapacity;
        }

        return new NativeList<T>(a, b);
    }

    /// <summary>[wording: GetCount pool]</summary>
    public int GetCount(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return ResolveHeader(pool, nameof(GetCount))->Count;
    }

    /// <summary>[wording: GetCount arena]</summary>
    public int GetCount(NativeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        return ResolveHeader(arena.KernelFor(nameof(GetCount)), nameof(GetCount))->Count;
    }

    /// <summary>[wording: GetCount region]</summary>
    public int GetCount(scoped in NativeRegion region) =>
        ResolveHeader(region.KernelForObject(nameof(GetCount)), nameof(GetCount))->Count;

    /// <summary>[wording: GetCapacity pool]</summary>
    public int GetCapacity(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        return ResolveHeader(pool, nameof(GetCapacity))->Capacity;
    }

    /// <summary>[wording: GetCapacity arena]</summary>
    public int GetCapacity(NativeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        return ResolveHeader(arena.KernelFor(nameof(GetCapacity)), nameof(GetCapacity))->Capacity;
    }

    /// <summary>[wording: GetCapacity region]</summary>
    public int GetCapacity(scoped in NativeRegion region) =>
        ResolveHeader(region.KernelForObject(nameof(GetCapacity)), nameof(GetCapacity))->Capacity;

    /// <summary>[wording: AsSpan pool]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        Header* hdr = ResolveHeader(pool, nameof(AsSpan));
        if (hdr->Count == 0)
        {
            return Span<T>.Empty;
        }

        byte* data = pool.ResolveRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(AsSpan));
        return new Span<T>(data, hdr->Count);
    }

    /// <summary>[wording: AsSpan arena]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan(NativeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(AsSpan));
        Header* hdr = ResolveHeader(kernel, nameof(AsSpan));
        if (hdr->Count == 0)
        {
            return Span<T>.Empty;
        }

        byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(AsSpan));
        return new Span<T>(data, hdr->Count);
    }

    /// <summary>[wording: AsSpan region]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan(scoped in NativeRegion region)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(AsSpan));
        Header* hdr = ResolveHeader(kernel, nameof(AsSpan));
        if (hdr->Count == 0)
        {
            return Span<T>.Empty;
        }

        byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(AsSpan));
        return new Span<T>(data, hdr->Count);
    }

    /// <summary>[wording: Get pool]</summary>
    public T Get(NativePool<byte> pool, int index)
    {
        Span<T> span = AsSpan(pool);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        return span[index];
    }

    /// <summary>[wording: Get arena]</summary>
    public T Get(NativeArena arena, int index)
    {
        Span<T> span = AsSpan(arena);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        return span[index];
    }

    /// <summary>[wording: Get region]</summary>
    public T Get(scoped in NativeRegion region, int index)
    {
        Span<T> span = AsSpan(in region);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        return span[index];
    }

    /// <summary>[wording: Set pool]</summary>
    public void Set(NativePool<byte> pool, int index, T value)
    {
        Span<T> span = AsSpan(pool);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        span[index] = value;
    }

    /// <summary>[wording: Set arena]</summary>
    public void Set(NativeArena arena, int index, T value)
    {
        Span<T> span = AsSpan(arena);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        span[index] = value;
    }

    /// <summary>[wording: Set region]</summary>
    public void Set(scoped in NativeRegion region, int index, T value)
    {
        Span<T> span = AsSpan(in region);
        if ((uint)index >= (uint)span.Length)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        span[index] = value;
    }

    /// <summary>[wording: Add pool]</summary>
    public void Add(NativePool<byte> pool, T item)
    {
        ArgumentNullException.ThrowIfNull(pool);
        Header* hdr = ResolveHeader(pool, nameof(Add));
        int count = hdr->Count;
        if (count == hdr->Capacity)
        {
            int newCap = hdr->Capacity == 0 ? 4 : checked(hdr->Capacity * 2);
            int newBytes = checked(newCap * sizeof(T));
            byte* newData = pool.AllocateRawBytes(newBytes, out ulong newA, out ulong newB);
            if (count > 0)
            {
                byte* oldData = pool.ResolveRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(Add));
                new ReadOnlySpan<T>(oldData, count).CopyTo(new Span<T>(newData, newCap));
            }

            if (hdr->Capacity > 0)
            {
                pool.FreeRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(Add));
            }

            hdr->DataA = newA;
            hdr->DataB = newB;
            hdr->Capacity = newCap;
            ((T*)newData)[count] = item;
            hdr->Count = count + 1;
            return;
        }

        byte* data = pool.ResolveRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(Add));
        ((T*)data)[count] = item;
        hdr->Count = count + 1;
    }

    /// <summary>[wording: Add arena]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(NativeArena arena, T item)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(Add));
        Header* hdr = ResolveHeader(kernel, nameof(Add));
        int count = hdr->Count;
        if (count == hdr->Capacity)
        {
            AddArenaGrow(kernel, hdr, count, item);
            return;
        }

        byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Add));
        ((T*)data)[count] = item;
        hdr->Count = count + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddArenaGrow(NativeArenaKernel kernel, Header* hdr, int count, T item)
    {
        int newCap = hdr->Capacity == 0 ? 4 : checked(hdr->Capacity * 2);
        nuint newBytes = checked((nuint)newCap * (nuint)sizeof(T));
        byte* newData = kernel.AllocateRawBytes(newBytes, ElementAlignment(), out ulong newA, out ulong newB);
        if (count > 0)
        {
            byte* oldData = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Add));
            new ReadOnlySpan<T>(oldData, count).CopyTo(new Span<T>(newData, newCap));
        }

        hdr->DataA = newA;
        hdr->DataB = newB;
        hdr->Capacity = newCap;
        ((T*)newData)[count] = item;
        hdr->Count = count + 1;
    }

    /// <summary>[wording: Add region]</summary>
    public void Add(scoped in NativeRegion region, T item)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(Add));
        Header* hdr = ResolveHeader(kernel, nameof(Add));
        int count = hdr->Count;
        if (count == hdr->Capacity)
        {
            int newCap = hdr->Capacity == 0 ? 4 : checked(hdr->Capacity * 2);
            nuint newBytes = checked((nuint)newCap * (nuint)sizeof(T));
            byte* newData = kernel.AllocateRawBytes(newBytes, ElementAlignment(), out ulong newA, out ulong newB);
            if (count > 0)
            {
                byte* oldData = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Add));
                new ReadOnlySpan<T>(oldData, count).CopyTo(new Span<T>(newData, newCap));
            }

            hdr->DataA = newA;
            hdr->DataB = newB;
            hdr->Capacity = newCap;
            ((T*)newData)[count] = item;
            hdr->Count = count + 1;
            return;
        }

        byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Add));
        ((T*)data)[count] = item;
        hdr->Count = count + 1;
    }

    /// <summary>[wording: RemoveAt pool]</summary>
    public void RemoveAt(NativePool<byte> pool, int index)
    {
        ArgumentNullException.ThrowIfNull(pool);
        Header* hdr = ResolveHeader(pool, nameof(RemoveAt));
        RemoveAtCore(hdr, index, hdr->Count == 0 ? null : (T*)pool.ResolveRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(RemoveAt)));
    }

    /// <summary>[wording: RemoveAt arena]</summary>
    public void RemoveAt(NativeArena arena, int index)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(RemoveAt));
        Header* hdr = ResolveHeader(kernel, nameof(RemoveAt));
        RemoveAtCore(hdr, index, hdr->Count == 0 ? null : (T*)kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(RemoveAt)));
    }

    /// <summary>[wording: RemoveAt region]</summary>
    public void RemoveAt(scoped in NativeRegion region, int index)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(RemoveAt));
        Header* hdr = ResolveHeader(kernel, nameof(RemoveAt));
        RemoveAtCore(hdr, index, hdr->Count == 0 ? null : (T*)kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(RemoveAt)));
    }

    private static void RemoveAtCore(Header* hdr, int index, T* data)
    {
        int count = hdr->Count;
        if ((uint)index >= (uint)count)
        {
            ThrowIndexOutOfRange(nameof(index));
        }

        int tail = count - 1 - index;
        if (tail > 0)
        {
            new ReadOnlySpan<T>(data + index + 1, tail).CopyTo(new Span<T>(data + index, tail));
        }

        data[count - 1] = default;
        hdr->Count = count - 1;
    }

    /// <summary>[wording: Clear pool]</summary>
    public void Clear(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        Header* hdr = ResolveHeader(pool, nameof(Clear));
        if (hdr->Count > 0)
        {
            byte* data = pool.ResolveRawBytes(hdr->DataA, hdr->DataB, hdr->Capacity * sizeof(T), nameof(Clear));
            new Span<T>(data, hdr->Count).Clear();
            hdr->Count = 0;
        }
    }

    /// <summary>[wording: Clear arena]</summary>
    public void Clear(NativeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(Clear));
        Header* hdr = ResolveHeader(kernel, nameof(Clear));
        if (hdr->Count > 0)
        {
            byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Clear));
            new Span<T>(data, hdr->Count).Clear();
            hdr->Count = 0;
        }
    }

    /// <summary>[wording: Clear region]</summary>
    public void Clear(scoped in NativeRegion region)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(Clear));
        Header* hdr = ResolveHeader(kernel, nameof(Clear));
        if (hdr->Count > 0)
        {
            byte* data = kernel.ResolveRawBytes(hdr->DataA, hdr->DataB, (nuint)hdr->Capacity * (nuint)sizeof(T), nameof(Clear));
            new Span<T>(data, hdr->Count).Clear();
            hdr->Count = 0;
        }
    }

    /// <summary>[wording: Free pool]</summary>
    public void Free(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (IsNull)
        {
            pool.ValidateOwnerForObject(nameof(Free));
            return;
        }

        Header* hdr = (Header*)pool.ResolveRawBytes(_a, _b, sizeof(Header), nameof(Free));
        ulong dataA = hdr->DataA;
        ulong dataB = hdr->DataB;
        int cap = hdr->Capacity;
        *hdr = default;
        if (cap > 0)
        {
            pool.FreeRawBytes(dataA, dataB, cap * sizeof(T), nameof(Free));
        }

        pool.FreeRawBytes(_a, _b, sizeof(Header), nameof(Free));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Header* ResolveHeader(NativePool<byte> pool, string operation)
    {
        if (IsNull)
        {
            ThrowUninitialized(operation);
        }

        return (Header*)pool.ResolveRawBytes(_a, _b, sizeof(Header), operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Header* ResolveHeader(NativeArenaKernel kernel, string operation)
    {
        if (IsNull)
        {
            ThrowUninitialized(operation);
        }

        return (Header*)kernel.ResolveRawBytes(_a, _b, (nuint)sizeof(Header), operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Header* ResolveHeader(NativeRegionKernel kernel, string operation)
    {
        if (IsNull)
        {
            ThrowUninitialized(operation);
        }

        return (Header*)kernel.ResolveRawBytes(_a, _b, (nuint)sizeof(Header), operation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nuint ElementAlignment()
    {
        int size = sizeof(T);
        return size >= IntPtr.Size ? (nuint)IntPtr.Size : size >= 4 ? 4u : size >= 2 ? 2u : 1u;
    }

    [DoesNotReturn]
    private static void ThrowUninitialized(string operation) =>
        throw new NativeAllocationUninitializedException("NativeList", operation);

    [DoesNotReturn]
    private static void ThrowIndexOutOfRange(string paramName) =>
        throw new ArgumentOutOfRangeException(paramName);

    /// <summary>[wording: Equals]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(NativeList<T> other) => _a == other._a && _b == other._b;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NativeList<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_a, _b);

    /// <summary>[wording: operator ==]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(NativeList<T> left, NativeList<T> right) => left.Equals(right);

    /// <summary>[wording: operator !=]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(NativeList<T> left, NativeList<T> right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() =>
        IsNull
            ? "NativeList(Null)"
            : string.Create(CultureInfo.InvariantCulture, $"NativeList(0x{_a:X16}:{_b:X16})");
}
