using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A prepared binding for initialized immutable native data; assignment does not acquire another owner.</summary>
/// <typeparam name="T">The initialized unmanaged element type.</typeparam>
[StructLayout(LayoutKind.Sequential)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "An ownership binding has no value-equality contract; assignment aliases one release identity.")]
public readonly struct NativeShared<T> : IDisposable where T : unmanaged
{
    private readonly NativeTransferControl<T>? _payload;
    // The binding's own sharing control: a payload control can serve a later
    // lifetime after its shared payload returned, and stale bindings must
    // still reach the control that rejects them.
    private readonly NativeSharedControl<T>? _control;
    private readonly int _slot;
    private readonly long _version;
    private readonly int _offset;
    private readonly int _length;

    internal NativeShared(NativeTransferControl<T> payload, NativeSharedControl<T> control, int slot, long version, int offset, int length)
    {
        _payload = payload; _control = control; _slot = slot; _version = version; _offset = offset; _length = length;
    }

    /// <summary>Gets the non-reusable payload identity, not an address.</summary>
    // Contrived: after disposal the control may have been reused, and Id then names the new payload.
    public long Id => Control.Id;
    /// <summary>Gets this binding's immutable logical range length, not its retained backing cost.</summary>
    public int Length => _length;
    /// <summary>Gets a consistent observation even after this binding has released its authority.</summary>
    public NativeSharingStatistics CaptureSnapshot() => Control.CaptureSnapshot(_version);

    /// <summary>Retries failed payload cleanup without reopening ownership; false means a surviving binding or entered read still prevents return.</summary>
    public bool TryCompletePayloadReturn() => Control.TryCompletePayloadReturn(_version, Payload);

    /// <summary>Prepares all sharing metadata, consumes unique ownership, and publishes initialized read-only storage.</summary>
    /// <remarks>Invalid preparation and metadata failure precede consumption; failures after destructive movement consume the source and return its storage.</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Typed destructive conversion consumes the exact unique element type through a ref binding.")]
    public static NativeShared<T> Create(ref NativeTransfer<T>? source, NativeSharingPreparation preparation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(preparation.StrongBindingCount, nameof(preparation));
        ArgumentOutOfRangeException.ThrowIfNegative(preparation.WeakBindingCount, nameof(preparation));
        NativeTransfer<T> observed = source ?? throw new ArgumentNullException(nameof(source));
        if (observed.CustodyForSharing.MemoryIsPinned)
        {
            throw new InvalidOperationException("The transfer has a pinned Memory<T>; release the pin before sharing it.");
        }

        int length = observed.Length;
        NativeMemoryTestHooks.CheckManagedPublicationBoundary("NativeShared.Create", 1, "sharing metadata preparation");
        NativeSharedControl<T> control = NativeSharedControl<T>.Acquire(preparation, observed.Id);
        NativeTransferControl<T> payload = observed.CustodyForSharing;
        control.PreparePayloadReference(payload);
        NativeTransfer<T>? moved = null;
        if (!NativeMemoryTestHooks.FaultInjectionPending
            && payload.TryPinDirectForSharing(observed.SharingAuthorityVersion, control))
        {
            source = null;
        }
        else
        {
            moved = NativeTransfer<T>.Move(ref source);
        }

        try
        {
            if (moved is NativeTransfer<T> unique)
            {
                payload.InitializeSharing(unique.SharingAuthorityVersion, control);
            }

            NativeMemoryTestHooks.CheckManagedPublicationBoundary("NativeShared.Create", 2, "the initial strong binding");
            return control.PublishInitial(payload, length);
        }
        catch (Exception initializationFailure)
        {
            try { payload.AbortSharingInitialization(); }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Shared publication and cleanup both failed.", initializationFailure, cleanupFailure);
            }
            throw;
        }
    }

    /// <summary>Acquires one independent strong binding, returning false only for prepared slot exhaustion.</summary>
    public bool TryShare(out NativeShared<T> share, out NativeSharingExhaustionReason reason) =>
        Control.TryShare(Payload, _slot, _version, _offset, _length, out share, out reason);

    /// <summary>Acquires a read-only slice while retaining the complete original backing extent.</summary>
    public bool TrySlice(int offset, int length, out NativeShared<T> slice, out NativeSharingExhaustionReason reason)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (offset > _length || length > _length - offset)
            throw new ArgumentOutOfRangeException(nameof(length), "The slice exceeds this binding's logical range.");
        return Control.TryShare(Payload, _slot, _version, checked(_offset + offset), length, out slice, out reason);
    }

    /// <summary>Acquires one weak observer without retaining the payload or its pooled owner.</summary>
    public bool TryDowngrade(out NativeWeak<T> weak, out NativeSharingExhaustionReason reason) =>
        Control.TryDowngrade(_slot, _version, _offset, _length, out weak, out reason);

    /// <summary>Gets a <see cref="ReadOnlyMemory{T}"/> over this binding's range, for APIs that cannot take a span across an await.</summary>
    /// <returns>The memory; repeated calls on the same binding allocate nothing.</returns>
    /// <remarks>
    /// The memory is valid only while this binding is live. After <see cref="Dispose"/>, reading its
    /// <see cref="ReadOnlyMemory{T}.Span"/> throws <see cref="ObjectDisposedException"/>.
    /// Pinning it keeps the payload alive: disposing the binding while pinned does not throw, and the
    /// payload is returned after the last pin is released. It can be used from any thread.
    /// </remarks>
    /// <exception cref="InvalidOperationException">This binding is stale, released or expired.</exception>
    public ReadOnlyMemory<T> AsMemory()
    {
        NativeSharedControl<T> control = Control;
        if (!control.IsReadable(_slot, _version))
        {
            throw new InvalidOperationException("This strong binding is stale, released or expired.");
        }

        return Payload.SharedMemory(control, _slot, _version, _offset, _length);
    }

    /// <summary>Runs one entered synchronous read-only bounded callback.</summary>
    public void Access(NativeReadOnlyLeaseAction<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeTransferControl<T> payload = Payload;
        NativeSharedControl<T> control = Control;
        control.EnterRead(payload, _slot, _version);
        try { action(payload.GetView(_offset, _length)); }
        catch (Exception failure) { control.ExitFailedRead(payload, _slot, _version, weak: false, failure); throw; }
        control.ExitRead(payload, _slot, _version);
        GC.KeepAlive(payload);
    }

    /// <summary>Computes a non-ref-struct result in one entered synchronous read-only callback.</summary>
    public TResult Read<TResult>(NativeReadOnlyLeaseFunc<T, TResult> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeTransferControl<T> payload = Payload;
        NativeSharedControl<T> control = Control;
        control.EnterRead(payload, _slot, _version);
        TResult result;
        try { result = action(payload.GetView(_offset, _length)); }
        catch (Exception failure) { control.ExitFailedRead(payload, _slot, _version, weak: false, failure); throw; }
        control.ExitRead(payload, _slot, _version);
        GC.KeepAlive(payload);
        return result;
    }

    /// <summary>Runs one compile-time read-only processor in one entered synchronous read.</summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    public TResult Process<TState, TResult, TProcessor>(scoped in TState state)
        where TState : allows ref struct
        where TProcessor : struct, INativeReadOnlySpanProcessor<T, TState, TResult>
    {
        NativeTransferControl<T> payload = Payload;
        NativeSharedControl<T> control = Control;
        control.EnterRead(payload, _slot, _version);
        TResult result;
        try { result = TProcessor.Invoke(payload.GetView(_offset, _length).AsSpan(), in state); }
        catch (Exception failure) { control.ExitFailedRead(payload, _slot, _version, weak: false, failure); throw; }
        control.ExitRead(payload, _slot, _version);
        GC.KeepAlive(payload);
        return result;
    }

    /// <summary>Explicitly copies this slice into independent unique ownership after full overlap admission.</summary>
    /// <remarks>False means native-budget exhaustion before allocation or copying. Other failures throw and preserve this source. Empty copies do not invent backing or copy events.</remarks>
    public bool TryDetach(NativeMemoryBudget budget, out NativeTransfer<T> detached)
    {
        ArgumentNullException.ThrowIfNull(budget);
        detached = default;
        NativeTransferControl<T> payload = Payload;
        Control.EnterRead(payload, _slot, _version);
        try
        {
            long ownerId = NativeOwnerIdentity.Next();
            nuint bytes = checked((nuint)_length * (nuint)Unsafe.SizeOf<T>());
            if (!budget.TryReserve(bytes, out _, ownerId))
            {
                Control.RecordDetachRefusal();
                return false;
            }
            NativeBlock block = NativeBlockAllocator.Allocate(bytes, nameof(NativeShared<T>),
                "NativeShared.Detach", budget, ownerId, alreadyReserved: true);
            bool published = false;
            try
            {
                NativeTransfer<T> destination = NativeTransfer<T>.CreateOwnedBlock(block, _length, _length);
                try
                {
                    unsafe { payload.GetView(_offset, _length).CopyTo(new Span<T>((void*)block.Pointer, _length)); }
                    detached = destination;
                    published = true;
                    Control.RecordDetach();
                    return true;
                }
                catch { published = true; destination.Dispose(); throw; }
            }
            finally { if (!published) NativeBlockAllocator.Free(block); }
        }
        finally { Control.ExitRead(payload, _slot, _version); GC.KeepAlive(payload); }
    }

    /// <summary>Releases this independently acquired binding once; aliases cannot decrement ownership twice.</summary>
    public void Dispose() => Control.ReleaseStrong(Payload, _slot, _version);

    private NativeTransferControl<T> Payload => _payload
        ?? throw new NativeAllocationUninitializedException(nameof(NativeShared<T>), "ownership operation");

    private NativeSharedControl<T> Control => _control
        ?? throw new NativeAllocationUninitializedException(nameof(NativeShared<T>), "ownership operation");
}

/// <summary>A prepared versioned observer retaining only control metadata, never payload storage or its allocator.</summary>
/// <typeparam name="T">The observed immutable unmanaged element type.</typeparam>
[StructLayout(LayoutKind.Sequential)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "An observer binding has no value-equality contract; assignment aliases one release identity.")]
public readonly struct NativeWeak<T> : IDisposable where T : unmanaged
{
    private readonly NativeSharedControl<T>? _control;
    private readonly int _slot;
    private readonly long _version;
    private readonly int _offset;
    private readonly int _length;

    internal NativeWeak(NativeSharedControl<T> control, int slot, long version, int offset, int length)
    {
        _control = control; _slot = slot; _version = version; _offset = offset; _length = length;
    }

    /// <summary>Gets the non-reusable observed payload identity.</summary>
    // Contrived: after disposal the control may have been reused, and Id then names the new payload.
    public long Id => Control.Id;
    /// <summary>Gets whether strong ownership has permanently expired; validates this observer's release identity.</summary>
    public bool IsExpired => Control.IsExpired(_slot, _version);
    /// <summary>Gets actual metadata and lifetime state without acquiring payload ownership.</summary>
    public NativeSharingStatistics CaptureSnapshot() => Control.CaptureSnapshot(_version);
    /// <summary>Retries failed payload cleanup without upgrading or retaining the payload after this call.</summary>
    public bool TryCompletePayloadReturn() => Control.TryCompletePayloadReturn(_version);
    /// <summary>Atomically acquires a strong binding or reports expiration/strong-slot exhaustion without allocating.</summary>
    public bool TryUpgrade(out NativeShared<T> shared, out NativeSharingExhaustionReason reason) =>
        Control.TryUpgrade(_slot, _version, _offset, _length, out shared, out reason);
    /// <summary>Releases this prepared observer once; aliases cannot release a reused observer slot.</summary>
    public void Dispose() => Control.ReleaseWeak(_slot, _version);

    /// <summary>Runs one compile-time read-only processor over the payload while strong ownership lasts, without acquiring a strong binding.</summary>
    /// <param name="state">Explicit state passed to the processor.</param>
    /// <param name="result">The processor result; default when the payload has expired.</param>
    /// <returns>False when strong ownership has expired; the processor did not run.</returns>
    /// <remarks>
    /// Equivalent to <see cref="TryUpgrade"/>, a read and disposing the strong binding, without taking the
    /// sharing control's gate or a strong slot: the read holds the payload like a strong reader until the
    /// processor returns. It does not count as an upgrade in <see cref="CaptureSnapshot"/>.
    /// </remarks>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type, which cannot contain the borrowed span.</typeparam>
    /// <typeparam name="TProcessor">The processor; its static member is called without a delegate.</typeparam>
    public bool TryProcess<TState, TResult, TProcessor>(scoped in TState state, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TResult result)
        where TState : allows ref struct
        where TProcessor : struct, INativeReadOnlySpanProcessor<T, TState, TResult>
    {
        NativeSharedControl<T> control = Control;
        NativeTransferControl<T>? payload = control.TryEnterWeakRead(_slot, _version);
        if (payload is null)
        {
            result = default;
            return false;
        }

        try { result = TProcessor.Invoke(payload.GetView(_offset, _length).AsSpan(), in state); }
        catch (Exception failure) { control.ExitFailedRead(payload, _slot, _version, weak: true, failure); throw; }
        control.ExitWeakRead(payload, _slot, _version);
        GC.KeepAlive(payload);
        return true;
    }

    /// <summary>Computes a result in one read-only callback over the payload while strong ownership lasts, without acquiring a strong binding.</summary>
    /// <param name="action">The bounded callback.</param>
    /// <param name="result">The callback result; default when the payload has expired.</param>
    /// <returns>False when strong ownership has expired; the callback did not run.</returns>
    /// <remarks>See <see cref="TryProcess{TState, TResult, TProcessor}"/>.</remarks>
    public bool TryRead<TResult>(NativeReadOnlyLeaseFunc<T, TResult> action, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TResult result)
    {
        ArgumentNullException.ThrowIfNull(action);
        NativeSharedControl<T> control = Control;
        NativeTransferControl<T>? payload = control.TryEnterWeakRead(_slot, _version);
        if (payload is null)
        {
            result = default;
            return false;
        }

        try { result = action(payload.GetView(_offset, _length)); }
        catch (Exception failure) { control.ExitFailedRead(payload, _slot, _version, weak: true, failure); throw; }
        control.ExitWeakRead(payload, _slot, _version);
        GC.KeepAlive(payload);
        return true;
    }

    private NativeSharedControl<T> Control => _control
        ?? throw new NativeAllocationUninitializedException(nameof(NativeWeak<T>), "observer operation");
}
