using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

// The control of a transferable lease from a synchronized pool. Disposal
// returns the lease to its pool and parks the control on the disposing thread;
// that thread's next transferable rent of the same element type takes it
// instead of allocating another finalizable control. A parked control holds no
// storage, kernel or budget, and keeps its finalizer registration, which then
// finds nothing to return. Values from an earlier lifetime are stale: their
// authority version is below the lifetime's first.
internal sealed class NativePoolTransferControl<T> : NativeTransferControl<T>
    where T : unmanaged
{
    // UGG override: UGG7001
    // Why: A thread keeps this many idle controls of one element type; more would keep more memory for each thread.
    private const int ParkCapacity = 8;
    private static readonly int s_parkedSlot = NativeThreadState.AllocateTypedSlot();

    // A full thread stack travels to a thread with an empty one, a stack at a
    // time: in a pipeline the consuming thread returns every control and the
    // producing thread rents every lease. Deep enough for thousands of
    // transfers outstanding at once, as the direct transfer depot is.
    private static readonly NativeParkingDepot<NativePoolTransferControl<T>> s_depot = new(ParkCapacity, magazineLimit: 512);

    private long _lifetimeFirstVersion = 1;
    private NativeThreadState? _homeThread;
    private long _homeBlock;

    private NativePoolTransferControl(
        NativeOwnerKernel kernel,
        NativeAllocation allocationState,
        long generation,
        long allocationId)
        : base(kernel, allocationState, generation, allocationId)
    {
    }

    internal static NativeTransfer<T> Publish(
        NativeOwnerKernel kernel,
        NativePoolLease lease,
        string operation)
    {
        NativeThreadState thread = NativeThreadState.Current;
        ParkedControls? parked = thread.GetTyped<ParkedControls>(s_parkedSlot);
        if (parked is not { Count: > 0 } && s_depot.HasFull)
        {
            parked ??= CreateParkedControls(thread);
            parked.Refill();
        }

        if (parked is { Count: > 0 })
        {
            NativePoolTransferControl<T> reused = parked.Pop();
            long first = NextVersion(reused.CurrentAuthorityVersion);
            Volatile.Write(ref reused._lifetimeFirstVersion, first);
            reused.BeginKernelLifetime(kernel, lease.AllocationState, lease.Generation, lease.AllocationId, first);
            reused.SetHomeThread(thread);
            return NativeTransfer<T>.CreateAdmitted(reused, first);
        }

        NativePoolTransferControl<T> control;
        try
        {
            control = new NativePoolTransferControl<T>(kernel, lease.AllocationState, lease.Generation, lease.AllocationId);
        }
        catch
        {
            kernel.ReturnLease(lease.Generation, lease.AllocationId, operation);
            throw;
        }

        control.SetHomeThread(thread);
        return NativeTransfer<T>.CreateAdmitted(control, 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetHomeThread(NativeThreadState thread)
    {
        _homeThread = thread;
        _homeBlock = (long)NativeOwnerThread.CurrentBlock();
    }

    // Returns the lease, publishes Disposed and parks the control. A failed
    // return leaves the caller's disposal to restore or retire the control.
    internal bool TryHandOffPoolControl()
    {
        if (IsSharing || NativeMemoryTestHooks.FaultInjectionPending)
        {
            return false;
        }

        NativeThreadState? home = _homeThread;
        long homeBlock = _homeBlock;
        ReturnStorage("NativeTransfer.Dispose");
        _homeThread = null;
        _homeBlock = 0;
        PublishControlState(Disposed);

        if (home is not null && (long)NativeOwnerThread.CurrentBlock() == homeBlock)
        {
            home.ParkBusy = 1;
            if (Volatile.Read(ref home.Ended) == 0)
            {
                ParkedControls? fastParked = home.GetTyped<ParkedControls>(s_parkedSlot);
                if (fastParked is not null && fastParked.Count < ParkCapacity)
                {
                    fastParked.Push(this);
                    Volatile.Write(ref home.ParkBusy, 0);
                    return true;
                }
            }

            Volatile.Write(ref home.ParkBusy, 0);
        }

        ParkPoolControlSlow();
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "A control that cannot park disarms its acquisition-time finalizer after a successful return.")]
    private void ParkPoolControlSlow()
    {
        NativeThreadState thread = NativeThreadState.Current;
        ParkedControls parked = thread.GetTyped<ParkedControls>(s_parkedSlot) ?? CreateParkedControls(thread);
        if (parked.Count == ParkCapacity)
        {
            parked.Spill();
        }

        if (parked.Count < ParkCapacity)
        {
            parked.Push(this);
        }
        else
        {
            GC.SuppressFinalize(this);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ParkedControls CreateParkedControls(NativeThreadState thread)
    {
        ParkedControls parked = new();
        thread.SetTyped(s_parkedSlot, parked);
        return parked;
    }

    private sealed class ParkedControls
    {
        private readonly NativePoolTransferControl<T>?[] _items = new NativePoolTransferControl<T>?[ParkCapacity];

        internal int Count;

        internal void Push(NativePoolTransferControl<T> control) => _items[Count++] = control;

        internal void Spill()
        {
            if (s_depot.TrySpill(_items, Count))
            {
                Count = 0;
            }
        }

        internal void Refill() => Count = s_depot.TryRefill(_items);

        internal NativePoolTransferControl<T> Pop()
        {
            // UGG override: UGG4003
            // Why: Slots below the count hold an object; it is cleared only after the count has moved below it.
            NativePoolTransferControl<T> control = _items[--Count]!;
            _items[Count] = null;
            return control;
        }
    }

    internal override NativeTransferStatistics CaptureSnapshot(long bindingVersion)
    {
        long first = Volatile.Read(ref _lifetimeFirstVersion);
        long derivedFieldBytes = IntPtr.Size + 2L * sizeof(long);
        if (bindingVersion < first)
        {
            // A value from an earlier lifetime of this reused control: that
            // lifetime ended by returning its lease.
            return new NativeTransferStatistics
            {
                OwnerId = Id,
                BindingVersion = bindingVersion,
                AuthorityVersion = CurrentAuthorityVersion,
                Lifecycle = NativeTransferLifecycle.Returned,
                PayloadReturnCount = 1,
                ControlFieldBytes = base.CaptureSnapshot(bindingVersion).ControlFieldBytes + derivedFieldBytes
            };
        }

        NativeTransferStatistics actual = base.CaptureSnapshot(bindingVersion);
        return actual with
        {
            MoveCount = actual.AuthorityVersion - first,
            ControlFieldBytes = actual.ControlFieldBytes + derivedFieldBytes
        };
    }
}
