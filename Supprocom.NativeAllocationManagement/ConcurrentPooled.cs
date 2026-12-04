using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A synchronized generation-bound typed lease.</summary>
/// <typeparam name="T">The value or reference type in the lease.</typeparam>
public readonly ref struct ConcurrentPooled<T>
{
    private readonly long _allocationId;
    // The record's generation, its number and the generation's kernel are the
    // record's own and never change, so the handle does not carry them; the
    // kernel and the capacity are read through the record where they are needed.
    private readonly NativeAllocation? _allocationState;
    // A lease's shape is fixed when it is published, so the handle carries it
    // like an array carries its length: reading it needs no validated operation.
    private readonly int _length;

    internal ConcurrentPooled(
        NativePoolLease lease,
        int length)
    {
        _allocationId = lease.AllocationId;
        _allocationState = lease.AllocationState;
        _length = length;
    }

    internal NativeOwnerKernel KernelForComposite =>
        GetKernel("NativeLeaseOperations.Access");

    internal long GenerationForComposite =>
        GetGenerationState("NativeLeaseOperations.Access").Number;

    internal long AllocationIdForComposite => _allocationId;

    internal NativeGeneration GenerationStateForComposite =>
        GetGenerationState("NativeLeaseOperations.Access");

    internal NativeAllocation AllocationStateForComposite =>
        GetAllocationState("NativeLeaseOperations.Access");

    internal NativeOperationToken EnterForComposite(string operation) =>
        EnterOperation(operation);

    /// <summary>Gets the logical element count.</summary>
    /// <remarks>The count the lease was published with; reading it does not validate the lease.</remarks>
    public int Length
    {
        get
        {
            _ = GetAllocationState(nameof(Length));
            return _length;
        }
    }

    /// <summary>Gets the physical element capacity.</summary>
    /// <remarks>The capacity the lease was published with. After the lease is returned, or its pool returns its memory, releases its leases or is disposed, reading it throws like the lease's other members.</remarks>
    public int Capacity
    {
        get
        {
            NativeAllocation record = GetAllocationState(nameof(Capacity));
            // The capacity lives in the pool's record, which a newer rental may own after
            // a return: one id compare (plus the lifecycle, which a disposed pool sets to
            // Returned) sends a stale handle through the validated path, which throws.
            // Every return path (cached, locked, pool-wide release, pool disposal) sets
            // the record's lifecycle to Returned, so a stale handle never passes the
            // check even before its record is rented again. Capacity is a managed field;
            // no native storage is read.
            if (record.Id != _allocationId
                || record.Lifecycle != NativeAllocationLifecycle.Active)
            {
                EnterOperation(nameof(Capacity)).Dispose();
            }

            return record.Capacity;
        }
    }

    /// <summary>Clears the logical range.</summary>
    public void Clear()
    {
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                new NativeLeaseView<T>(_allocationState!).Clear();
            }
            finally
            {
                ExitCached(cache, epoch);
            }

            return;
        }

        NativeOperationToken token = EnterOperation(nameof(Clear));
        try
        {
            token.GetView<T>().Clear();
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Copies one exact bounded source.</summary>
    public void CopyFrom(scoped ReadOnlySpan<T> source)
    {
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                new NativeLeaseView<T>(_allocationState!).CopyFrom(source);
            }
            finally
            {
                ExitCached(cache, epoch);
            }

            return;
        }

        NativeOperationToken token = EnterOperation(nameof(CopyFrom));
        try
        {
            token.GetView<T>().CopyFrom(source);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Copies the logical range into one bounded destination.</summary>
    public void CopyTo(scoped Span<T> destination)
    {
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                new NativeLeaseView<T>(_allocationState!).CopyTo(destination);
            }
            finally
            {
                ExitCached(cache, epoch);
            }

            return;
        }

        NativeOperationToken token = EnterOperation(nameof(CopyTo));
        try
        {
            token.GetView<T>().CopyTo(destination);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Runs one bounded synchronized write callback.</summary>
    public void Access(NativeLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                action(new NativeLeaseView<T>(_allocationState!));
            }
            finally
            {
                ExitCached(cache, epoch);
            }

            return;
        }

        NativeOperationToken token = EnterOperation(nameof(Access));
        try
        {
            action(token.GetView<T>());
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Runs one bounded synchronized read callback.</summary>
    public TResult Read<TResult>(NativeLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                return action(new NativeLeaseView<T>(_allocationState!));
            }
            finally
            {
                ExitCached(cache, epoch);
            }
        }

        NativeOperationToken token = EnterOperation(nameof(Read));
        try
        {
            return action(token.GetView<T>());
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Processes one bounded prefix with explicit caller state.</summary>
    public TResult Process<TState, TResult>(
        int length,
        scoped in TState state,
        NativeLeaseStateFunc<T, TState, TResult> callback)
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            try
            {
                CheckPrefix(length);
                return callback(new NativeLeaseView<T>(_allocationState!, length), state);
            }
            finally
            {
                ExitCached(cache, epoch);
            }
        }

        NativeOperationToken token = EnterOperation(nameof(Process));
        try
        {
            return callback(
                token.GetView<T>(length),
                state);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Processes one logical prefix with a compile-time processor during one admitted operation.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    /// <remarks>Requires storage without managed references.</remarks>
    public TResult Process<TState, TResult, TProcessor>(
        int length,
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        if (TryEnterCached(out int epoch) is NativePoolThreadCache cache)
        {
            TResult result;
            try
            {
                CheckPrefix(length);
                result = TProcessor.Invoke(NativeOwnerKernel.CachedSpan<T>(_allocationState!, length), in state);
            }
            catch
            {
                ExitCachedAfterFailure(_allocationState!, cache, epoch);
                throw;
            }

            ExitCached(cache, epoch);
            return result;
        }

        return ProcessThroughToken<TState, TResult, TProcessor>(length, in state);
    }

    // Out of line, so a caller inlining Process inlines the processor once.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TResult ProcessThroughToken<TState, TResult, TProcessor>(
        int length,
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        NativeOperationToken token = EnterOperation(nameof(Process));
        try
        {
            return TProcessor.Invoke(token.GetView<T>(length).AsSpan(), in state);
        }
        finally
        {
            token.Dispose();
        }
    }

    /// <summary>Gets a <see cref="Memory{T}"/> over the logical range, for synchronous code that waits on memory-based I/O.</summary>
    /// <returns>The memory; repeated calls on the same lease allocate nothing.</returns>
    /// <remarks>
    /// The memory is valid only while this lease is. After <see cref="Dispose"/>, reading its
    /// <see cref="Memory{T}.Span"/> throws <see cref="ObjectDisposedException"/>.
    /// Pinning it keeps the storage alive: disposing the lease while pinned does not throw, and the
    /// lease is returned after the last pin is released. The memory can be used from another thread
    /// while this lease is live. Requires storage without managed references.
    /// </remarks>
    /// <exception cref="NotSupportedException"><typeparamref name="T"/> is or contains a reference type.</exception>
    public Memory<T> AsMemory()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new NotSupportedException("Memory<T> requires storage without managed references.");
        }

        NativeAllocation allocation = GetAllocationState(nameof(AsMemory));
        if (allocation.LeaseMemory is NativeLeaseMemoryManager<T> cached && cached.AllocationId == _allocationId)
        {
            if (!cached.IsLive)
            {
                throw new ObjectDisposedException(nameof(ConcurrentPooled<T>), "AsMemory cannot run after disposal.");
            }

            return cached.CachedMemory;
        }

        // The operation validates the lease with the pool's own checks and exceptions.
        EnterOperation(nameof(AsMemory)).Dispose();
        return NativeLeaseMemoryManager<T>.Create(GetKernel(nameof(AsMemory)), allocation, _allocationId, _length).CachedMemory;
    }

    /// <summary>Returns this synchronized lease exactly once.</summary>
    public void Dispose() =>
        Return(_allocationState, _allocationId);

    // One call, so the finally of a using statement over the lease stays small
    // enough for the JIT to run inline rather than as a funclet.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Return(
        NativeAllocation? allocation,
        long allocationId)
    {
        // A lease whose Memory<T> is pinned returns after the last unpin.
        if (allocation?.LeaseMemory is { } memory && memory.TryDeferReturn(allocationId))
        {
            return;
        }

        if (allocation?.CacheOwner is NativePoolThreadCache cache
            && NativeOwnerKernel.TryReturnCachedLease(cache, allocation, allocationId))
        {
            return;
        }

        if (allocation is null)
        {
            ThrowUninitializedDispose();
        }

        NativeGeneration generation = allocation.GenerationState;
        generation.Kernel.ReturnLease(generation, allocation, generation.Number, allocationId);
    }

    // Not NoInlining: the JIT then sees that it never returns, and Return keeps
    // no value across it.
    [DoesNotReturn]
    private static void ThrowUninitializedDispose() =>
        throw new NativeAllocationUninitializedException(nameof(ConcurrentPooled<T>), nameof(Dispose));

    // This thread's cached lease enters and exits its operations without an
    // operation token; any other lease takes the kernel's admission path. The
    // cache is the return value, null when not entered: a caller too large to
    // inline this into would otherwise store it through a write barrier.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativePoolThreadCache? TryEnterCached(out int epoch)
    {
        NativeAllocation? allocation = _allocationState;
        if (allocation?.CacheOwner is NativePoolThreadCache owner
            && NativeOwnerKernel.TryEnterCachedLeaseOperation(owner, allocation, _allocationId, out epoch))
        {
            return owner;
        }

        epoch = 0;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExitCached(NativePoolThreadCache cache, int epoch) =>
        NativeOwnerKernel.ExitCachedLeaseOperation(_allocationState!, cache, epoch);

    // A cached operation leaves inline after a normal return; only a failed
    // callback comes here, so no finally runs on every operation. Static, so
    // the handle's address is never taken.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExitCachedAfterFailure(
        NativeAllocation allocation,
        NativePoolThreadCache cache,
        int epoch) =>
        NativeOwnerKernel.ExitCachedLeaseOperation(allocation, cache, epoch);

    // The same checks as an operation token's prefix view.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckPrefix(int length)
    {
        if ((uint)length > (uint)_allocationState!.Length)
        {
            ThrowPrefixLength(length);
        }
    }

    [DoesNotReturn]
    private static void ThrowPrefixLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        throw new ArgumentOutOfRangeException(
            nameof(length),
            length,
            "The prefix length exceeds the lease length.");
    }

    private NativeOwnerKernel GetKernel(string operation) =>
        GetGenerationState(operation).Kernel;

    private NativeGeneration GetGenerationState(string operation) =>
        GetAllocationState(operation).GenerationState;

    private NativeAllocation GetAllocationState(string operation) =>
        _allocationState
        ?? throw new NativeAllocationUninitializedException(
            nameof(ConcurrentPooled<T>),
            operation);

    private NativeOperationToken EnterOperation(string operation) =>
        GetKernel(operation).EnterOperation(
            GetGenerationState(operation),
            GetAllocationState(operation),
            GetGenerationState(operation).Number,
            _allocationId,
            operation);
}
