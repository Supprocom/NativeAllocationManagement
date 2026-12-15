namespace Supprocom.NativeAllocationManagement;

internal sealed class NativeLayoutControl : NativeMemoryReservationControl<byte>
{
    private readonly NativeLayout _layout;
    private int _payloadOffset;
    private bool _layoutPrepared;
    private bool _initializationCompleted;

    internal NativeLayoutControl(NativeMemoryBudget budget, long ownerId, NativeLayout layout)
        : base(budget, ownerId, layout.BackingBytes) => _layout = layout;

    internal override long ControlFieldBytes =>
        base.ControlFieldBytes + IntPtr.Size + sizeof(int) + 2L * sizeof(bool);

    internal NativeLayoutStatistics CaptureLayout(long version)
    {
        bool published = HasActivated && !StorageReturned;
        return new()
        {
            LayoutId = _layout.Id,
            Reservation = CaptureReservation(version),
            RegionCount = _layout.RegionCount,
            InitializedRegionCount = published ? _layout.RegionCount : 0,
            LogicalInitializedBytes = published ? _layout.LogicalBytes : 0,
            LayoutExtentBytes = _layout.ExtentBytes,
            InterRegionPaddingBytes = _layout.ExtentBytes - _layout.LogicalBytes,
            AlignmentSlackBytes = _layout.BackingBytes - _layout.ExtentBytes,
            PayloadOffsetBytes = _payloadOffset,
            PayloadAlignment = _layout.Alignment,
            LayoutIsPrepared = _layoutPrepared,
            InitializationCompleted = _initializationCompleted,
            DescriptorFieldBytes = _layout.MetadataFieldBytes,
            CopiedBytes = 0,
            DetachedOwnerCount = 0,
            HistoryOverflowed = ReservationHistoryOverflowed
        };
    }

    private protected override void PrepareBackingCore()
    {
        base.PrepareBackingCore();
        if (_layoutPrepared) return;
        nuint mask = (nuint)(_layout.Alignment - 1);
        _payloadOffset = OwnedBlock.Pointer == IntPtr.Zero ? 0 : (int)(unchecked(0 - (nuint)OwnedBlock.Pointer) & mask);
        _layoutPrepared = true;
        NativeMemoryBudget budget = OwnedBlock.Budget!;
        if (budget.TraceEnabled)
            budget.RecordOwnershipTransition(NativeMemoryTraceKind.LayoutPrepared, Id, _layout.Id, (nuint)_layout.ExtentBytes,
                BackingOrdinal);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Every consumed layout activation failure must reconcile its charged resource before preserving the original exception.")]
    internal long ActivateLayout<TState>(long version, TState state, NativeLayoutInitializer<TState> initializer,
        CancellationToken cancellationToken) where TState : allows ref struct
    {
        Claim(version, Preparing, "NativeLayout.Activate");
        bool producerEntered = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrepareBackingCore();
            cancellationToken.ThrowIfCancellationRequested();
            producerEntered = true;
            Initialize(state, initializer);
            cancellationToken.ThrowIfCancellationRequested();
            PublishActivation(version);
            return version;
        }
        catch (Exception failure)
        {
            ReconcileActivationFailure(failure, producerEntered);
            throw;
        }
        finally { GC.KeepAlive(this); }
    }

    private unsafe void Initialize<TState>(scoped TState state,
        NativeLayoutInitializer<TState> initializer) where TState : allows ref struct
    {
        Span<int> initialized = stackalloc int[_layout.RegionCount];
        initialized.Clear();
        Span<byte> backing = new((void*)OwnedBlock.Pointer, DeclaredLength);
        Span<byte> payload = backing.Slice(_payloadOffset, _layout.ExtentBytes);
        initializer(new NativeLayoutWriter(_layout, payload, initialized), state);
        for (int index = 0; index < initialized.Length; index++)
        {
            if (initialized[index] != _layout.Region(index).Length)
                throw new InvalidOperationException($"Layout region {index} initialized {initialized[index]} of {_layout.Region(index).Length} required elements.");
        }
        ClearPadding(backing);
        _initializationCompleted = true;
        NativeMemoryBudget budget = OwnedBlock.Budget!;
        if (budget.TraceEnabled)
            budget.RecordOwnershipTransition(NativeMemoryTraceKind.LayoutInitialized, Id, _layout.Id, (nuint)_layout.LogicalBytes,
                BackingOrdinal);
    }

    private void ClearPadding(scoped Span<byte> backing)
    {
        if (_payloadOffset == 0 && _layout.LogicalBytes == _layout.ExtentBytes)
        {
            ClearRange(backing[_layout.ExtentBytes..]);
            return;
        }

        int previousEnd = 0;
        for (int index = 0; index < _layout.RegionCount; index++)
        {
            NativeLayoutRegion region = _layout.Region(index);
            int start = _payloadOffset + region.Offset;
            ClearRange(backing.Slice(previousEnd, start - previousEnd));
            previousEnd = start + region.Bytes;
        }
        ClearRange(backing[previousEnd..]);
    }

    private static void ClearRange(scoped Span<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        bytes.Clear();
        NativeMemoryAccounting.RecordStorageClear((nuint)bytes.Length, writtenBytes: 0);
    }

    internal unsafe TResult ReadLayout<TState, TResult>(long version, TState state, NativeLayoutFunc<TState, TResult> action)
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(action);
        bool lone = EnterTransferOperation(version, "NativeLayoutOwner.Read");
        try { return action(new(_layout, new Span<byte>((byte*)OwnedBlock.Pointer + _payloadOffset, _layout.ExtentBytes)), state); }
        finally { ExitTransferOperation(lone); GC.KeepAlive(this); }
    }

    internal unsafe void AccessLayout<TState>(long version, TState state, NativeLayoutAction<TState> action)
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(action);
        bool lone = EnterTransferOperation(version, "NativeLayoutOwner.Access");
        try { action(new(_layout, new Span<byte>((byte*)OwnedBlock.Pointer + _payloadOffset, _layout.ExtentBytes)), state); }
        finally { ExitTransferOperation(lone); GC.KeepAlive(this); }
    }
}
