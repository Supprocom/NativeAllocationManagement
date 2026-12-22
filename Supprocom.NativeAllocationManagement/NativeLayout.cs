using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: Offsets of typed fields in one byte block that the caller owns. Not thread-safe while fields are added.]</summary>
public sealed class NativeLayout
{
    private const int MaximumAlignment = 64;

    /// <summary>[wording: The end of the last field in bytes: the smallest block that holds every field.]</summary>
    public int ByteLength { get; private set; }

    /// <summary>[wording: Appends a field. Alignment 0 means the type's own; otherwise a power of two from the type's alignment to 64 bytes. A refused call changes nothing.]</summary>
    public NativeLayoutField<T> Add<T>(int length, int alignment = 0) where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        AlignmentProbe<T> probe = new() { Prefix = 0, Value = default };
        int natural = checked((int)Unsafe.ByteOffset(ref probe.Prefix, ref Unsafe.As<T, byte>(ref probe.Value)));
        int effective = natural;
        if (alignment != 0)
        {
            if (alignment < natural || alignment > MaximumAlignment || (alignment & (alignment - 1)) != 0)
                throw new ArgumentOutOfRangeException(nameof(alignment), string.Create(CultureInfo.InvariantCulture,
                    $"Alignment must be a power of two between the type's alignment and {MaximumAlignment} bytes."));
            effective = alignment;
        }

        int offset = checked(ByteLength + effective - 1) & ~(effective - 1);
        ByteLength = checked(offset + checked(length * Unsafe.SizeOf<T>()));
        return new(offset, length);
    }

    // The actual sequential field offset establishes this runtime's alignment;
    // size-based guesses can miss SIMD or specially packed unmanaged shapes.
    [StructLayout(LayoutKind.Sequential)]
    private struct AlignmentProbe<T> where T : unmanaged
    {
        internal byte Prefix;
        internal T Value;
    }
}

/// <summary>[wording: The place of one typed field in a block. The offset is aligned for a block whose start is 64-byte aligned.]</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct NativeLayoutField<T> where T : unmanaged
{
    internal NativeLayoutField(int offset, int length) { Offset = offset; Length = length; }

    /// <summary>[wording: The field's first byte in the block.]</summary>
    public int Offset { get; }

    /// <summary>[wording: The number of elements.]</summary>
    public int Length { get; }

    /// <summary>[wording: The field's elements in this block. A block that is too small throws ArgumentOutOfRangeException.]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> In(Span<byte> block) => MemoryMarshal.Cast<byte, T>(block.Slice(Offset, Length * Unsafe.SizeOf<T>()));

    /// <summary>[wording: The field's elements in this read-only block. A block that is too small throws ArgumentOutOfRangeException.]</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<T> In(ReadOnlySpan<byte> block) =>
        MemoryMarshal.Cast<byte, T>(block.Slice(Offset, Length * Unsafe.SizeOf<T>()));
}
