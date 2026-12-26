namespace Supprocom.NativeAllocationManagement;

// Immutable sharing reuses acquisition-time custody and its emergency finalizer.
// Weak observers retain only NativeSharedControl, never this storage owner.
internal partial class NativeTransferControl<T> where T : unmanaged
{
    // UGG override: UGG4003
    // Why: This is read only on sharing paths, which run after the sharing control has been set.
    internal NativeSharedControl<T> Control => _sharingControl!;

    // A direct payload consumes its unique binding and pins in one state
    // transition: the move that NativeShared.Create would publish and the pin
    // that follows it end in the same state. False changes nothing, and the
    // caller takes the move and pin path, which reports the reason.
    internal bool TryPinDirectForSharing(long authorityVersion, NativeSharedControl<T> control)
    {
        if (_kernel is not null || !TryClaim(authorityVersion, Active, Moving, out _))
        {
            return false;
        }

        // The claim and an entering unique callback's admission CAS or
        // increment are both full fences: the callback sees Moving and leaves,
        // or this sees it.
        if (BorrowsRemainActive(authorityVersion))
        {
            PublishControlState(Active);
            return false;
        }

        PublishAuthorityVersion(NextVersion(authorityVersion));
        NativeMemoryBudget? budget = _block.Budget;
        TraceOwnership(budget, NativeMemoryTraceKind.Moved);
        _sharingControl = control;
        nuint ownedBytes = _block.ByteLength;
        PublishControlState(Shared);
        control.ConfigureStorage(ownedBytes, 0, budget, ownedBytes == 0 ? 0 : 1);
        return true;
    }

    internal unsafe void InitializeSharing(long authorityVersion, NativeSharedControl<T> control)
    {
        _sharingControl = control;
        if (!TryClaim(authorityVersion, Active, Moving, out int found)) ThrowInactive("NativeShared.Pin", Refused(found));
        if (CloseSharedAndReadCount() + (Volatile.Read(ref _loneBorrow) == authorityVersion ? 1 : 0) != 0
            && BorrowsRemainActive(authorityVersion))
        {
            OpenSharedAdmission();
            PublishControlState(Active);
            throw new InvalidOperationException("Shared custody cannot begin during an entered unique callback.");
        }
        nuint ownedBytes;
        nuint borrowedBytes;
        NativeMemoryBudget? budget;
        long ordinal;
        try
        {
            if (_kernel is null)
            {
                ownedBytes = _block.ByteLength;
                borrowedBytes = 0;
                budget = _block.Budget;
                ordinal = ownedBytes == 0 ? 0 : 1;
            }
            else
            {
                _kernel.PrepareTransferReturnCapacity(_block.MetricsEpoch, _block.OwnerId);
                NativeOperationToken token = EnterKernelOperation("NativeShared.Pin");
                try
                {
                    // UGG override: UGG4003
                    // Why: This branch runs only for a control with an owner, which holds its record until the storage is returned.
                    NativeSegment? segment = _allocationState!.Segment;
                    // UGG override: UGG4003
                    // Why: A lease with elements has a segment behind its record; an empty one takes the zero address instead.
                    IntPtr pointer = _length == 0 ? IntPtr.Zero : (IntPtr)((byte*)segment!.Pointer + _allocationState.OffsetBytes);
                    ownedBytes = segment?.AllocationByteLength ?? 0;
                    borrowedBytes = segment is { AllocationByteLength: 0 } ? segment.ByteLength : 0;
                    budget = _block.Budget;
                    ordinal = segment?.AllocationOrdinal ?? 0;
                    // Pooled storage is still returned through its kernel. This
                    // descriptor caches numeric extent and the entered pointer/budget;
                    // it does not acquire direct-block return authority.
                    _block.SetPointer(pointer);
                    token.MoveToSharingCustody(out _sharingAllocationEntered, out _sharingGenerationEntered);
                }
                finally { token.Dispose(); }
            }
            PublishControlState(Shared);
        }
        catch
        {
            OpenSharedAdmission();
            PublishControlState(Active);
            throw;
        }
        control.ConfigureStorage(ownedBytes, borrowedBytes, budget, ordinal);
    }

    // UGG override: UGG4002
    // Why: Leased memory is an address until the lease that knows its element type refers to it.
    internal unsafe NativeReadOnlyLeaseView<T> GetView(int offset, int length) =>
        new(new ReadOnlySpan<T>((void*)_block.Pointer, checked(offset + length)).Slice(offset, length));

    // The finalizer thread passes false: a control parked there would never
    // serve another value.
    internal void ReturnSharedPayload(bool mayPark = true)
    {
        if (StorageHasBeenReturned)
        {
            CompleteSharedPayloadReturn(mayPark);
            return;
        }
        int observed = CompareExchangeState(Disposing, Shared);
        if (observed is Moving or Disposing)
        {
            // A rejected stale unique operation can briefly own the private
            // cleanup state after failed pin preparation. Do not strand the
            // release gate, overwrite that operation, or invent completion.
            Control.DeferPayloadReturn();
            return;
        }
        try
        {
            if (observed is not (Shared or Active)) ThrowInactive("NativeShared.Return", observed);
            NativeMemoryTestHooks.CheckManagedPublicationBoundary("NativeShared.Return", 3, "payload authority return");
            if (observed == Active)
            {
                // A failed pin has not published sharing. Only the private moved
                // binding retains return authority; stale aliases stay invalid.
                Dispose(CurrentAuthorityVersion);
            }
            else
            {
                ReleaseSharingPin();
                // UGG override: UGG3105
                // Why: True means parking has already recorded and completed this payload's return, so the ordinary return below is skipped.
                if (mayPark && TryParkSharedPayload())
                {
                    return;
                }

                ReturnStorage("NativeTransfer.Dispose");
                PublishControlState(Disposed);
            }
            CompleteSharedPayloadReturn(mayPark);
        }
        catch (Exception returnFailure)
        {
            bool returned = StorageHasBeenReturned;
            // Publish custody readiness before allowing another retry. The
            // Active fallback's Dispose owns its own state restoration.
            if (observed == Shared) PublishControlState(returned ? Disposed : Shared);
            Control.RecordReturnFailure();
            NativeMemoryTestHooks.NotifyBeforeOperationEntry("NativeShared.RetryReady");
            if (returned)
            {
                try { CompleteSharedPayloadReturn(mayPark); }
                catch (Exception observationFailure)
                {
                    throw new AggregateException("Storage return completed but its observations failed.", returnFailure, observationFailure);
                }
            }
            throw;
        }
    }

    // A reusable control returns its shared payload by parking for a later
    // lifetime; see NativeBuilderControl. False leaves the ordinary return.
    private protected virtual bool TryParkSharedPayload() => false;

    // The sharing control recorded the payload return; this lifetime's
    // sharing ends. Its bindings hold that control, not this one.
    private protected void EndSharing() => _sharingControl = null;

    private void ReleaseSharingPin()
    {
        if (!_sharingAllocationEntered && !_sharingGenerationEntered) return;
        // UGG override: UGG4003
        // Why: A pin is recorded only for a control with an owner, so the owner is present when this line is reached.
        NativeOwnerKernel kernel = _kernel!;
        // UGG override: UGG4003
        // Why: A pin is recorded only for a control with an owner, so its record is present when this line is reached.
        NativeAllocation allocation = _allocationState!;
        NativeGeneration generation = allocation.GenerationState;
        bool allocationEntered = _sharingAllocationEntered;
        bool generationEntered = _sharingGenerationEntered;
        _sharingAllocationEntered = false;
        _sharingGenerationEntered = false;
        try { kernel.ExitOperation(generation, allocation, allocationEntered, generationEntered, "NativeShared.Pin"); }
        finally { GC.KeepAlive(generation.Owner); }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "Actual shared payload return disarms the existing acquisition-time emergency finalizer; no second finalizable wrapper is allocated.")]
    private void CompleteSharedPayloadReturn(bool mayPark)
    {
        try { Control.RecordPayloadReturn(mayPark); }
        finally { GC.SuppressFinalize(this); }
    }

    internal void AbortSharingInitialization()
    {
        if (Control.BeginAbandonedRelease()) ReturnSharedPayload();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Emergency native cleanup cannot propagate into process termination; a failed actual return is retried by finalization.")]
    private void FinalizeSharedPayload()
    {
        try
        {
            NativeMemoryTestHooks.NotifyBeforeOperationEntry("NativeShared.Finalize");
            if (Control.BeginAbandonedRelease()) ReturnSharedPayload(mayPark: false);
        }
        catch { GC.ReRegisterForFinalize(this); }
    }
}
