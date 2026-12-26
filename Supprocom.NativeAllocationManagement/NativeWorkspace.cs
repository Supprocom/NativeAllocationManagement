using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Owns one thread-confined fixed native workspace.</summary>
/// <typeparam name="T">The unmanaged element type in the workspace.</typeparam>
/// <remarks>
/// Checked initialization writes its complete range without a redundant clear.
/// Direct processing clears newly exposed storage once, retaining initialized
/// contents across subsequent calls and resets. Failed initialization publishes
/// no range; its partially written contents are unspecified.
/// </remarks>
public sealed class NativeWorkspace<T> : IDisposable
    where T : unmanaged
{
    private const int Active = 0;
    private const int Released = 1;

    private NativeBlockSlot _block;
    private readonly int _capacity;
    private NativeOwnerThread _owner;
    private readonly long _id = NativeOwnerIdentity.Next();
    private int _state;
    private int _activeUse;
    private int _length;
    private int _published;
    private int _peakInitializedLength;

    /// <summary>Creates one workspace with a fixed element reservation.</summary>
    /// <param name="preLease">The fixed reservation in elements of <typeparamref name="T"/>.</param>
    public NativeWorkspace(int preLease)
        : this(preLease, budget: null)
    {
    }

    /// <summary>Creates a fixed workspace charged to the shared native extent ceiling.</summary>
    /// <param name="budget">The shared admission domain.</param>
    /// <param name="preLease">The fixed element capacity.</param>
    public NativeWorkspace(NativeMemoryBudget budget, int preLease)
        : this(preLease, budget ?? throw new ArgumentNullException(nameof(budget)))
    {
    }

    private NativeWorkspace(int preLease, NativeMemoryBudget? budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(preLease);
        _owner = new NativeOwnerThread(NativeThreadState.Current);
        _block.Set(NativeBlockAllocator.Allocate(
            checked((nuint)preLease * (nuint)Unsafe.SizeOf<T>()),
            nameof(NativeWorkspace<T>),
            "NativeWorkspace.Constructor",
            budget,
            ownerId: _id));
        _capacity = preLease;
    }

    /// <summary>Gets the stable process-local backing owner identity.</summary>
    public long Id => _id;

    /// <summary>Captures real fixed backing and logical range demand, including during owner-thread callbacks and after release.</summary>
    /// <remarks>Checked Initialize publishes demand only on completion. Process temporarily enters already zero-initialized reusable storage but does not publish a persistent range. Its entered demand remains a real peak even if a later callback throws.</remarks>
    public NativeOwnerStatistics GetStatistics()
    {
        ValidateOwnerThread(nameof(GetStatistics));
        NativeOwnerStatistics statistics = CaptureDirectStatistics();
        GC.KeepAlive(this);
        return statistics;
    }

    /// <summary>Captures the direct block control and its lifetime histories without borrowing payload.</summary>
    /// <remarks>A workspace has no generations, scope epochs, bump traversal, retired banks, managed roots or quarantine. Capture remains owner-thread confined after release.</remarks>
    public NativeOwnerDiagnosticSnapshot CaptureDiagnosticSnapshot()
    {
        ValidateOwnerThread(nameof(CaptureDiagnosticSnapshot));
        NativeOwnerStatistics statistics = CaptureDirectStatistics();
        NativeOwnerDiagnosticSnapshot snapshot = new(statistics.Lifecycle, 0, 0,
            NativeMemoryAccounting.CurrentMetricsEpoch, statistics.SegmentCount, 0, 0,
            -1, -1, statistics.SegmentCount, statistics.AvailableSegmentCount,
            0, 0, 0, 0, 0, false)
        {
            OwnerId = _id,
            Model = NativeOwnerModel.ThreadConfinedWorkspace,
            OutstandingNativeBytes = statistics.OutstandingNativeBytes,
            PeakOutstandingNativeBytes = statistics.PeakOutstandingNativeBytes,
            InitializedPayloadBytes = statistics.InitializedPayloadBytes,
            PeakInitializedPayloadBytes = statistics.PeakInitializedPayloadBytes
        };
        GC.KeepAlive(this);
        return snapshot;
    }

    private NativeOwnerStatistics CaptureDirectStatistics()
    {
        bool active = _state == Active;
        // Positive one is a checked Initialize/Access/Read. Negative values
        // encode the already initialized Process range as ~length, including
        // zero and Int32.MaxValue. Every existing use/disposal guard tests != 0.
        int length = 0;
        if (active)
        {
            // UGG override: UGG7001
            // Why: Nothing is published yet, so there is no length to give.
            length = _activeUse < 0 ? ~_activeUse : _published != 0 ? _length : 0;
        }
        long initializedBytes = (long)length * Unsafe.SizeOf<T>();
        long backingBytes = checked((long)_block.ByteLength);
        int blockCount = _block.Pointer == IntPtr.Zero ? 0 : 1;
        return new NativeOwnerStatistics(active ? NativeOwnerLifecycle.Active : NativeOwnerLifecycle.Disposed,
            0, initializedBytes, backingBytes, 0, blockCount, length == 0 && _activeUse == 0 ? blockCount : 0,
            0, 0, 0, 1)
        {
            OwnerId = _id,
            Model = NativeOwnerModel.ThreadConfinedWorkspace,
            UsableCapacityBytes = backingBytes,
            OutstandingNativeBytes = backingBytes,
            PeakOutstandingNativeBytes = (long)_capacity * Unsafe.SizeOf<T>(),
            InitializedPayloadBytes = initializedBytes,
            PeakInitializedPayloadBytes = (long)_peakInitializedLength * Unsafe.SizeOf<T>()
        };
    }

    /// <summary>Gets the fixed physical element capacity.</summary>
    public int Capacity
    {
        get
        {
            ValidateAvailable(nameof(Capacity));
            return _capacity;
        }
    }

    /// <summary>Gets the published logical element count.</summary>
    public int Length
    {
        get
        {
            ValidateAvailable(nameof(Length));
            return _length;
        }
    }

    /// <summary>Initializes and publishes one logical range without first clearing its backing.</summary>
    public void Initialize(
        int length,
        NativeLeaseInitializer<T> initializer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        EnterUse(nameof(Initialize));
        try
        {
            ValidateLength(length);
            cancellationToken.ThrowIfCancellationRequested();
            int initializedLength = 0;
            NativeLeaseWriter<T> writer = new(
                _block.Pointer,
                length,
                ref initializedLength);
            initializer(writer);
            cancellationToken.ThrowIfCancellationRequested();
            if (initializedLength != length)
            {
                throw new InvalidOperationException(
                    $"The workspace initializer wrote {initializedLength} of {length} required elements.");
            }

            _length = length;
            _published = 1;
            _peakInitializedLength = Math.Max(_peakInitializedLength, length);
        }
        catch
        {
            _length = 0;
            _published = 0;
            throw;
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Runs one bounded mutation callback on the published range.</summary>
    public void Access(NativeLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnterUse(nameof(Access));
        try
        {
            ValidatePublished();
            action(new NativeLeaseView<T>(
                _block.Pointer,
                _length));
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Runs one bounded read callback on the published range.</summary>
    public TResult Read<TResult>(NativeLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnterUse(nameof(Read));
        try
        {
            ValidatePublished();
            return action(new NativeLeaseView<T>(
                _block.Pointer,
                _length));
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Processes one fixed native range through two bounded callbacks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Process<TResult>(
        int length,
        NativeSpanInitializer<T> initializer,
        NativeSpanReader<T, TResult> reader,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentNullException.ThrowIfNull(reader);
        EnterProcessUse(length);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureInitializedPrefix(length);
            Span<T> values = CreateSpan(length);
            initializer(values);
            cancellationToken.ThrowIfCancellationRequested();
            return reader(values);
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Processes one fixed native range with explicit callback state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Process<TState, TResult>(
        int length,
        scoped in TState state,
        NativeSpanStateProcessor<T, TState, TResult> processor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(processor);
        EnterProcessUse(length);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureInitializedPrefix(length);
            TResult result = processor(CreateSpan(length), state);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Processes one fixed native range with a compile-time processor and explicit state.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TResult Process<TState, TResult, TProcessor>(
        int length,
        scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        EnterProcessUse(length);
        try
        {
            EnsureInitializedPrefix(length);
            return TProcessor.Invoke(CreateSpan(length), in state);
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Processes one fixed native range with a compile-time processor, explicit state and cancellation.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    public TResult Process<TState, TResult, TProcessor>(
        int length,
        scoped in TState state,
        CancellationToken cancellationToken)
        where TState : allows ref struct
        where TProcessor : struct, INativeSpanProcessor<T, TState, TResult>
    {
        EnterProcessUse(length);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureInitializedPrefix(length);
            TResult result = TProcessor.Invoke(CreateSpan(length), in state);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            ExitUse();
        }
    }

    /// <summary>Removes logical visibility and retains the fixed native block.</summary>
    public void Reset()
    {
        ValidateAvailable(nameof(Reset));
        _length = 0;
        _published = 0;
    }

    /// <summary>Returns the fixed native block on the owner thread.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1065", Justification = "Disposal must reject active bounded use before freeing native memory.")]
    public void Dispose()
    {
        ValidateOwnerThread(nameof(Dispose));
        if (_activeUse != 0)
        {
            throw new InvalidOperationException(
                "NativeWorkspace.Dispose cannot run during a callback.");
        }

        ReleaseCore();
        GC.SuppressFinalize(this);
    }

    internal object StateForTest => this;

    // Teardown-only attribution. An owner-thread Dispose failure propagates to
    // the caller; a successful release leaves no native backing representation.
    internal static bool IsBackingReleasedForDiagnostics(object state)
    {
        // UGG override: UGG4002
        // Why: The argument is the state object a test took from this workspace, which is the workspace itself; any other type throws.
        var workspace = (NativeWorkspace<T>)state;
        return workspace._state == Released
            && workspace._block.Pointer == IntPtr.Zero
            && workspace._block.ByteLength == 0
            && workspace._activeUse == 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnterUse(string operation)
    {
        ValidateOwnerThread(operation);
        if (_state != Active)
        {
            ThrowDisposed();
        }

        if (_activeUse != 0)
        {
            throw new InvalidOperationException(
                $"NativeWorkspace.{operation} cannot nest inside an active callback.");
        }

        _activeUse = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ExitUse()
    {
        _activeUse = 0;
        GC.KeepAlive(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnterProcessUse(int length)
    {
        ValidateAvailable(nameof(Process));
        ValidateProcessLength(length);
        _activeUse = ~length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateAvailable(string operation)
    {
        ValidateOwnerThread(operation);
        if (_state != Active)
        {
            ThrowDisposed();
        }

        if (_activeUse != 0)
        {
            throw new InvalidOperationException(
                $"NativeWorkspace.{operation} cannot run during a callback.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateLength(int length)
    {
        if ((uint)length > (uint)_capacity)
        {
            throw new ArgumentOutOfRangeException(
                nameof(length),
                "The logical length exceeds the workspace capacity.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateProcessLength(int length)
    {
        ValidateLength(length);
        if (_published != 0)
        {
            throw new InvalidOperationException(
                "NativeWorkspace.Process requires Reset after a published range.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidatePublished()
    {
        if (_published == 0)
        {
            throw new InvalidOperationException(
                "NativeWorkspace requires a published range.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ValidateOwnerThread(string operation)
    {
        if (!_owner.IsCurrent())
        {
            throw new InvalidOperationException(
                $"NativeWorkspace.{operation} requires its owning thread.");
        }
    }

    private void ReleaseCore()
    {
        if (Interlocked.Exchange(ref _state, Released) != Active)
        {
            return;
        }

        NativeBlock block = _block.Value;
        _block.Clear();
        _length = 0;
        _published = 0;
        NativeBlockAllocator.Free(block);
    }

    // UGG override: UGG4002
    // Why: The workspace block is untyped memory, so it is viewed here as the workspace's element type.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe Span<T> CreateSpan(int length) =>
        new((void*)_block.Pointer, length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureInitializedPrefix(int length)
    {
        if (length > _peakInitializedLength)
        {
            ClearUninitializedSuffix(length);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe void ClearUninitializedSuffix(int length)
    {
        // A successful checked initializer establishes the same contiguous
        // frontier as a direct-span borrow. Neither Reset nor failed writes
        // invalidate already initialized bytes. Never expose the suffix until
        // it has been cleared; no second preparation field is needed.
        int count = length - _peakInitializedLength;
        // UGG override: UGG4002
        // Why: The workspace block is untyped bytes, and the suffix to clear is counted in elements.
        new Span<T>((T*)_block.Pointer + _peakInitializedLength, count).Clear();
        nuint bytes = (nuint)(uint)count * (nuint)Unsafe.SizeOf<T>();
        NativeMemoryAccounting.RecordStorageClear(bytes, bytes);
        _peakInitializedLength = length;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowDisposed()
    {
        throw new ObjectDisposedException(
            $"NativeWorkspace<{typeof(T).Name}>");
    }

    /// <summary>Releases abandoned native storage as an emergency action.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An emergency finalizer must never let cleanup exceptions terminate the process.")]
    ~NativeWorkspace()
    {
        try
        {
            ReleaseCore();
        }
        // UGG override: UGG3106
        // Why: This finalizer must not throw; a block not freed when an error occurs may stay allocated until the process exits.
        catch
        {
        }
    }
}
