using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A compact unmanaged handle for one active NativeRegion.</summary>
/// <typeparam name="T">The unmanaged value type in the Region.</typeparam>
public readonly ref struct Local<T>
    where T : unmanaged
{
    private readonly NativeRegionKernel? _kernel;
    private readonly IntPtr _pointer;
    private readonly int _length;
    private readonly int _generation;

    internal Local(
        NativeRegionKernel kernel,
        IntPtr pointer,
        int length,
        int generation)
    {
        _kernel = kernel;
        _pointer = pointer;
        _length = length;
        _generation = generation;
    }

    /// <summary>Gets the immutable logical element count.</summary>
    public int Length => _length;

    /// <summary>Gets the immutable physical capacity in elements.</summary>
    public int Capacity => _length;

    /// <summary>Returns the logical range for direct use after one owner and lease check.</summary>
    /// <remarks>
    /// The compiler binds the span to the variable that holds this lease, which is itself
    /// bound to its region, so the span cannot be returned, stored in an outer ref struct or
    /// assigned to an out parameter. It carries no ownership: use it only while the lease is
    /// current, not after its region ends. Declare a later-assigned span local as
    /// <c>scoped Span&lt;T&gt; s = default;</c>. The bundled analyzer reports later use.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [System.Diagnostics.CodeAnalysis.UnscopedRef]
    public unsafe Span<T> AsSpan()
    {
        GetKernel(nameof(AsSpan)).ValidateLease(nameof(AsSpan), _generation);
        // UGG override: UGG4002
        // Why: The lease keeps its memory as a raw address; after the owner and lease checks, this makes a typed span over it.
        return new Span<T>((void*)_pointer, _length);
    }

    /// <summary>Clears the logical range after one Region state check.</summary>
    public void Clear()
    {
        NativeRegionKernel kernel = EnterBorrow(nameof(Clear));
        try
        {
            CreateView().Clear();
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Copies an exact source range after one Region state check.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (source.Length != _length)
        {
            throw new ArgumentException(
                "The source length must equal the local logical length.",
                nameof(source));
        }

        NativeRegionKernel kernel = EnterBorrow(nameof(CopyFrom));
        try
        {
            CreateView().CopyFrom(source);
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Copies the logical range after one Region state check.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (destination.Length < _length)
        {
            throw new ArgumentException(
                "The destination must contain the complete local range.",
                nameof(destination));
        }

        NativeRegionKernel kernel = EnterBorrow(nameof(CopyTo));
        try
        {
            CreateView().CopyTo(destination);
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Runs one synchronous bounded write callback.</summary>
    public void Access(NativeLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeRegionKernel kernel = EnterBorrow(nameof(Access));
        try
        {
            action(CreateView());
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Runs one synchronous bounded read callback.</summary>
    public TResult Read<TResult>(NativeLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeRegionKernel kernel = EnterBorrow(nameof(Read));
        try
        {
            return action(CreateView());
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Processes the logical range with explicit caller state.</summary>
    public TResult Process<TState, TResult>(
        TState state,
        NativeSpanStateProcessor<T, TState, TResult> processor)
    {
        ArgumentNullException.ThrowIfNull(processor);
        NativeRegionKernel kernel = EnterBorrow(nameof(Process));
        try
        {
            unsafe
            {
                // UGG override: UGG4002
                // Why: The lease keeps its memory as a raw address; inside the entered borrow, the processor gets a typed span over it.
                return processor(
                    new Span<T>((void*)_pointer, _length),
                    state);
            }
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    /// <summary>Processes the logical range with a compile-time processor and explicit caller state.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    public TResult Process<TState, TResult, TProcessor>(
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        NativeRegionKernel kernel = EnterBorrow(nameof(Process));
        try
        {
            unsafe
            {
                // UGG override: UGG4002
                // Why: The lease keeps its memory as a raw address; inside the entered borrow, the processor gets a typed span over it.
                return TProcessor.Invoke(
                    new Span<T>((void*)_pointer, _length),
                    in state);
            }
        }
        finally
        {
            kernel.ExitBorrow();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeRegionKernel EnterBorrow(string operation)
    {
        NativeRegionKernel kernel = GetKernel(operation);
        kernel.EnterBorrow(operation, _generation);
        return kernel;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeRegionKernel GetKernel(string operation) =>
        _kernel
        ?? throw new NativeAllocationUninitializedException(
            nameof(Local<T>),
            operation);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeLeaseView<T> CreateView() =>
        new(_pointer, _length);

}
