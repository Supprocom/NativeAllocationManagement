using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

internal static class NativeHandleBits
{
    internal const ulong KindPool = 0UL << 62;
    internal const ulong KindArena = 1UL << 62;
    internal const ulong KindRegion = 2UL << 62;
    internal const ulong KindMask = 3UL << 62;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint OwnerId30(long ownerId) => (uint)ownerId & 0x3FFF_FFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Kind(ulong a) => a & KindMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint UnpackOwnerId30(ulong a) => (uint)(a >> 32) & 0x3FFF_FFFFu;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong A, ulong B) PackPoolChunked(long ownerId, uint chunkId, uint chunkEpoch, uint slot, uint gen) =>
        (KindPool | ((ulong)OwnerId30(ownerId) << 32) | (chunkId << 10) | (slot & 0x3FFu),
         ((ulong)chunkEpoch << 32) | gen);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong A, ulong B) PackPoolStandalone(long ownerId, uint standaloneIndex, uint gen) =>
        (KindPool | ((ulong)OwnerId30(ownerId) << 32) | standaloneIndex,
         gen);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong A, ulong B) PackBump(ulong kind, long ownerId, uint generation, uint segmentSlot, nuint byteOffset) =>
        (kind | ((ulong)OwnerId30(ownerId) << 32) | generation,
         ((ulong)segmentSlot << 40) | (byteOffset & 0xFF_FFFF_FFFFUL));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpackPoolChunked(ulong a, ulong b, out uint chunkId, out uint chunkEpoch, out uint slot, out uint gen)
    {
        uint low = (uint)a;
        chunkId = low >> 10;
        slot = low & 0x3FFu;
        chunkEpoch = (uint)(b >> 32);
        gen = (uint)b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UnpackBump(ulong a, ulong b, out uint generation, out uint segmentSlot, out nuint byteOffset)
    {
        generation = (uint)a;
        segmentSlot = (uint)(b >> 40);
        byteOffset = (nuint)(b & 0xFF_FFFF_FFFFUL);
    }
}

/// <summary>[wording: NativeRef summary]</summary>
/// <typeparam name="T">[wording: referenced native object type]</typeparam>
[StructLayout(LayoutKind.Sequential)]
public readonly struct NativeRef<T> : IEquatable<NativeRef<T>>
    where T : class
{
    internal readonly ulong _a;
    internal readonly ulong _b;

    internal NativeRef(ulong a, ulong b)
    {
        _a = a;
        _b = b;
    }

    /// <summary>[wording: Null]</summary>
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Typed null handle for T.")]
    public static NativeRef<T> Null => default;

    /// <summary>[wording: IsNull]</summary>
    public bool IsNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_a | _b) == 0;
    }

    /// <summary>[wording: Equals]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(NativeRef<T> other) => _a == other._a && _b == other._b;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is NativeRef<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(_a, _b);

    /// <summary>[wording: operator ==]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(NativeRef<T> left, NativeRef<T> right) => left.Equals(right);

    /// <summary>[wording: operator !=]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(NativeRef<T> left, NativeRef<T> right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() =>
        IsNull
            ? "NativeRef(Null)"
            : string.Create(CultureInfo.InvariantCulture, $"NativeRef(0x{_a:X16}:{_b:X16})");
}
