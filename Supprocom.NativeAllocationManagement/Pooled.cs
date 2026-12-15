using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A token-bound capability for one typed native slab.</summary>
/// <typeparam name="T">The unmanaged value type in the slab.</typeparam>
public readonly ref struct Pooled<T>
    where T : unmanaged
{
    private readonly NativePool<T>? _kernel;
    internal readonly nint _pointer;
    internal readonly uint _gen;
    private readonly int _length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Pooled(
        NativePool<T> kernel,
        nint pointer,
        uint gen,
        int length)
    {
        _kernel = kernel;
        _pointer = pointer;
        _gen = gen;
        _length = length;
    }

    /// <summary>Gets the immutable logical element count.</summary>
    public int Length => _length;

    /// <summary>Gets the immutable physical element capacity.</summary>
    public int Capacity => _kernel is null ? 0 : _kernel.GetLeaseCapacity(_pointer, _gen);

    /// <summary>Moves this lexical lease without allocating or copying its payload and clears the source.</summary>
    /// <remarks>
    /// Previous aliases become stale. Unlike NativeTransfer.Move, failure preserves
    /// the source so it can still return its slot. Movement requires the owner thread
    /// and no entered borrow; it does not grant heap storage or cross-thread access.
    /// </remarks>
    [SuppressMessage("Design", "CA1000", Justification = "Destructive lexical movement consumes the exact element type through a ref source.")]
    public static Pooled<T> Move(scoped ref Pooled<T> source)
    {
        NativePool<T> kernel = source.GetKernel(nameof(Move));
        uint gen = kernel.Move(source._pointer, source._gen, source._length);
        Pooled<T> destination = new(kernel, source._pointer, gen, source._length);
        source = default;
        return destination;
    }

    /// <summary>Returns the logical range for direct use after one owner and lease check.</summary>
    /// <remarks>
    /// The compiler binds the span to the variable that holds this lease, so it cannot be
    /// returned, stored in an outer ref struct or assigned to an out parameter. It carries
    /// no ownership: use it only while the lease is current, not after Dispose or Move.
    /// Declare a later-assigned span local as <c>scoped Span&lt;T&gt; s = default;</c>.
    /// The bundled analyzer reports later use.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [System.Diagnostics.CodeAnalysis.UnscopedRef]
    public unsafe Span<T> AsSpan()
    {
        NativePool<T> kernel = GetKernel(nameof(AsSpan));
        kernel.ValidateLease(_pointer, _gen, nameof(AsSpan));
        return MemoryMarshal.CreateSpan(ref Unsafe.AsRef<T>((void*)_pointer), _length);
    }

    /// <summary>Clears the logical range after validating this lease.</summary>
    public void Clear() => GetKernel(nameof(Clear)).Clear(_pointer, _gen, _length);

    /// <summary>Copies one exact source after validating this lease.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (source.Length != _length)
        {
            throw new ArgumentException(
                "The source length must equal the pooled logical length.",
                nameof(source));
        }

        GetKernel(nameof(CopyFrom)).CopyFrom(_pointer, _gen, source);
    }

    /// <summary>Copies the logical range after validating this lease.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (destination.Length < _length)
        {
            throw new ArgumentException(
                "The destination must contain the pooled logical length.",
                nameof(destination));
        }

        GetKernel(nameof(CopyTo)).CopyTo(_pointer, _gen, _length, destination);
    }

    /// <summary>Runs one bounded write callback after one token check.</summary>
    public void Access(NativeLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using PooledBorrow<T> borrow = EnterBorrow(nameof(Access));
        action(borrow.View);
    }

    /// <summary>Runs one bounded read callback after one token check.</summary>
    public TResult Read<TResult>(NativeLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using PooledBorrow<T> borrow = EnterBorrow(nameof(Read));
        return action(borrow.View);
    }

    /// <summary>Processes one logical prefix during one validated borrow.</summary>
    public TResult Process<TState, TResult>(
        int logicalLength,
        TState state,
        NativeSpanStateProcessor<T, TState, TResult> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)logicalLength, (uint)_length, nameof(logicalLength));
        NativePool<T> kernel = GetKernel(nameof(Process));
        nint pointer = kernel.EnterBorrow(_pointer, _gen, nameof(Process));
        try
        {
            unsafe
            {
                return processor(new Span<T>((void*)pointer, logicalLength), state);
            }
        }
        finally
        {
            kernel.ExitBorrow(_pointer, _gen);
        }
    }

    /// <summary>Processes one logical prefix with a compile-time processor during one validated borrow.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    public TResult Process<TState, TResult, TProcessor>(
        int logicalLength,
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)logicalLength, (uint)_length, nameof(logicalLength));
        NativePool<T> kernel = GetKernel(nameof(Process));
        nint pointer = kernel.EnterBorrow(_pointer, _gen, nameof(Process));
        try
        {
            unsafe
            {
                return TProcessor.Invoke(new Span<T>((void*)pointer, logicalLength), in state);
            }
        }
        finally
        {
            kernel.ExitBorrow(_pointer, _gen);
        }
    }

    /// <summary>Returns this slab exactly once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() => GetKernel(nameof(Dispose)).Return(_pointer, _gen, _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal PooledBorrow<T> EnterBorrow(string operation)
    {
        NativePool<T> kernel = GetKernel(operation);
        nint pointer = kernel.EnterBorrow(_pointer, _gen, operation);
        return new PooledBorrow<T>(kernel, _pointer, _gen, pointer, _length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativePool<T> GetKernel(string operation)
    {
        NativePool<T>? kernel = _kernel;
        if (kernel is null)
        {
            ThrowUninitialized(operation);
        }

        return kernel;
    }

    [DoesNotReturn]
    private static void ThrowUninitialized(string operation) =>
        throw new NativeAllocationUninitializedException(
            nameof(Pooled<T>),
            operation);
}

internal readonly ref struct PooledBorrow<T>
    where T : unmanaged
{
    private readonly NativePool<T> _kernel;
    private readonly nint _pointer;
    private readonly uint _gen;

    internal PooledBorrow(
        NativePool<T> kernel,
        nint pointer,
        uint gen,
        nint viewPointer,
        int length)
    {
        _kernel = kernel;
        _pointer = pointer;
        _gen = gen;
        View = new NativeLeaseView<T>(viewPointer, length);
    }

    internal NativeLeaseView<T> View { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Dispose() => _kernel.ExitBorrow(_pointer, _gen);
}
