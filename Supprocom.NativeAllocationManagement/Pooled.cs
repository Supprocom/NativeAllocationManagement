using System.Runtime.CompilerServices;
using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A token-bound capability for one typed native slab.</summary>
/// <typeparam name="T">The unmanaged value type in the slab.</typeparam>
public readonly ref struct Pooled<T>
    where T : unmanaged
{
    private readonly NativePool<T>? _kernel;
    private readonly NativePool<T>.Slab? _slab;
    private readonly long _token;
    private readonly int _length;
    private readonly int _capacity;

    internal Pooled(
        NativePool<T> kernel,
        NativePool<T>.Slab slab,
        long token,
        int length,
        int capacity)
    {
        _kernel = kernel;
        _slab = slab;
        _token = token;
        _length = length;
        _capacity = capacity;
    }

    /// <summary>Gets the immutable logical element count.</summary>
    public int Length => _length;

    /// <summary>Gets the immutable physical element capacity.</summary>
    public int Capacity => _capacity;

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
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        long token = kernel.Move(source._slab!, source._token);
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        Pooled<T> destination = new(kernel, source._slab!, token,
            source._length, source._capacity);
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
    // UGG override: UGG4002, UGG4003
    // Why: Leased memory is an address until the lease that knows its element type refers to it. A lease carries its slab from creation, and a default lease is refused before this point.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [System.Diagnostics.CodeAnalysis.UnscopedRef]
    public unsafe Span<T> AsSpan() =>
        new((void*)GetKernel(nameof(AsSpan)).GetLeasePointer(_slab!, _token, nameof(AsSpan)), _length);

    /// <summary>Clears the logical range after validating this lease.</summary>
    // UGG override: UGG4003
    // Why: A lease carries its slab from creation, and a default lease is refused before this point.
    public void Clear() => GetKernel(nameof(Clear)).Clear(_slab!, _token, _length);

    /// <summary>Copies one exact source after validating this lease.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (source.Length != _length)
        {
            PooledLengthValidation.ThrowSourceLength(nameof(source));
        }

        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        GetKernel(nameof(CopyFrom)).CopyFrom(_slab!, _token, source);
    }

    /// <summary>Copies the logical range after validating this lease.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (destination.Length < _length)
        {
            PooledLengthValidation.ThrowDestinationLength(nameof(destination));
        }

        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        GetKernel(nameof(CopyTo)).CopyTo(_slab!, _token, _length, destination);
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
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        IntPtr pointer = kernel.EnterBorrow(
            _slab!,
            _token,
            nameof(Process));
        try
        {
            unsafe
            {
                // UGG override: UGG4002
                // Why: Leased memory is an address until the lease that knows its element type refers to it.
                return processor(
                    new Span<T>((void*)pointer, logicalLength),
                    state);
            }
        }
        finally
        {
            // UGG override: UGG4003
            // Why: A lease carries its slab from creation, and a default lease is refused before this point.
            kernel.ExitBorrow(_slab!);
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
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        IntPtr pointer = kernel.EnterBorrow(
            _slab!,
            _token,
            nameof(Process));
        try
        {
            unsafe
            {
                // UGG override: UGG4002
                // Why: The leased memory is only an address here, so a span of the lease's element type is made over it.
                return TProcessor.Invoke(
                    new Span<T>((void*)pointer, logicalLength),
                    in state);
            }
        }
        finally
        {
            // UGG override: UGG4003
            // Why: A lease carries its slab from creation, and a default lease is refused before this point.
            kernel.ExitBorrow(_slab!);
        }
    }

    /// <summary>Returns this slab exactly once.</summary>
    // UGG override: UGG4003
    // Why: A lease carries its slab from creation, and a default lease is refused before this point.
    public void Dispose() => GetKernel(nameof(Dispose)).Return(
        _slab!,
        _token,
        _length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal PooledBorrow<T> EnterBorrow(string operation)
    {
        NativePool<T> kernel = GetKernel(operation);
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        IntPtr pointer = kernel.EnterBorrow(
            _slab!,
            _token,
            operation);
        // UGG override: UGG4003
        // Why: A lease carries its slab from creation, and a default lease is refused before this point.
        return new PooledBorrow<T>(
            kernel,
            _slab!,
            pointer,
            _length);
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
    private readonly NativePool<T>.Slab _slab;

    internal PooledBorrow(
        NativePool<T> kernel,
        NativePool<T>.Slab slab,
        IntPtr pointer,
        int length)
    {
        _kernel = kernel;
        _slab = slab;
        View = new NativeLeaseView<T>(pointer, length);
    }

    internal NativeLeaseView<T> View { get; }

    internal void Dispose() => _kernel.ExitBorrow(_slab);
}

internal static class PooledLengthValidation
{
    [DoesNotReturn]
    internal static void ThrowSourceLength(string parameterName) =>
        throw new ArgumentException(
            "The source length must equal the pooled logical length.",
            parameterName);

    [DoesNotReturn]
    internal static void ThrowDestinationLength(string parameterName) =>
        throw new ArgumentException(
            "The destination must contain the pooled logical length.",
            parameterName);
}
