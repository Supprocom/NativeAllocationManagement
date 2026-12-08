using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeText summary]</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly unsafe struct NativeText : IEquatable<NativeText>
{
    private readonly ulong _a;
    private readonly ulong _b;
    private readonly int _length;

    internal NativeText(ulong a, ulong b, int length)
    {
        _a = a;
        _b = b;
        _length = length;
    }

    /// <summary>[wording: Empty]</summary>
    public static NativeText Empty => default;

    /// <summary>[wording: IsEmpty]</summary>
    public bool IsEmpty
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length == 0;
    }

    /// <summary>[wording: Length]</summary>
    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length;
    }

    /// <summary>[wording: Create pool utf8]</summary>
    public static NativeText Create(NativePool<byte> pool, scoped ReadOnlySpan<byte> utf8)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (utf8.IsEmpty)
        {
            pool.ValidateOwnerForObject(nameof(Create));
            return default;
        }

        byte* dst = pool.AllocateRawBytes(utf8.Length, out ulong a, out ulong b);
        utf8.CopyTo(new Span<byte>(dst, utf8.Length));
        return new NativeText(a, b, utf8.Length);
    }

    /// <summary>[wording: Create pool chars]</summary>
    public static NativeText Create(NativePool<byte> pool, scoped ReadOnlySpan<char> text)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (text.IsEmpty)
        {
            pool.ValidateOwnerForObject(nameof(Create));
            return default;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        byte* dst = pool.AllocateRawBytes(byteCount, out ulong a, out ulong b);
        int written = Encoding.UTF8.GetBytes(text, new Span<byte>(dst, byteCount));
        return new NativeText(a, b, written);
    }

    /// <summary>[wording: Create arena utf8]</summary>
    public static NativeText Create(NativeArena arena, scoped ReadOnlySpan<byte> utf8)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(Create));
        if (utf8.IsEmpty)
        {
            kernel.ValidateActiveForObject(nameof(Create));
            return default;
        }

        byte* dst = kernel.AllocateRawBytes((nuint)utf8.Length, 1u, out ulong a, out ulong b);
        utf8.CopyTo(new Span<byte>(dst, utf8.Length));
        return new NativeText(a, b, utf8.Length);
    }

    /// <summary>[wording: Create arena chars]</summary>
    public static NativeText Create(NativeArena arena, scoped ReadOnlySpan<char> text)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(Create));
        if (text.IsEmpty)
        {
            kernel.ValidateActiveForObject(nameof(Create));
            return default;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        byte* dst = kernel.AllocateRawBytes((nuint)byteCount, 1u, out ulong a, out ulong b);
        int written = Encoding.UTF8.GetBytes(text, new Span<byte>(dst, byteCount));
        return new NativeText(a, b, written);
    }

    /// <summary>[wording: Create region utf8]</summary>
    public static NativeText Create(scoped in NativeRegion region, scoped ReadOnlySpan<byte> utf8)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(Create));
        if (utf8.IsEmpty)
        {
            kernel.ValidateActive(nameof(Create));
            return default;
        }

        byte* dst = kernel.AllocateRawBytes((nuint)utf8.Length, 1u, out ulong a, out ulong b);
        utf8.CopyTo(new Span<byte>(dst, utf8.Length));
        return new NativeText(a, b, utf8.Length);
    }

    /// <summary>[wording: Create region chars]</summary>
    public static NativeText Create(scoped in NativeRegion region, scoped ReadOnlySpan<char> text)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(Create));
        if (text.IsEmpty)
        {
            kernel.ValidateActive(nameof(Create));
            return default;
        }

        int byteCount = Encoding.UTF8.GetByteCount(text);
        byte* dst = kernel.AllocateRawBytes((nuint)byteCount, 1u, out ulong a, out ulong b);
        int written = Encoding.UTF8.GetBytes(text, new Span<byte>(dst, byteCount));
        return new NativeText(a, b, written);
    }

    /// <summary>[wording: AsSpan pool]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AsSpan(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (_length == 0)
        {
            pool.ValidateOwnerForObject(nameof(AsSpan));
            return ReadOnlySpan<byte>.Empty;
        }

        byte* ptr = pool.ResolveRawBytes(_a, _b, _length, nameof(AsSpan));
        return new ReadOnlySpan<byte>(ptr, _length);
    }

    /// <summary>[wording: AsSpan arena]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AsSpan(NativeArena arena)
    {
        ArgumentNullException.ThrowIfNull(arena);
        NativeArenaKernel kernel = arena.KernelFor(nameof(AsSpan));
        if (_length == 0)
        {
            kernel.ValidateActiveForObject(nameof(AsSpan));
            return ReadOnlySpan<byte>.Empty;
        }

        byte* ptr = kernel.ResolveRawBytes(_a, _b, (nuint)_length, nameof(AsSpan));
        return new ReadOnlySpan<byte>(ptr, _length);
    }

    /// <summary>[wording: AsSpan region]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> AsSpan(scoped in NativeRegion region)
    {
        NativeRegionKernel kernel = region.KernelForObject(nameof(AsSpan));
        if (_length == 0)
        {
            kernel.ValidateActive(nameof(AsSpan));
            return ReadOnlySpan<byte>.Empty;
        }

        byte* ptr = kernel.ResolveRawBytes(_a, _b, (nuint)_length, nameof(AsSpan));
        return new ReadOnlySpan<byte>(ptr, _length);
    }

    /// <summary>[wording: GetString pool]</summary>
    public string GetString(NativePool<byte> pool) => Encoding.UTF8.GetString(AsSpan(pool));

    /// <summary>[wording: GetString arena]</summary>
    public string GetString(NativeArena arena) => Encoding.UTF8.GetString(AsSpan(arena));

    /// <summary>[wording: GetString region]</summary>
    public string GetString(scoped in NativeRegion region) => Encoding.UTF8.GetString(AsSpan(in region));

    /// <summary>[wording: Free pool]</summary>
    public void Free(NativePool<byte> pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        if (_length == 0)
        {
            pool.ValidateOwnerForObject(nameof(Free));
            return;
        }

        pool.FreeRawBytes(_a, _b, _length, nameof(Free));
    }

    /// <summary>[wording: Equals]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(NativeText other) => _a == other._a && _b == other._b && _length == other._length;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NativeText other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_a, _b, _length);

    /// <summary>[wording: operator ==]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(NativeText left, NativeText right) => left.Equals(right);

    /// <summary>[wording: operator !=]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(NativeText left, NativeText right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() =>
        IsEmpty
            ? "NativeText(Empty)"
            : string.Create(CultureInfo.InvariantCulture, $"NativeText(len={_length}, 0x{_a:X16}:{_b:X16})");
}
