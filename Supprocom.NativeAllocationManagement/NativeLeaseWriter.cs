using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Provides checked sequential access during atomic lease initialization.</summary>
/// <typeparam name="T">The element type in the new lease.</typeparam>
public readonly ref struct NativeLeaseWriter<T>
{
    private readonly Span<T> _directValues;
    private readonly int _length;
    private readonly ref int _initializedLength;

    internal unsafe NativeLeaseWriter(
        IntPtr pointer,
        int length,
        ref int initializedLength)
    {
        _initializedLength = ref initializedLength;
        _directValues = new Span<T>((void*)pointer, length);
        _length = length;
    }

    internal void CopyDirectInitialization(scoped ReadOnlySpan<T> source)
    {
        if (source.Length != Remaining) throw new ArgumentException("The copy must initialize the complete remaining range.", nameof(source));
        Span<T> destination = _directValues[_initializedLength..];
        NativeMemoryAccounting.CopyRange(source, destination);
        _initializedLength = _length;
    }

    /// <summary>Gets the number of elements that the initializer must write.</summary>
    public int Length => _length;

    /// <summary>Gets the number of elements that do not have a value.</summary>
    public int Remaining => Length - _initializedLength;

    /// <summary>Writes the next element in the logical range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(T value)
    {
        int index = _initializedLength;
        if ((uint)index >= (uint)Length)
        {
            throw new InvalidOperationException(
                "The native lease initializer wrote more elements than the lease contains.");
        }

        _directValues[index] = value;
        _initializedLength = index + 1;
    }

    /// <summary>Reads an element that this initializer already wrote.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T ReadInitialized(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (index >= _initializedLength)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot read an element before it writes that element.");
        }

        return _directValues[index];
    }

    /// <summary>Writes the next element or replaces an element that is already initialized.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteAt(int index, T value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        int initializedLength = _initializedLength;
        if (index > initializedLength || index >= Length)
        {
            throw new InvalidOperationException(
                "The native lease initializer must write elements in order before it replaces them.");
        }

        _directValues[index] = value;
        if (index == initializedLength)
        {
            _initializedLength = index + 1;
        }
    }

    /// <summary>Writes the next contiguous values in the logical range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(scoped ReadOnlySpan<T> source)
    {
        int start = _initializedLength;
        if (source.Length > Length - start)
        {
            throw new ArgumentException(
                "The source does not fit in the remaining native lease range.",
                nameof(source));
        }

        Span<T> copyTarget = _directValues[start..];
        NativeMemoryAccounting.CopyRange(source, copyTarget);
        _initializedLength = start + source.Length;
    }

    /// <summary>Writes one value to all remaining elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fill(T value)
    {
        int start = _initializedLength;
        _directValues[start..].Fill(value);
        _initializedLength = Length;
    }

    /// <summary>Fills a range without creating a gap in the initialized prefix.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fill(int start, int length, T value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start > Length - length)
        {
            throw new ArgumentException(
                "The fill range is outside the native lease.",
                nameof(length));
        }

        int initializedLength = _initializedLength;
        if (start > initializedLength)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot leave an uninitialized gap.");
        }

        int end = start + length;
        _directValues.Slice(start, length).Fill(value);
        _initializedLength = Math.Max(
            initializedLength,
            end);
    }
}
