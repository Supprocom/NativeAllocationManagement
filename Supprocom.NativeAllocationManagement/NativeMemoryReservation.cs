using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A transferable pre-producer permission over one declared unmanaged range and its prepared ownership control.</summary>
/// <remarks>Copies alias one release identity. Admission is not an OS allocation guarantee; PrepareBacking establishes no-growth backing before production.</remarks>
[StructLayout(LayoutKind.Sequential)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "A linear producer permission deliberately has no value-equality contract; copying it acquires no independent ownership.")]
public readonly struct NativeMemoryReservation<T> : IDisposable where T : unmanaged
{
    private readonly NativeMemoryReservationControl<T>? _control;
    private readonly long _authorityVersion;

    internal NativeMemoryReservation(NativeMemoryReservationControl<T> control, long authorityVersion)
    {
        _control = control;
        _authorityVersion = authorityVersion;
    }

    /// <summary>Gets immutable control lineage, not initialized native authority.</summary>
    public long Id => GetControl(nameof(Id)).Id;

    /// <summary>Destructively moves producer permission, without allocating or acquiring a second charge.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Destructive permission movement consumes the exact unmanaged element type through a ref source.")]
    public static NativeMemoryReservation<T> Move(ref NativeMemoryReservation<T>? source)
    {
        NativeMemoryReservation<T> observed = source ?? throw new ArgumentNullException(nameof(source));
        source = null;
        NativeMemoryReservationControl<T> control = observed.GetControl(nameof(Move));
        return new(control, control.MoveReservation(observed._authorityVersion));
    }

    /// <summary>Acquires admitted backing before producing payload; failure throws and preserves permission for retry or cancellation.</summary>
    /// <remarks>Cancellation checked after successful acquisition can leave prepared backing held by this still-owning reservation.</remarks>
    public void PrepareBacking(CancellationToken cancellationToken = default) =>
        GetControl(nameof(PrepareBacking)).PrepareBacking(_authorityVersion, cancellationToken);

    /// <summary>[wording: NativeMemoryReservation&lt;T&gt;.Activate was removed with NativeTransfer&lt;T&gt;.]</summary>
    [Obsolete("NativeMemoryReservation<T>.Activate was removed with NativeTransfer<T>. Use NativeLayoutReservation.Activate for admitted layouts, or allocate per thread with NativePool<T>, NativeArena, or NativeRegion.", error: true)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Obsolete migration stub for removed activation entry point.")]
    public static NativeTransfer<T> Activate(ref NativeMemoryReservation<T>? source,
        NativeLeaseInitializer<T> initializer, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("NativeMemoryReservation<T>.Activate was removed.");

    /// <summary>Cancels pending permission or physically frees its prepared unpublished backing, exactly once.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1065", Justification = "Disposal rejects stale or actively preparing permission before returning its resource.")]
    public void Dispose() => GetControl(nameof(Dispose)).DisposeReservation(_authorityVersion);

    /// <summary>Samples actual permission and control state; available on stale or returned non-default values without reopening authority.</summary>
    public NativeMemoryReservationStatistics CaptureSnapshot() => GetControl(nameof(CaptureSnapshot)).CaptureReservation(_authorityVersion);

    /// <summary>Retries idle consumed terminal cleanup without reopening producer permission or unique authority.</summary>
    public bool TryCompletePayloadReturn() => GetControl(nameof(TryCompletePayloadReturn)).TryCompletePayloadReturn();

    internal object? Control => _control;

    private NativeMemoryReservationControl<T> GetControl(string operation) => _control
        ?? throw new NativeAllocationUninitializedException(nameof(NativeMemoryReservation<T>), operation);
}

internal class NativeMemoryReservationControl<T> where T : unmanaged
{
    private protected const int Active = 1;
    private protected const int Moving = 2;
    private const int Moved = 3;
    private protected const int Disposing = 4;
    private protected const int Disposed = 5;
    private protected const int Retiring = 6;
    private protected const int Finalized = 7;
    private const int Reserved = 8;
    private protected const int Preparing = 9;

    private readonly long _ownerId;
    private readonly long _budgetId;
    private NativeBlockSlot _block;
    private readonly int _declaredLength;
    private int _state;
    private int _operationAdmission;
    private int _loneBorrow;
    private long _authorityVersion = 1;
    private int _payloadReturned;
    private long _returnFailures;
    private bool _historyOverflowed;
    private long _initialUniqueVersion;
    private long _preparationFailures;
    private NativeMemoryReservationOutcome _outcome;
    private bool _backingPrepared;

    internal NativeMemoryReservationControl(NativeMemoryBudget budget, long ownerId, int length)
    {
        _block.Set(new NativeBlock(IntPtr.Zero, 0, 0, budget, ownerId));
        _ownerId = ownerId;
        _budgetId = budget.Id;
        _declaredLength = length;
        _outcome = NativeMemoryReservationOutcome.Pending;
    }

    internal long Id => _ownerId;
    private protected int DeclaredLength => _declaredLength;
    private protected NativeBlock OwnedBlock => _block.Value;
    private protected long BackingOrdinal => _block.Pointer == IntPtr.Zero ? 0 : 1;
    private protected bool HasActivated => Volatile.Read(ref _initialUniqueVersion) != 0;
    private protected bool StorageReturned => Volatile.Read(ref _payloadReturned) != 0;
    private protected bool ReservationHistoryOverflowed => Volatile.Read(ref _historyOverflowed);

    private nuint RequiredBytes => checked((nuint)_declaredLength * (nuint)Unsafe.SizeOf<T>());
    private NativeMemoryBudget Budget => _block.Budget!;

    internal virtual long ControlFieldBytes =>
        Unsafe.SizeOf<NativeBlockSlot>() + 6L * sizeof(long) + 6L * sizeof(int) + 2L * sizeof(bool);

    internal void PublishAdmission() => Volatile.Write(ref _state, Reserved);

    internal NativeMemoryReservationStatistics CaptureReservation(long bindingVersion)
    {
        int state = Volatile.Read(ref _state);
        long authority = Volatile.Read(ref _authorityVersion);
        bool returned = Volatile.Read(ref _payloadReturned) != 0;
        long initialVersion = Volatile.Read(ref _initialUniqueVersion);
        bool obligation = initialVersion == 0 && !returned && state != 0;
        return new()
        {
            BudgetId = _budgetId,
            OwnerId = _ownerId,
            BindingVersion = bindingVersion,
            AuthorityVersion = authority,
            BindingIsActive = obligation && state == Reserved && bindingVersion == authority,
            Outcome = _outcome,
            DeclaredLength = _declaredLength,
            RequestedBytes = checked((long)RequiredBytes),
            ReservedBytes = obligation && !_backingPrepared ? checked((long)RequiredBytes) : 0,
            OwnedBackingBytes = returned ? 0 : (long)_block.ByteLength,
            PeakOwnedBackingBytes = (long)_block.ByteLength,
            BackingIsPrepared = _backingPrepared,
            ReservationMoveCount = (initialVersion == 0 ? authority : initialVersion) - 1,
            BackingPreparationFailureCount = Volatile.Read(ref _preparationFailures),
            HasReservationReturnObligation = obligation,
            ReturnFailureCount = Volatile.Read(ref _returnFailures),
            HistoryOverflowed = Volatile.Read(ref _historyOverflowed),
            ControlFieldBytes = ControlFieldBytes
        };
    }

    internal long MoveReservation(long version)
    {
        Claim(version, Moving, "Move");
        try
        {
            long next = checked(version + 1);
            Volatile.Write(ref _authorityVersion, next);
            NativeMemoryBudget budget = Budget;
            if (budget.TraceEnabled)
                budget.RecordOwnershipTransition(NativeMemoryTraceKind.ReservationMoved, _ownerId, _ownerId, RequiredBytes,
                    BackingOrdinal);
            Volatile.Write(ref _state, Reserved);
            return next;
        }
        catch (OverflowException moveFailure)
        {
            _outcome = NativeMemoryReservationOutcome.AuthorityExhausted;
            CleanupConsumed(moveFailure);
            throw;
        }
    }

    internal void PrepareBacking(long version, CancellationToken cancellationToken)
    {
        Claim(version, Preparing, "PrepareBacking");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrepareBackingCore();
            cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
            Volatile.Write(ref _state, Reserved);
            GC.KeepAlive(this);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "The public permission delegates deterministic cleanup to its one finalizable acquisition-time control.")]
    internal void DisposeReservation(long version)
    {
        Claim(version, Disposing, "Dispose");
        NativeMemoryReservationOutcome previous = _outcome;
        _outcome = NativeMemoryReservationOutcome.Cancelled;
        try
        {
            ReturnStorage("NativeMemoryReservation.Dispose");
            Volatile.Write(ref _state, Disposed);
            GC.SuppressFinalize(this);
        }
        catch
        {
            if (StorageReturned)
            {
                Volatile.Write(ref _state, Disposed);
                GC.SuppressFinalize(this);
            }
            else
            {
                _outcome = previous;
                Volatile.Write(ref _state, Reserved);
            }
            throw;
        }
    }

    private protected virtual void PrepareBackingCore()
    {
        if (_backingPrepared) return;
        NativeBlock acquired = default;
        try
        {
            acquired = NativeBlockAllocator.Allocate(RequiredBytes,
                nameof(NativeMemoryReservation<T>), "NativeMemoryReservation.PrepareBacking", ownerId: _ownerId,
                reuseExact: true);
            NativeBlock committed = Budget.CommitApplicationBacking(acquired, RequiredBytes, _ownerId);
            _block.Set(committed);
            _ = checked((long)committed.ByteLength);
            _backingPrepared = true;
            _outcome = NativeMemoryReservationOutcome.Prepared;
            NativeMemoryTestHooks.CheckManagedPublicationBoundary("NativeMemoryReservation.PrepareBacking", 7, "prepared backing observation after actual acquisition");
        }
        catch (Exception preparationFailure)
        {
            if (!_backingPrepared) NativeBlockAllocator.Free(acquired);
            NativeOwnerHistory.Increment(ref _preparationFailures, ref _historyOverflowed);
            Budget.RecordApplicationBackingFailure(RequiredBytes, _ownerId, preparationFailure is NativeAllocationFailedException,
                BackingOrdinal);
            throw;
        }
    }

    private protected void Claim(long version, int state, string operation)
    {
        if (Interlocked.CompareExchange(ref _state, state, Reserved) != Reserved) ThrowInactiveReservation(operation);
        if (Volatile.Read(ref _authorityVersion) != version)
        {
            Volatile.Write(ref _state, Reserved);
            ThrowInactiveReservation(operation);
        }
    }

    private static void ThrowInactiveReservation(string operation) => throw new InvalidOperationException(
        $"NativeMemoryReservation.{operation} requires the current idle producer permission.");

    private protected void PublishActivation(long version)
    {
        Budget.ActivateApplicationReservation(RequiredBytes, _ownerId);
        Volatile.Write(ref _initialUniqueVersion, version);
        _outcome = NativeMemoryReservationOutcome.Activated;
        Volatile.Write(ref _state, Active);
    }

    private protected void ReconcileActivationFailure(Exception failure, bool producerEntered)
    {
        if (failure is OperationCanceledException) _outcome = NativeMemoryReservationOutcome.Cancelled;
        else if (producerEntered)
        {
            _outcome = NativeMemoryReservationOutcome.InitializationFailed;
            Budget.RecordApplicationInitializationFailure(RequiredBytes, _ownerId);
        }
        else _outcome = NativeMemoryReservationOutcome.PreparationFailed;
        CleanupConsumed(failure);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "A consumed permission disarms emergency finalization only after its resource really returned.")]
    private void CleanupConsumed(Exception originalFailure)
    {
        Volatile.Write(ref _state, Retiring);
        try
        {
            ReturnStorage("NativeMemoryReservation.ConsumedReturn");
            Volatile.Write(ref _state, Disposed);
            GC.SuppressFinalize(this);
        }
        catch (Exception cleanupFailure)
        {
            if (StorageReturned)
            {
                Volatile.Write(ref _state, Disposed);
                GC.SuppressFinalize(this);
            }
            throw new AggregateException("Consumed reservation failure and resource return both failed.", originalFailure, cleanupFailure);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "Successful terminal retry disarms the acquisition-time emergency finalizer.")]
    internal bool TryCompletePayloadReturn()
    {
        if (Volatile.Read(ref _payloadReturned) != 0) return true;
        if (ActiveBorrows != 0
            || Interlocked.CompareExchange(ref _state, Disposing, Retiring) != Retiring) return false;
        try
        {
            ReturnStorage("NativeLayoutOwner.RetryReturn");
            Volatile.Write(ref _state, Disposed);
            GC.SuppressFinalize(this);
            return true;
        }
        catch
        {
            bool returned = Volatile.Read(ref _payloadReturned) != 0;
            Volatile.Write(ref _state, returned ? Disposed : Retiring);
            if (returned) GC.SuppressFinalize(this);
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1065", Justification = "Disposal must reject active bounded use before freeing native memory.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "The public unique capability delegates terminal release to its acquisition-time finalizable control.")]
    internal void Dispose(long authorityVersion)
    {
        int observed = Interlocked.CompareExchange(ref _state, Disposing, Active);
        if (observed != Active) ThrowInactiveOwner(nameof(Dispose), observed);
        if (Volatile.Read(ref _authorityVersion) != authorityVersion)
        {
            Volatile.Write(ref _state, Active);
            ThrowInactiveOwner(nameof(Dispose), Moved);
        }

        if (BorrowsRemainActive())
        {
            Volatile.Write(ref _state, Active);
            throw new InvalidOperationException("NativeLayoutOwner.Dispose cannot run during an active callback.");
        }

        try
        {
            ReturnStorage("NativeLayoutOwner.Dispose");
            Volatile.Write(ref _state, Disposed);
            GC.SuppressFinalize(this);
        }
        catch
        {
            if (Volatile.Read(ref _payloadReturned) != 0)
            {
                Volatile.Write(ref _state, Disposed);
                GC.SuppressFinalize(this);
            }
            else
            {
                NativeOperationAdmission.Open(ref _operationAdmission);
                Volatile.Write(ref _state, Active);
            }
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "Failed consumed moves release storage and disarm the acquisition-time finalizer.")]
    internal long Move(long authorityVersion)
    {
        NativeMemoryBudget? budget = _block.Budget;
        int observed = Interlocked.CompareExchange(ref _state, Moving, Active);
        if (observed != Active) ThrowInactiveOwner(nameof(Move), observed);
        if (Volatile.Read(ref _authorityVersion) != authorityVersion)
        {
            Volatile.Write(ref _state, Active);
            ThrowInactiveOwner(nameof(Move), Moved);
        }

        bool admissionClosed = false;
        if ((Volatile.Read(ref _operationAdmission) | Volatile.Read(ref _loneBorrow)) != 0)
        {
            admissionClosed = true;
            if (NativeOperationAdmission.Close(ref _operationAdmission) + Volatile.Read(ref _loneBorrow) != 0
                && BorrowsRemainActive())
            {
                try
                {
                    NativeMemoryTestHooks.NotifyBeforeOperationEntry("NativeLayoutOwner.Retire");
                }
                finally
                {
                    Interlocked.Exchange(ref _state, Retiring);
                    TraceOwnership(budget, NativeMemoryTraceKind.Retired);
                    CompleteRetirement();
                }
                throw new InvalidOperationException(
                    "NativeLayoutOwner.Move found an active callback. The source will return after that callback ends.");
            }
        }

        try
        {
            long nextVersion = checked(authorityVersion + 1);
            Volatile.Write(ref _authorityVersion, nextVersion);
            if (admissionClosed)
            {
                NativeOperationAdmission.Open(ref _operationAdmission);
            }

            TraceOwnership(budget, NativeMemoryTraceKind.Moved);
            Volatile.Write(ref _state, Active);
            return nextVersion;
        }
        catch
        {
            if (ReturnStorageFromFinalizer())
            {
                Volatile.Write(ref _state, Disposed);
                GC.SuppressFinalize(this);
            }
            else Volatile.Write(ref _state, Retiring);
            throw;
        }
    }

    private int ActiveBorrows =>
        NativeOperationAdmission.Count(ref _operationAdmission) + Volatile.Read(ref _loneBorrow);

    private bool BorrowsRemainActive()
    {
        if (ActiveBorrows == 0) return false;
        return WaitForRefusedBorrows();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WaitForRefusedBorrows()
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            Thread.SpinWait(8);
            if (ActiveBorrows == 0) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected bool EnterTransferOperation(long authorityVersion, string operation)
    {
        EnsureActiveOwner(authorityVersion, operation);
        if (Interlocked.CompareExchange(ref _loneBorrow, 1, 0) == 0)
        {
            if (Volatile.Read(ref _state) == Active && Volatile.Read(ref _authorityVersion) == authorityVersion)
                return true;
            LeaveRefusedLoneBorrow(operation);
        }

        EnterSharedTransferOperation(authorityVersion, operation);
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LeaveRefusedLoneBorrow(string operation)
    {
        Interlocked.Exchange(ref _loneBorrow, 0);
        int state = Volatile.Read(ref _state);
        if (state == Retiring) CompleteRetirement();
        ThrowInactiveOwner(operation, state == Active ? Moved : state);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterSharedTransferOperation(long authorityVersion, string operation)
    {
        int enteredCount = Interlocked.Increment(ref _operationAdmission);
        if (enteredCount <= 0) RefuseSharedEntry(enteredCount, operation);

        int state = Volatile.Read(ref _state);
        if (state == Active && Volatile.Read(ref _authorityVersion) == authorityVersion) return;

        ExitSharedTransferOperation();
        ThrowInactiveOwner(operation, state == Active ? Moved : state);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RefuseSharedEntry(int entered, string operation)
    {
        Interlocked.Decrement(ref _operationAdmission);
        if (entered == int.MinValue)
            throw new InvalidOperationException("The native operation count reached its limit.");

        int state = Volatile.Read(ref _state);
        if (state == Retiring) CompleteRetirement();
        ThrowInactiveOwner(operation, state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void ExitTransferOperation(bool lone)
    {
        if (lone)
        {
            Volatile.Write(ref _loneBorrow, 0);
            if (Volatile.Read(ref _state) == Retiring) CompleteRetirement();
            return;
        }

        ExitSharedTransferOperation();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExitSharedTransferOperation()
    {
        int remaining = NativeOperationAdmission.Exit(ref _operationAdmission);
        if (remaining == 0 && Volatile.Read(ref _state) == Retiring) CompleteRetirement();
    }

    private void CompleteRetirement()
    {
        if (NativeOperationAdmission.Count(ref _operationAdmission) != 0) return;
        if (Volatile.Read(ref _loneBorrow) != 0)
        {
            Interlocked.MemoryBarrierProcessWide();
            if (Volatile.Read(ref _loneBorrow) != 0) return;
        }

        if (Interlocked.CompareExchange(ref _state, Disposing, Retiring) == Retiring)
        {
            if (ReturnStorageFromFinalizer()) Volatile.Write(ref _state, Disposed);
            else Volatile.Write(ref _state, Retiring);
        }
    }

    private void EnsureActiveOwner(long authorityVersion, string operation)
    {
        int state = Volatile.Read(ref _state);
        if (state != Active) ThrowInactiveOwner(operation, state);
        if (Volatile.Read(ref _authorityVersion) != authorityVersion) ThrowInactiveOwner(operation, Moved);
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowInactiveOwner(string operation, int state) =>
        throw CreateInactiveOwnerException(operation, state);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception CreateInactiveOwnerException(string operation, int state)
    {
        if (state is Disposed or Finalized)
            return new ObjectDisposedException(nameof(NativeLayoutOwner), $"{operation} cannot run after disposal.");
        if (state is Moving or Moved or Retiring)
            return new InvalidOperationException($"{operation} cannot run because ownership moved or is moving.");
        return new InvalidOperationException($"{operation} cannot run without active ownership.");
    }

    private void ReturnStorage(string operation)
    {
        if (StorageReturned) return;
        if (_initialUniqueVersion != 0)
        {
            NativeMemoryBudget? uniqueBudget = _block.Budget;
            long ordinal = uniqueBudget is { TraceEnabled: true } ? BackingOrdinal : 0;
            try
            {
                NativeMemoryTestHooks.CheckManagedPublicationBoundary(operation, 4, "unique payload authority return");
                NativeBlockAllocator.FreeOrKeep(_block.Value);
            }
            catch
            {
                NativeOwnerHistory.Increment(ref _returnFailures, ref _historyOverflowed);
                throw;
            }

            _block.Detach();
            Volatile.Write(ref _payloadReturned, 1);
            NativeMemoryTestHooks.CheckManagedPublicationBoundary(operation, 5, "unique return trace emission after successful cleanup");
            TraceOwnership(uniqueBudget, NativeMemoryTraceKind.UniqueReturned, ordinal);
            return;
        }

        NativeMemoryBudget budget = Budget;
        if (Volatile.Read(ref _state) == Finalized && _outcome is NativeMemoryReservationOutcome.Pending or NativeMemoryReservationOutcome.Prepared)
            _outcome = NativeMemoryReservationOutcome.Abandoned;
        try
        {
            NativeMemoryTestHooks.CheckManagedPublicationBoundary(operation, 4, "reservation resource return");
            budget.ReturnApplicationReservation(OwnedBlock, RequiredBytes, _backingPrepared, _outcome, _ownerId);
        }
        catch
        {
            NativeOwnerHistory.Increment(ref _returnFailures, ref _historyOverflowed);
            budget.RecordApplicationReturnFailure(RequiredBytes, _ownerId, BackingOrdinal);
            throw;
        }

        _block.Detach();
        Volatile.Write(ref _payloadReturned, 1);
        NativeMemoryTestHooks.CheckManagedPublicationBoundary(operation, 5, "reservation return observation after actual cleanup");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TraceOwnership(NativeMemoryBudget? budget, NativeMemoryTraceKind kind, long? ordinal = null)
    {
        if (budget is not { TraceEnabled: true }) return;
        budget.RecordOwnershipTransition(kind, _ownerId, _block.OwnerId,
            _block.ByteLength, ordinal ?? BackingOrdinal);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "This boundary captures any failure to preserve cleanup and report the original error.")]
    private bool ReturnStorageFromFinalizer()
    {
        try
        {
            ReturnStorage("NativeMemoryReservation.Finalize");
            return true;
        }
        catch
        {
            return Volatile.Read(ref _payloadReturned) != 0;
        }
    }

    private void FinalizeLease()
    {
        int observed = Volatile.Read(ref _state);
        if (observed is not (Reserved or Active or Retiring)
            || Interlocked.CompareExchange(ref _state, Finalized, observed) != observed)
        {
            return;
        }

        if (NativeOperationAdmission.Close(ref _operationAdmission) + Volatile.Read(ref _loneBorrow) != 0
            || !ReturnStorageFromFinalizer())
        {
            Volatile.Write(ref _state, Retiring);
            GC.ReRegisterForFinalize(this);
        }
        else
        {
            Volatile.Write(ref _state, Disposed);
        }
    }

    /// <summary>Returns storage when a permission or layout owner is abandoned.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An emergency finalizer must never let cleanup exceptions terminate the process.")]
    ~NativeMemoryReservationControl()
    {
        try
        {
            FinalizeLease();
        }
        catch
        {
        }
    }
}
