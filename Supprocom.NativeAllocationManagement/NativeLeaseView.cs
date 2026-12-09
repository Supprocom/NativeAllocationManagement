using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A scoped view for one active native lease operation.</summary>
/// <typeparam name="T">The value type or reference type in the owner.</typeparam>
public readonly ref struct NativeLeaseView<T>
{
    // Sixteen bytes, so a view argument travels in two registers and a loop
    // over its indexer runs like a loop over a span.
    private readonly ref T _reference;
    private readonly int _length;
    private readonly int _capacity;

    internal unsafe NativeLeaseView(
        IntPtr pointer,
        int length)
    {
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            _reference = ref Unsafe.AsRef<T>((void*)pointer);
        }
        else
        {
            _reference = ref Unsafe.NullRef<T>();
        }

        _length = length;
        _capacity = length;
    }

    /// <summary>Gets the logical element count.</summary>
    public int Length => _length;

    /// <summary>Gets the physical capacity in elements.</summary>
    public int Capacity => _capacity;

    /// <summary>Gets a direct span for storage without managed references.</summary>
    public Span<T> AsSpan() => RuntimeHelpers.IsReferenceOrContainsReferences<T>()
        ? RawReferenceSpan(_length)
        : MemoryMarshal.CreateSpan(ref _reference, _length);

    /// <summary>Reads or writes one value in the logical range.</summary>
    public T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_length)
            {
                ThrowIndex(index, _length);
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                return Unsafe.Add(ref _reference, index);
            }

            return RawReferenceSpan(_length)[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if ((uint)index >= (uint)_length)
            {
                ThrowIndex(index, _length);
            }

            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                Unsafe.Add(ref _reference, index) = value;
                return;
            }

            RawReferenceSpan(_length)[index] = value;
        }
    }

    // Static, so no view's address is taken and a view argument stays in
    // registers. Not NoInlining: the JIT then sees that it never returns and
    // keeps a caller's loop registers free of the call.
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowIndex(int index, int length)
    {
        ValidateIndex(index, length);
        throw new System.Diagnostics.UnreachableException();
    }

    private static unsafe Span<T> RawReferenceSpan(int length) => new(null, length);

    /// <summary>Clears the logical range.</summary>
    public void Clear() => NativeMemoryAccounting.ClearStorage(AsSpan());

    /// <summary>Writes one value to the logical range.</summary>
    public void Fill(T value) => AsSpan().Fill(value);

    /// <summary>Copies an exact source range into this view.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (source.Length != _length)
        {
            throw new ArgumentException(
                "The source length must equal the lease logical length.",
                nameof(source));
        }

        NativeMemoryAccounting.CopyRange(source, AsSpan());
    }

    /// <summary>Copies this view into a sufficient destination range.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (destination.Length < _length)
        {
            throw new ArgumentException(
                "The destination must contain the complete lease range.",
                nameof(destination));
        }

        NativeMemoryAccounting.CopyRange((ReadOnlySpan<T>)AsSpan(), destination);
    }

    private static void ValidateIndex(int index, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (index >= length)
        {
            throw new ArgumentOutOfRangeException(
                nameof(index),
                index,
                "The index is outside the logical lease range.");
        }
    }
}
