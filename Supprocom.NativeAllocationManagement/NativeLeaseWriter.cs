using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Provides checked sequential access during atomic lease initialization.</summary>
/// <typeparam name="T">The element type in the new lease.</typeparam>
public readonly ref struct NativeLeaseWriter<T>
{
    private readonly NativeAllocation? _allocation;
    private readonly Span<T> _directValues;
    private readonly int _length;
    private readonly ref int _initializedLength;

    internal NativeLeaseWriter(
        NativeAllocation allocation,
        ref int initializedLength)
    {
        // Fields are assigned in statements only; see NativeLeaseView.
        _allocation = allocation;
        _initializedLength = ref initializedLength;
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _directValues = allocation.AsSpan<T>();
        }

        _length = allocation.Length;
    }

    // A thread-cached lease of values without references: its span is known.
    internal NativeLeaseWriter(
        NativeAllocation allocation,
        Span<T> directValues,
        ref int initializedLength)
    {
        _allocation = allocation;
        _initializedLength = ref initializedLength;
        _directValues = directValues;
        _length = directValues.Length;
    }

    internal unsafe NativeLeaseWriter(
        IntPtr pointer,
        int length,
        ref int initializedLength)
    {
        _allocation = null;
        _initializedLength = ref initializedLength;
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            // UGG override: UGG4002
            // Why: The block is a raw address; for elements without references the writer takes a typed span to write through.
            _directValues = new Span<T>((void*)pointer, length);
        }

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

    /// <summary>Initializes all remaining direct values in one bounded callback.</summary>
    public void InitializeRemaining(
        NativeSpanInitializer<T> initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new NotSupportedException(
                "Direct span initialization requires value storage without managed references.");
        }

        int start = _initializedLength;
        initializer(_directValues[start..]);
        _initializedLength = Length;
    }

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

        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _directValues[index] = value;
        }
        else
        {
            SetInitialValue(index, value);
        }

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

        return !RuntimeHelpers.IsReferenceOrContainsReferences<T>()
            ? _directValues[index]
            : GetValue(index);
    }

    /// <summary>Starts one sequential writer for a contiguous lease range.</summary>
    public NativeSequentialLeaseWriter<T> BeginSequentialRange(
        int start,
        int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start > Length - length)
        {
            throw new ArgumentException(
                "The sequential range is outside the native lease.",
                nameof(length));
        }

        if (start > _initializedLength)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot leave an uninitialized gap.");
        }

        return new NativeSequentialLeaseWriter<T>(
            _allocation,
            _directValues,
            ref _initializedLength,
            start,
            length);
    }

    /// <summary>Reads one contiguous range from the initialized value prefix.</summary>
    public ReadOnlySpan<T> ReadInitializedSpan(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start > _initializedLength - length)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot read beyond its initialized prefix.");
        }

        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new NotSupportedException(
                "A direct initialized span is available only for value storage without managed references.");
        }

        return _directValues.Slice(start, length);
    }

    /// <summary>Gets a writable span for values that this initializer already wrote.</summary>
    public Span<T> RewriteInitializedSpan(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start > _initializedLength - length)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot rewrite an uninitialized value.");
        }

        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new NotSupportedException(
                "A writable initialized span requires direct value storage.");
        }

        return _directValues.Slice(start, length);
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

        if (index == initializedLength)
        {
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                _directValues[index] = value;
            }
            else
            {
                SetInitialValue(index, value);
            }

            _initializedLength = index + 1;
            return;
        }

        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _directValues[index] = value;
        }
        else
        {
            SetValue(index, value);
        }
    }

    /// <summary>Writes one contiguous range without leaving an uninitialized gap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRangeAt(int start, scoped ReadOnlySpan<T> source)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (start > Length - source.Length)
        {
            throw new ArgumentException(
                "The source is outside the native lease.",
                nameof(source));
        }

        int initializedLength = _initializedLength;
        if (start > initializedLength)
        {
            throw new InvalidOperationException(
                "The native lease initializer cannot leave an uninitialized gap.");
        }

        int end = start + source.Length;
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Span<T> copyTarget = _directValues[start..];
            NativeMemoryAccounting.CopyRange(source, copyTarget);
            _initializedLength = Math.Max(
                initializedLength,
                end);
            return;
        }

        for (int index = 0; index < source.Length; index++)
        {
            int destinationIndex = start + index;
            if (destinationIndex < initializedLength)
            {
                SetValue(
                    destinationIndex,
                    source[index]);
                continue;
            }

            SetInitialValue(
                destinationIndex,
                source[index]);
            _initializedLength = destinationIndex + 1;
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

        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            Span<T> copyTarget = _directValues[start..];
            NativeMemoryAccounting.CopyRange(source, copyTarget);
            _initializedLength = start + source.Length;
            return;
        }

        for (int index = 0; index < source.Length; index++)
        {
            SetInitialValue(
                start + index,
                source[index]);
            _initializedLength = start + index + 1;
        }
    }

    /// <summary>Writes one value to all remaining elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fill(T value)
    {
        int start = _initializedLength;
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _directValues[start..].Fill(value);
            _initializedLength = Length;
            return;
        }

        for (int index = start; index < Length; index++)
        {
            SetInitialValue(index, value);
            _initializedLength = index + 1;
        }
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
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _directValues.Slice(start, length).Fill(value);
            _initializedLength = Math.Max(
                initializedLength,
                end);
            return;
        }

        for (int index = start; index < end; index++)
        {
            if (index < initializedLength)
            {
                SetValue(index, value);
                continue;
            }

            SetInitialValue(index, value);
            _initializedLength = index + 1;
        }
    }

    // UGG override: UGG4003
    // Why: Only element types with references reach this, and their writer is always built on a lease record.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T GetValue(int index) =>
        _allocation!.GetValue<T>(index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetInitialValue(int index, T value)
    {
        // UGG override: UGG4003
        // Why: Only element types with references reach this, and their writer is always built on a lease record.
        _allocation!.SetInitialValue(index, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetValue(int index, T value)
    {
        // UGG override: UGG4003
        // Why: Only element types with references reach this, and their writer is always built on a lease record.
        _allocation!.SetValue(index, value);
    }
}
