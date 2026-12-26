using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

// The builder's only finalizable object. It guards the growing block while the
// builder writes, and Complete publishes it as the transfer control instead of
// acquiring a second finalizable control.
//
// Unbudgeted controls are reused at any size: returning one (transfer Dispose,
// or builder Dispose before Complete) parks it on a small per-thread stack,
// with its block up to ParkLimitBytes (a larger block goes to
// NativeLargeBlocks), and the next unbudgeted builder or transfer of the same
// element type on that thread takes both. A full stack overflows into a few
// locked shared partitions, from which threads with an empty stack take, so
// values created on one thread and returned on another are reused too.
// Diagnostics count a parked block as returned and a reused one as a new
// allocation, the way malloc's own free lists are invisible to its callers.
internal sealed class NativeBuilderControl<T> : NativeTransferControl<T>
    where T : unmanaged
{
    private const int Building = 11;
    // A transfer's spare block up to this size parks with its control; a
    // larger one goes to NativeLargeBlocks and its control parks empty.

    // UGG override: UGG7001
    // Why: A parked control keeps a spare block only up to this size; this also caps one thread's parked bytes per element type.
    private const nuint ParkLimitBytes = 1024 * 1024;
    // UGG override: UGG7001
    // Why: A spare block up to this size is reused even by a much smaller builder, since keeping it costs little.
    private const nuint SmallReuseBytes = 1024;

    private static readonly int s_parkedSlot = NativeThreadState.AllocateTypedSlot();

    private static readonly SharedPartition[] s_shared = SharedPartition.CreateAll();

    // The depot and the shared partitions keep returned blocks for any thread,
    // bounded per element type. Each full collection frees those no thread
    // reused since the previous one, as NativeLargeBlocks does, and all of them
    // under high memory load: kept storage is released in the end. A block is
    // stamped with the count of full collections when it parks there.
    private static int s_collections;
    private static int s_trimmerStarted;

    private NativeBlockSlot _spare;
    private long _lifetimeFirstVersion = 1;
    private bool _parked;
    private NativeThreadState? _homeThread;
    private long _homeBlock;

    private NativeBuilderControl(NativeBlock block)
        : base(block, length: 0, capacity: 0, published: false) =>
        PublishControlState(Building);

    // The acquired block is installed in the returned control: read it back
    // through Block or Pointer instead of copying it out through a parameter.
    internal static NativeBuilderControl<T> Acquire(
        NativeThreadState thread,
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId)
    {
        if (budget is null
            && !NativeMemoryTestHooks.FaultInjectionPending
            && (thread.GetTyped<ParkedControls>(s_parkedSlot) is { Count: > 0 } stack
                ? stack.TakeCurrent(thread, byteLength)
                : TakeFromOtherThreads(thread, byteLength)) is NativeBuilderControl<T> parked)
        {
            parked.BeginLifetime(parked.TakeSpare(byteLength, ownerId), ownerId);
            parked.SetHomeThread(thread);
            return parked;
        }

        return AcquireNew(thread, byteLength, budget, ownerId);
    }

    // An empty stack takes a whole magazine of another thread's returns, then
    // the single-control overflow.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T>? TakeFromOtherThreads(NativeThreadState thread, nuint byteLength)
    {
        if (Depot.HasFull && !DepotDisabledForTest)
        {
            ParkedControls stack = thread.GetTyped<ParkedControls>(s_parkedSlot) ?? CreateParkedControls(thread);
            if (stack.Count == 0 && Depot.TryRefill(thread, stack))
            {
                return stack.TakeCurrent(thread, byteLength);
            }
        }

        return SharedPartition.TryTake(s_shared, byteLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T> AcquireNew(
        NativeThreadState thread,
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId)
    {
        NativeBlock block = budget is null
            ? NativeBlockAllocator.AllocateReusable(
                byteLength,
                nameof(NativeBuilder<T>),
                "NativeBuilder.Constructor",
                ownerId)
            : NativeBlockAllocator.Allocate(
                byteLength,
                nameof(NativeBuilder<T>),
                "NativeBuilder.Constructor",
                budget,
                ownerId: ownerId);
        try
        {
            NativeBuilderControl<T> control = new(block);
            if (budget is null)
            {
                control.SetHomeThread(thread);
            }

            return control;
        }
        catch
        {
            NativeBlockAllocator.Free(block);
            throw;
        }
    }

    // A direct transfer runs no user code before publication: the copy or fill
    // cannot fail, so the acquired control publishes without a builder.
    internal static unsafe NativeTransfer<T> CreateTransfer(scoped ReadOnlySpan<T> values)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            (nuint)values.Length * (nuint)Unsafe.SizeOf<T>(),
            budget: null,
            NativeOwnerIdentity.Next(thread));
        // UGG override: UGG4002
        // Why: The block is a raw address; a typed span over it receives the copied values.
        Span<T> destination = new((void*)control.Pointer, values.Length);
        values.CopyTo(destination);
        NativeMemoryAccounting.RecordCopiedRange(values, destination);
        return control.PublishInstalled(values.Length);
    }

    internal static unsafe NativeTransfer<T> CreateTransfer(int length, T value)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            checked((nuint)length * (nuint)Unsafe.SizeOf<T>()),
            budget: null,
            NativeOwnerIdentity.Next(thread));
        // UGG override: UGG4002
        // Why: The block is a raw address; a typed span over it lets every element be filled with the value.
        new Span<T>((void*)control.Pointer, length).Fill(value);
        return control.PublishInstalled(length);
    }

    internal static NativeTransfer<T> CreateUninitializedTransfer(int length)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            checked((nuint)length * (nuint)Unsafe.SizeOf<T>()),
            budget: null,
            NativeOwnerIdentity.Next(thread));
        return control.PublishInstalled(length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativeThreadState PrepareThread()
    {
        NativeMemoryAccounting.PrepareThread();
        return NativeThreadState.Current;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetHomeThread(NativeThreadState thread)
    {
        _homeThread = thread;
        _homeBlock = (long)NativeOwnerThread.CurrentBlock();
    }

    internal NativeBlock Block => OwnedBlock;

    internal IntPtr Pointer => OwnedPointer;

    // Publishes the block Acquire installed, filled by the caller.
    internal NativeTransfer<T> PublishInstalled(int length)
    {
        PublishShape(length, (int)Math.Min(int.MaxValue, OwnedByteLength / (nuint)Unsafe.SizeOf<T>()));
        PublishControlState(Active);
        return NativeTransfer<T>.CreateAdmitted(this, CurrentAuthorityVersion);
    }

    internal void InstallBlock(NativeBlock block) => InstallOwnedBlock(block);

    internal NativeTransfer<T> Publish(NativeBlock block, int length, int capacity)
    {
        InstallOwnedBlock(block);
        PublishShape(length, capacity);
        PublishControlState(Active);
        return NativeTransfer<T>.CreateAdmitted(this, CurrentAuthorityVersion);
    }

    // The builder ends before Complete: park its block, or free it exactly once.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "Builder disposal returns the unpublished block; a freed block disarms the emergency finalizer.")]
    internal void ReturnUnpublished(NativeBlock block)
    {
        InstallOwnedBlock(block);
        // UGG override: UGG3105
        // Why: A successful park has already dealt with the block, keeping it or handing it on, so nothing is left to free.
        if (TryPark())
        {
            return;
        }

        try
        {
            NativeBlockAllocator.FreeOrKeep(block);
        }
        finally
        {
            CompleteStorageReturn();
            PublishControlState(Disposed);
            GC.SuppressFinalize(this);
        }
    }

    internal override NativeTransferStatistics CaptureSnapshot(long bindingVersion)
    {
        long first = Volatile.Read(ref _lifetimeFirstVersion);
        long derivedFieldBytes = IntPtr.Size + 2L * sizeof(long) + Unsafe.SizeOf<NativeBlockSlot>() + sizeof(bool);
        if (bindingVersion < first)
        {
            // A value from an earlier lifetime of this reused control: that
            // lifetime ended by returning its storage.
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

    private static bool CanPark(NativeBlock block) =>
        block.Budget is null
        && !NativeMemoryTestHooks.FaultInjectionPending;

    // A shared payload returns by parking, as a disposed transfer does. Its
    // sharing control records the return first and stays with its bindings.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "A control that cannot park disarms its acquisition-time finalizer after its storage returned.")]
    private protected override bool TryParkSharedPayload()
    {
        if (!CanPark(OwnedBlock))
        {
            return false;
        }

        Control.RecordPayloadReturn(mayPark: true);
        EndSharing();
        if (!TryPark())
        {
            ReturnStorage("NativeTransfer.Dispose");
            PublishControlState(Disposed);
            GC.SuppressFinalize(this);
        }

        return true;
    }

    internal bool TryPark()
    {
        NativeBlock block = OwnedBlock;
        if (!CanPark(block) || IsSharing)
        {
            return false;
        }

        if (_homeThread is { } home && (long)NativeOwnerThread.CurrentBlock() == _homeBlock)
        {
            home.ParkBusy = 1;
            if (Volatile.Read(ref home.Ended) == 0)
            {
                if (TryParkFastOnHome(home, block))
                {
                    return true;
                }
            }
            else
            {
                Volatile.Write(ref home.ParkBusy, 0);
            }
        }

        return TryParkOnThread(NativeThreadState.Current, block);
    }

    private bool TryParkFastOnHome(NativeThreadState home, NativeBlock block)
    {
        ParkedControls? stack = home.GetTyped<ParkedControls>(s_parkedSlot);
        bool keepsBlock = block.ByteLength <= ParkLimitBytes;
        NativeBlock parked = keepsBlock ? block : default;
        if (stack is not null && stack.HasFastRoom(home, parked.ByteLength))
        {
            if (NativeMemoryAccounting.FillReturnedMemory && keepsBlock)
            {
                unsafe
                {
                    NativeMemoryAccounting.FillReturnedRange((void*)block.Pointer, block.ByteLength);
                }
            }

            BecomeParked(parked);
            stack.Push(this, parked.ByteLength);
            Volatile.Write(ref home.ParkBusy, 0);
            if (!keepsBlock)
            {
                NativeBlockAllocator.FreeOrKeep(block);
            }

            return true;
        }

        Volatile.Write(ref home.ParkBusy, 0);
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryParkOnThread(NativeThreadState thread, NativeBlock block)
    {
        ParkedControls stack = thread.GetTyped<ParkedControls>(s_parkedSlot) ?? CreateParkedControls(thread);
        // A block over ParkLimitBytes goes to NativeLargeBlocks and the control parks without it.
        bool keepsBlock = block.ByteLength <= ParkLimitBytes;
        NativeBlock parked = keepsBlock ? block : default;
        if (NativeMemoryAccounting.FillReturnedMemory && keepsBlock)
        {
            unsafe
            {
                NativeMemoryAccounting.FillReturnedRange((void*)block.Pointer, block.ByteLength);
            }
        }

        if (stack.HasRoom(thread, parked.ByteLength)
            || (!DepotDisabledForTest && Depot.TrySpill(stack) && stack.HasRoom(thread, parked.ByteLength)))
        {
            BecomeParked(parked);
            stack.Push(this, parked.ByteLength);
        }
        else if (SharedPartition.TryPark(s_shared, this, parked))
        {
            AfterSharedHandOffForTest?.Invoke();
        }
        else
        {
            _homeThread = null;
            _homeBlock = 0;
            return false;
        }

        if (!keepsBlock)
        {
            NativeBlockAllocator.FreeOrKeep(block);
        }

        return true;
    }

    // Runs after a control became visible to other threads and before the
    // returning call completes, so a test can reuse it inside that window.
    internal static Action? AfterSharedHandOffForTest { get; set; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartTrimmer()
    {
        if (Interlocked.Exchange(ref s_trimmerStarted, 1) == 0)
        {
            _ = new Trimmer();
        }
    }

    // Removes under each lock and frees outside it, as NativeLargeBlocks does:
    // recording a free can register the calling thread.
    internal static void TrimShared(bool highLoad)
    {
        int previous = Interlocked.Increment(ref s_collections) - 1;
        Depot.Trim(previous, highLoad);
        foreach (SharedPartition partition in s_shared)
        {
            partition.Trim(previous, highLoad);
        }
    }

    private sealed class Trimmer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A trim failure must not terminate the process; the next collection retries.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "The finalizer is the full-collection callback that trims the shared depots.")]
        ~Trimmer()
        {
            // UGG override: UGG3106
            // Why: A failed trim must not end the process from this finalizer; the trimmer registers again and retries later.
            try
            {
                GCMemoryInfo memory = GC.GetGCMemoryInfo();
                // UGG override: UGG7001
                // Why: From nine tenths of the runtime's high memory load threshold, a trim drops all shared kept blocks, not only unused ones.
                TrimShared(highLoad: memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * 9 / 10);
            }
            catch
            {
            }

            GC.ReRegisterForFinalize(this);
        }
    }

    // Lets a test thread exercise the single-control overflow and per-thread
    // ceiling without the magazine depot.
    [ThreadStatic]
    internal static bool DepotDisabledForTest;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ParkedControls CreateParkedControls(NativeThreadState thread)
    {
        ParkedControls stack = new(thread);
        thread.SetTyped(s_parkedSlot, stack);
        return stack;
    }

    // Everything the returning thread writes happens here, before the control
    // becomes visible in a reuse slot; it keeps its finalizer registration.
    // The parked block stays counted as outstanding, as all storage NAM keeps
    // for reuse does: parking and reusing it record nothing, and a free is
    // recorded when it is freed.
    private void BecomeParked(NativeBlock block)
    {
        _spare.Set(block);
        _homeThread = null;
        _homeBlock = 0;
        CompleteStorageReturn();
        _parked = true;
        PublishControlState(Disposed);
    }

    // A stack from an older reuse epoch frees its blocks; the controls are
    // dropped and their finalizers then find nothing left to free.
    private void DiscardSpare()
    {
        NativeBlockAllocator.Free(_spare.Value);
        _spare.Clear();
    }

    internal bool HasSpareForTest => _spare.Pointer != IntPtr.Zero;

    // A thread's parked blocks of the current measurement epoch: still
    // counted as outstanding in it. Read without synchronization, for a
    // quiescent test.
    internal static (int Count, long Bytes) ParkedInCurrentEpochForTest(NativeThreadState thread) =>
        thread.GetTyped<ParkedControls>(s_parkedSlot)?.CurrentEpochForTest() ?? (0, 0);

    // Every block of T kept for reuse in the current measurement epoch:
    // parked on any registered thread, live or ended, in the depot or in a
    // shared partition, and every block in the large-block cache. It stays
    // counted as outstanding, and no free is recorded for it until NAM frees
    // it. The threads' stacks are read without synchronization: call this
    // once the threads that park are quiescent.
    internal static (int Count, long Bytes) KeptInCurrentEpochForTest()
    {
        (int count, long bytes) = Depot.CurrentEpochForTest();
        foreach (SharedPartition partition in s_shared)
        {
            (int partitionCount, long partitionBytes) = partition.CurrentEpochForTest();
            count += partitionCount;
            bytes += partitionBytes;
        }

        foreach (ref NativeThreadState state in CollectionsMarshal.AsSpan(NativeEndedThreads.StatesForTest()))
        {
            (int parked, long parkedBytes) = ParkedInCurrentEpochForTest(state);
            count += parked;
            bytes += parkedBytes;
        }

        (int cached, long cachedBytes) = NativeLargeBlocks.KeptInCurrentEpochForTest;
        return (count + cached, bytes + cachedBytes);
    }

    private static (int Count, long Bytes) CountCurrentEpoch(ReadOnlySpan<NativeBuilderControl<T>?> controls)
    {
        long epoch = NativeMemoryAccounting.CurrentMetricsEpoch;
        int count = 0;
        long bytes = 0;
        foreach (ref readonly NativeBuilderControl<T>? control in controls)
        {
            // UGG override: UGG4003
            // Why: Callers pass only the occupied slots, so every entry holds a control.
            if (control!._spare.Pointer != IntPtr.Zero && control._spare.MetricsEpoch == epoch)
            {
                count++;
                bytes += (long)control._spare.ByteLength;
            }
        }

        return (count, bytes);
    }

    // Kept in NativeLargeBlocks if large, still counted, or freed.
    private void ReleaseSpareOfEndedThread()
    {
        if (_spare.Pointer != IntPtr.Zero)
        {
            NativeBlockAllocator.FreeOrKeep(_spare.Value);
        }

        _spare.Clear();
    }

    // Reuse only a block that fits without pinning far more than requested. A
    // control parked without a block takes any request over ParkLimitBytes.
    private static bool Fits(nuint spareBytes, nuint byteLength) =>
        spareBytes >= byteLength
        && spareBytes <= Math.Max(byteLength * 4, SmallReuseBytes)
        || spareBytes == 0 && byteLength > ParkLimitBytes;

    // A parked spare is still counted, so reusing it records nothing. One from
    // an earlier measurement epoch would hide its next owner from the current
    // epoch, so it goes like one that does not fit: kept if large, or freed.
    private NativeBlock TakeSpare(nuint byteLength, long ownerId)
    {
        NativeBlock spare = _spare.Value;
        _spare.Clear();
        if (spare.Pointer != IntPtr.Zero)
        {
            if (Fits(spare.ByteLength, byteLength)
                && spare.MetricsEpoch == NativeMemoryAccounting.CurrentMetricsEpoch)
            {
                return new NativeBlock(spare.Pointer, spare.ByteLength, spare.MetricsEpoch, Budget: null, ownerId);
            }

            NativeBlockAllocator.FreeOrKeep(spare);
        }

        return NativeBlockAllocator.AllocateReusable(
            byteLength,
            nameof(NativeBuilder<T>),
            "NativeBuilder.Constructor",
            ownerId);
    }

    private void BeginLifetime(NativeBlock block, long ownerId)
    {
        long first = NextVersion(CurrentAuthorityVersion);
        BeginReusedLifetime(block, ownerId, first);
        Volatile.Write(ref _lifetimeFirstVersion, first);
        _parked = false;
        PublishControlState(Building);
    }

    // Full thread stacks travel between threads whole: a thread whose stack is
    // full hands all of it to the depot as one magazine, and a thread whose
    // stack is empty takes one back, so a producer-consumer pipeline pays one
    // lock per stack of controls instead of one per control. Magazines already
    // hold parked controls, which published Disposed before they became visible.
    // Deep enough for a batch of thousands of transfers outstanding at once:
    // with 32 magazines, transfers past about 264 outstanding acquired a new
    // control and block each (16 ints: 51 ns per transfer with 256
    // outstanding, 255 ns with 1,024, 335 ns with 4,096). The bytes bound
    // still caps the blocks the depot keeps.
    private static class Depot
    {
        // UGG override: UGG7001
        // Why: Room for the controls of many builders that are moved between threads at once; the byte limit bounds the memory kept.
        private const int MagazineLimit = 512;
        // UGG override: UGG7001
        // Why: Moved thread stacks hold at most this many block bytes per element type; a refused stack stays with its thread.
        private const nuint LimitBytes = 512 * 1024;
        private static readonly Lock s_gate = new();
        private static readonly Magazine?[] s_full = new Magazine?[MagazineLimit];
        private static readonly Magazine?[] s_empty = new Magazine?[MagazineLimit];
        private static int s_fullCount;
        private static int s_emptyCount;
        private static nuint s_bytes;
        private static int s_epoch = NativeStorageReuse.SharedEpoch;

        internal static bool HasFull => Volatile.Read(ref s_fullCount) != 0;

        internal static (int Count, long Bytes) CurrentEpochForTest()
        {
            lock (s_gate)
            {
                int count = 0;
                long bytes = 0;
                foreach (ref Magazine? magazine in s_full.AsSpan(0, s_fullCount))
                {
                    // UGG override: UGG4003
                    // Why: Only the occupied slots, those below the full count, are visited, so each holds a magazine.
                    (int magazineCount, long magazineBytes) = CountCurrentEpoch(magazine!.Items.AsSpan(0, magazine.Count));
                    count += magazineCount;
                    bytes += magazineBytes;
                }

                return (count, bytes);
            }
        }

        internal static bool TrySpill(ParkedControls stack)
        {
            if (stack.Count == 0 || Volatile.Read(ref s_fullCount) == MagazineLimit)
            {
                return false;
            }

            lock (s_gate)
            {
                DiscardIfStale();
                if (s_fullCount == MagazineLimit || s_bytes + stack.Bytes > LimitBytes)
                {
                    return false;
                }

                // UGG override: UGG4003
                // Why: Slots below the count hold an object; it is cleared only after the count has moved below it.
                Magazine magazine = s_emptyCount != 0 ? s_empty[--s_emptyCount]! : new Magazine();
                s_empty[s_emptyCount] = null;
                s_bytes += stack.MoveTo(magazine);
                magazine.Stamp = Volatile.Read(ref s_collections);
                s_full[s_fullCount] = magazine;
                Volatile.Write(ref s_fullCount, s_fullCount + 1);
            }

            if (Volatile.Read(ref s_trimmerStarted) == 0)
            {
                StartTrimmer();
            }

            return true;
        }

        // Magazines are taken from the top and spilled onto it, so their
        // stamps never decrease upwards: the trimmed ones are a bottom run.
        internal static void Trim(int previous, bool highLoad)
        {
            Magazine?[] removed;
            int count = 0;
            lock (s_gate)
            {
                DiscardIfStale();
                // UGG override: UGG4003
                // Why: The index is below the full count, and every such slot holds a magazine while the lock is held.
                while (count < s_fullCount && (highLoad || s_full[count]!.Stamp < previous))
                {
                    count++;
                }

                if (count == 0)
                {
                    return;
                }

                removed = s_full[..count];
                Array.Copy(s_full, count, s_full, 0, s_fullCount - count);
                Array.Clear(s_full, s_fullCount - count, count);
                foreach (Magazine? magazine in removed)
                {
                    // UGG override: UGG4003
                    // Why: These entries were copied from the occupied magazine slots, so none of them is null.
                    s_bytes -= magazine!.Bytes;
                }

                Volatile.Write(ref s_fullCount, s_fullCount - count);
            }

            foreach (Magazine? magazine in removed)
            {
                // UGG override: UGG4003
                // Why: These entries were copied from the occupied magazine slots, so none of them is null.
                magazine!.Discard();
            }
        }

        internal static bool TryRefill(NativeThreadState thread, ParkedControls stack)
        {
            lock (s_gate)
            {
                DiscardIfStale();
                if (s_fullCount == 0)
                {
                    return false;
                }

                int last = s_fullCount - 1;
                // UGG override: UGG4003
                // Why: The store has at least one full magazine here, so its last occupied slot is not null.
                Magazine magazine = s_full[last]!;
                s_full[last] = null;
                Volatile.Write(ref s_fullCount, last);
                s_bytes -= magazine.Bytes;
                stack.TakeFrom(thread, magazine);
                if (s_emptyCount != MagazineLimit)
                {
                    s_empty[s_emptyCount++] = magazine;
                }

                return true;
            }
        }

        private static void DiscardIfStale()
        {
            int epoch = NativeStorageReuse.SharedEpoch;
            if (s_epoch == epoch)
            {
                return;
            }

            foreach (ref Magazine? magazine in s_full.AsSpan(0, s_fullCount))
            {
                // UGG override: UGG4003
                // Why: Only the occupied slots, those below the full count, are visited, so each holds a magazine.
                magazine!.Discard();
                magazine = null;
            }

            s_bytes = 0;
            s_epoch = epoch;
            Volatile.Write(ref s_fullCount, 0);
        }
    }

    private sealed class Magazine
    {
        internal readonly NativeBuilderControl<T>?[] Items = new NativeBuilderControl<T>?[ParkedControls.Capacity];
        internal int Count;
        internal nuint Bytes;
        // The count of full collections when it was spilled into the depot.
        internal int Stamp;

        internal void Discard()
        {
            foreach (ref NativeBuilderControl<T>? control in Items.AsSpan(0, Count))
            {
                // UGG override: UGG4003
                // Why: Only the occupied slots, those below the count, are visited, so each holds a control.
                control!.DiscardSpare();
                control = null;
            }

            Count = 0;
            Bytes = 0;
        }
    }

    // Parked controls of one element type on one thread: at most eight, holding
    // at most ParkLimitBytes of spare blocks together.
    private sealed class ParkedControls : INativeThreadStorage
    {
        // UGG override: UGG7001
        // Why: A thread parks at most this many controls per element type, which bounds what one thread holds back from others.
        internal const int Capacity = 8;
        private readonly NativeBuilderControl<T>?[] _items = new NativeBuilderControl<T>?[Capacity];
        private nuint _bytes;
        private int _epoch;

        internal int Count;

        internal nuint Bytes => _bytes;

        // Empties this stack into an empty magazine; returns the bytes moved.
        // Called after HasRoom, which already discarded a stack from an older epoch.
        internal nuint MoveTo(Magazine magazine)
        {
            Array.Copy(_items, magazine.Items, Count);
            Array.Clear(_items, 0, Count);
            magazine.Count = Count;
            magazine.Bytes = _bytes;
            nuint moved = _bytes;
            Count = 0;
            _bytes = 0;
            return moved;
        }

        // Fills this empty stack from a magazine and leaves the magazine empty.
        internal void TakeFrom(NativeThreadState thread, Magazine magazine)
        {
            _epoch = thread.ReuseEpoch;
            Array.Copy(magazine.Items, _items, magazine.Count);
            Array.Clear(magazine.Items, 0, magazine.Count);
            Count = magazine.Count;
            _bytes = magazine.Bytes;
            magazine.Count = 0;
            magazine.Bytes = 0;
        }

        internal ParkedControls(NativeThreadState thread) => _epoch = thread.ReuseEpoch;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HasFastRoom(NativeThreadState thread, nuint bytes) =>
            _epoch == thread.ReuseEpoch
            && (uint)Count < Capacity
            && _bytes + bytes <= ParkLimitBytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool HasRoom(NativeThreadState thread, nuint bytes)
        {
            if (_epoch != thread.ReuseEpoch)
            {
                DiscardAll(thread);
            }

            return (uint)Count < Capacity && _bytes + bytes <= ParkLimitBytes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Push(NativeBuilderControl<T> control, nuint bytes)
        {
            _items[Count++] = control;
            _bytes += bytes;
        }

        // Takes the most recent control when its block fits; otherwise searches
        // the rest. Failing that, a stack with room keeps its controls for the
        // sizes they hold and lets the caller acquire a new one, so a thread
        // that cycles through a few sizes ends with a block for each; a full
        // stack reuses its most recent control with a new block.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NativeBuilderControl<T>? TakeCurrent(NativeThreadState thread, nuint byteLength)
        {
            if (_epoch != thread.ReuseEpoch)
            {
                DiscardAll(thread);
                return null;
            }

            int top = Count - 1;
            // UGG override: UGG4003
            // Why: The stack is not empty when this is called, so its top slot holds a control.
            NativeBuilderControl<T> control = _items[top]!;
            nuint bytes = control._spare.ByteLength;
            if (!Fits(bytes, byteLength))
            {
                return TakeSearched(byteLength);
            }

            _items[top] = null;
            Count = top;
            _bytes -= bytes;
            return control;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NativeBuilderControl<T>? TakeSearched(nuint byteLength)
        {
            int index = -1;
            for (int candidate = Count - 2; candidate >= 0; candidate--)
            {
                // UGG override: UGG4003
                // Why: The search covers only slots below the count, and each of them holds a control.
                if (Fits(_items[candidate]!._spare.ByteLength, byteLength))
                {
                    index = candidate;
                    break;
                }
            }

            if (index < 0)
            {
                if (Count < Capacity)
                {
                    return null;
                }

                index = Count - 1;
            }

            // UGG override: UGG4003
            // Why: The index is below the count, and every slot below the count holds a control.
            NativeBuilderControl<T> control = _items[index]!;
            _items[index] = _items[--Count];
            _items[Count] = null;
            _bytes -= control._spare.ByteLength;
            return control;
        }

        internal (int Count, long Bytes) CurrentEpochForTest() => CountCurrentEpoch(_items.AsSpan(0, Count));

        // Large spares go to NativeLargeBlocks, the rest to native memory; the
        // controls are dropped.
        public void ReleaseStorageOfEndedThread()
        {
            foreach (ref readonly NativeBuilderControl<T>? control in _items.AsSpan(0, Count))
            {
                // UGG override: UGG4003
                // Why: Only the occupied slots, those below the count, are visited, so each holds a control.
                control!.ReleaseSpareOfEndedThread();
            }

            Array.Clear(_items);
            Count = 0;
            _bytes = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DiscardAll(NativeThreadState thread)
        {
            foreach (ref readonly NativeBuilderControl<T>? control in _items.AsSpan(0, Count))
            {
                // UGG override: UGG4003
                // Why: Only the occupied slots, those below the count, are visited, so each holds a control.
                control!.DiscardSpare();
            }

            Array.Clear(_items);
            Count = 0;
            _bytes = 0;
            _epoch = thread.ReuseEpoch;
        }
    }

    // Overflow shared between threads, one partition per processor up to eight,
    // each holding at most sixteen controls and 128 KiB of spare blocks. Empty or
    // full partitions are skipped without taking their lock.
    private sealed class SharedPartition
    {
        // UGG override: UGG7001
        // Why: A partition keeps at most this many idle controls, which bounds what the shared overflow holds.
        private const int Capacity = 16;
        // UGG override: UGG7001
        // Why: The most memory that one partition keeps; past it the next partition is tried.
        private const nuint LimitBytes = 128 * 1024;
        private readonly Lock _gate = new();
        private readonly NativeBuilderControl<T>?[] _items = new NativeBuilderControl<T>?[Capacity];
        // The count of full collections when each item parked here.
        private readonly int[] _stamps = new int[Capacity];
        private nuint _bytes;
        private int _epoch = NativeStorageReuse.SharedEpoch;
        private int _count;

        internal static SharedPartition[] CreateAll()
        {
            // UGG override: UGG7001
            // Why: At least one partition is needed, since a partition is picked by the remainder over their number. Partitions follow the processor count up to eight; more would spread locking further but could keep more spare memory.
            SharedPartition[] partitions = new SharedPartition[Math.Clamp(Environment.ProcessorCount, 1, 8)];
            foreach (ref SharedPartition partition in partitions.AsSpan())
            {
                partition = new SharedPartition();
            }

            return partitions;
        }

        internal static NativeBuilderControl<T>? TryTake(SharedPartition[] partitions, nuint byteLength)
        {
            int start = Thread.GetCurrentProcessorId();
            for (int offset = 0; offset < partitions.Length; offset++)
            {
                SharedPartition partition = partitions[(start + offset) % partitions.Length];
                if (Volatile.Read(ref partition._count) != 0
                    && partition.TryTake(byteLength) is NativeBuilderControl<T> control)
                {
                    return control;
                }
            }

            return null;
        }

        internal static bool TryPark(SharedPartition[] partitions, NativeBuilderControl<T> control, NativeBlock block)
        {
            int start = Thread.GetCurrentProcessorId();
            for (int offset = 0; offset < partitions.Length; offset++)
            {
                SharedPartition partition = partitions[(start + offset) % partitions.Length];
                if (Volatile.Read(ref partition._count) != Capacity
                    && partition.TryPark(control, block))
                {
                    return true;
                }
            }

            return false;
        }

        private NativeBuilderControl<T>? TryTake(nuint byteLength)
        {
            lock (_gate)
            {
                DiscardIfStale();
                if (_count == 0)
                {
                    return null;
                }

                int index = _count - 1;
                for (int candidate = index; candidate >= 0; candidate--)
                {
                    // UGG override: UGG4003
                    // Why: The search covers only slots below the count, and each of them holds a control.
                    if (Fits(_items[candidate]!._spare.ByteLength, byteLength))
                    {
                        index = candidate;
                        break;
                    }
                }

                // UGG override: UGG4003
                // Why: The index is below the count, and every slot below the count holds a control.
                NativeBuilderControl<T> control = _items[index]!;
                int last = _count - 1;
                _items[index] = _items[last];
                _stamps[index] = _stamps[last];
                _items[last] = null;
                _bytes -= control._spare.ByteLength;
                Volatile.Write(ref _count, last);
                return control;
            }
        }

        internal (int Count, long Bytes) CurrentEpochForTest()
        {
            lock (_gate)
            {
                return CountCurrentEpoch(_items.AsSpan(0, _count));
            }
        }

        private bool TryPark(NativeBuilderControl<T> control, NativeBlock block)
        {
            lock (_gate)
            {
                DiscardIfStale();
                // UGG override: UGG3105
                // Why: This partition has no room; the next one is tried, and if all refuse, the caller returns the storage itself.
                if (_count == Capacity || _bytes + block.ByteLength > LimitBytes)
                {
                    return false;
                }

                control.BecomeParked(block);
                _items[_count] = control;
                _stamps[_count] = Volatile.Read(ref s_collections);
                _bytes += block.ByteLength;
                Volatile.Write(ref _count, _count + 1);
            }

            if (Volatile.Read(ref s_trimmerStarted) == 0)
            {
                StartTrimmer();
            }

            return true;
        }

        internal void Trim(int previous, bool highLoad)
        {
            Span<NativeBuilderControl<T>?> removed = new NativeBuilderControl<T>?[Capacity];
            int count = 0;
            lock (_gate)
            {
                DiscardIfStale();
                int kept = 0;
                for (int index = 0; index < _count; index++)
                {
                    // UGG override: UGG4003
                    // Why: The index is below the count, and every slot below the count holds a control.
                    NativeBuilderControl<T> control = _items[index]!;
                    if (highLoad || _stamps[index] < previous)
                    {
                        removed[count++] = control;
                        _bytes -= control._spare.ByteLength;
                    }
                    else
                    {
                        _items[kept] = control;
                        _stamps[kept] = _stamps[index];
                        kept++;
                    }
                }

                Array.Clear(_items, kept, _count - kept);
                Volatile.Write(ref _count, kept);
            }

            foreach (ref NativeBuilderControl<T>? control in removed[..count])
            {
                // UGG override: UGG4003
                // Why: Each of the first count entries was filled with a removed control, so none of them is null.
                control!.DiscardSpare();
            }
        }

        private void DiscardIfStale()
        {
            int epoch = NativeStorageReuse.SharedEpoch;
            if (_epoch == epoch)
            {
                return;
            }

            foreach (ref readonly NativeBuilderControl<T>? parked in _items.AsSpan(0, _count))
            {
                // UGG override: UGG4003
                // Why: Only the occupied slots, those below the count, are visited, so each holds a control.
                parked!.DiscardSpare();
            }

            Array.Clear(_items);
            _bytes = 0;
            _epoch = epoch;
            Volatile.Write(ref _count, 0);
        }
    }

    /// <summary>Returns an abandoned builder's unpublished block or a parked spare block.</summary>
    /// <remarks>The base finalizer then sees a returned control; published transfers keep its path.</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An emergency finalizer must never let cleanup exceptions terminate the process.")]
    ~NativeBuilderControl()
    {
        if (_parked)
        {
            // The parked block is still counted until this free.
            NativeBlockAllocator.Free(_spare.Value);
            _spare.Clear();
            return;
        }

        if (!TryTransition(Building, Finalized))
        {
            return;
        }

        // UGG override: UGG3106
        // Why: An exception from a finalizer would end the process, so a failure while freeing an abandoned block is not thrown.
        try
        {
            NativeBlockAllocator.Free(OwnedBlock);
        }
        catch
        {
        }

        CompleteStorageReturn();
        PublishControlState(Disposed);
    }
}
