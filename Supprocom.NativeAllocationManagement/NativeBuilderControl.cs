using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

// The builder's only finalizable object. It guards the growing block while the
// builder writes, and Complete publishes it as the transfer control instead of
// acquiring a second finalizable control.
//
// Controls are reused at any size and blocks up to MaxParkedBlockBytes park with
// them (a larger block goes to NativeLargeBlocks and its control parks without
// it), except under tracing budgets or injected faults. Returning one (transfer
// Dispose, or builder Dispose before Complete) releases any budget charge and
// parks the control with its block unbudgeted on a small per-thread stack (at most
// ParkLimitBytes of blocks; a larger block goes to the depot alone). The next unbudgeted
// builder or transfer of the same element type takes a fitting block, and a
// budgeted one takes an exact-length block after reserving capacity. A full
// stack overflows as one magazine into the shared depot (one partition per
// processor), from which other threads take, so values created on one thread and returned on another are
// reused too.
internal sealed class NativeBuilderControl<T> : NativeTransferControl<T>
    where T : unmanaged
{
    private const int Building = 11;
    // The bytes of spare blocks one thread's stack holds together; a larger block parks in the depot alone.
    private const nuint ParkLimitBytes = 1024 * 1024;
    // A block up to this size parks with its control (over ParkLimitBytes, in the depot as a one-control
    // magazine); a larger one goes to NativeLargeBlocks and its control parks empty.
    private const nuint MaxParkedBlockBytes = Depot.LimitBytes;
    private const nuint SmallReuseBytes = 1024;

    private static readonly int s_parkedSlot = NativeThreadState.AllocateTypedSlot();

    // The depot keeps returned magazines for any thread, bounded per element
    // type and partition. Each full collection frees magazines no thread reused since the
    // previous one, as NativeLargeBlocks does, and all of them under high
    // memory load: kept storage is released in the end. A magazine is stamped
    // with the count of full collections when it spills into the depot.
    private static int s_collections;
    private static int s_trimmerStarted;

    private NativeBlockSlot _spare;
    private long _lifetimeFirstVersion = 1;
    private bool _parked;

    private NativeBuilderControl(NativeBlock block)
        : base(block, length: 0, capacity: 0, published: false) =>
        PublishControlState(Building);


    // The acquired block is installed in the returned control: read it back
    // through Block or Pointer instead of copying it out through a parameter.
    internal static NativeBuilderControl<T> Acquire(
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId) =>
        Acquire(NativeThreadState.Current, byteLength, budget, ownerId);

    internal static NativeBuilderControl<T> Acquire(
        NativeThreadState thread,
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId)
    {
        if (budget is null)
        {
            if (!NativeMemoryTestHooks.FaultInjectionPending
                && ((thread.GetTyped<ParkedControls>(s_parkedSlot) is { Count: > 0 } stack
                    ? stack.TakeCurrent(thread, byteLength, exactLength: false)
                    : null) ?? TakeFromOtherThreads(thread, byteLength, exactLength: false)) is NativeBuilderControl<T> parked)
            {
                bool unusedReserved = false;
                parked.BeginLifetime(parked.TakeSpare(byteLength, budget: null, ownerId, ref unusedReserved), ownerId);
                return parked;
            }

            return AcquireNew(byteLength, budget: null, ownerId, alreadyReserved: false);
        }

        if (budget.TraceEnabled || NativeMemoryTestHooks.FaultInjectionPending)
        {
            return AcquireNew(byteLength, budget, ownerId, alreadyReserved: false);
        }

        NativeBlockAllocator.ValidateMetricsLength(byteLength);
        bool reserved = false;
        if (byteLength != 0)
        {
            budget.Reserve(byteLength, ownerId);
            reserved = true;
        }

        try
        {
            if (((thread.GetTyped<ParkedControls>(s_parkedSlot) is { Count: > 0 } budgetedStack
                ? budgetedStack.TakeCurrent(thread, byteLength, exactLength: true)
                : null) ?? TakeFromOtherThreads(thread, byteLength, exactLength: true)) is NativeBuilderControl<T> budgetedParked)
            {
                NativeBlock block = budgetedParked.TakeSpare(byteLength, budget, ownerId, ref reserved);
                budgetedParked.BeginLifetime(block, ownerId);
                return budgetedParked;
            }

            bool alreadyReserved = reserved;
            reserved = false;
            return AcquireNew(byteLength, budget, ownerId, alreadyReserved);
        }
        finally
        {
            if (reserved)
            {
                budget.Cancel(byteLength, ownerId);
            }
        }
    }

    // An empty stack takes a whole magazine of another thread's returns; a
    // non-empty stack whose parked blocks did not fit takes one matching item.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T>? TakeFromOtherThreads(NativeThreadState thread, nuint byteLength, bool exactLength)
    {
        ParkedControls stack = thread.GetTyped<ParkedControls>(s_parkedSlot) ?? CreateParkedControls(thread);
        if (Depot.HasFull && !NativeBuilderDepotForTest.Disabled)
        {
            if (stack.Count == 0 && Depot.TryRefill(thread, stack)
                && stack.TakeCurrent(thread, byteLength, exactLength) is NativeBuilderControl<T> refilled)
            {
                return refilled;
            }

            if (Depot.TryTakeOne(byteLength, exactLength) is NativeBuilderControl<T> single)
            {
                return single;
            }
        }

        return null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T> AcquireNew(
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId,
        bool alreadyReserved)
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
                ownerId: ownerId,
                alreadyReserved: alreadyReserved);
        try
        {
            return new NativeBuilderControl<T>(block);
        }
        catch
        {
            NativeBlockAllocator.Free(block);
            throw;
        }
    }

    // A direct transfer runs no user code before publication: the copy or fill
    // cannot fail, so the acquired control publishes without a builder.
    internal static unsafe NativeTransfer<T> CreateTransfer(scoped ReadOnlySpan<T> values, NativeMemoryBudget? budget = null)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            (nuint)values.Length * (nuint)Unsafe.SizeOf<T>(),
            budget,
            NativeOwnerIdentity.Next(thread));
        Span<T> destination = new((void*)control.Pointer, values.Length);
        values.CopyTo(destination);
        NativeMemoryAccounting.RecordCopiedRange(values, destination);
        return control.PublishInstalled(values.Length);
    }

    internal static unsafe NativeTransfer<T> CreateTransfer(int length, T value, NativeMemoryBudget? budget = null)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            checked((nuint)length * (nuint)Unsafe.SizeOf<T>()),
            budget,
            NativeOwnerIdentity.Next(thread));
        new Span<T>((void*)control.Pointer, length).Fill(value);
        return control.PublishInstalled(length);
    }

    internal static NativeTransfer<T> CreateUninitializedTransfer(int length, NativeMemoryBudget? budget = null)
    {
        NativeThreadState thread = PrepareThread();
        NativeBuilderControl<T> control = Acquire(
            thread,
            checked((nuint)length * (nuint)Unsafe.SizeOf<T>()),
            budget,
            NativeOwnerIdentity.Next(thread));
        return control.PublishInstalled(length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeThreadState PrepareThread()
    {
        NativeMemoryAccounting.PrepareThread();
        return NativeThreadState.Current;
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

    private protected override bool TryHandOffForReuse() => TryPark();

    internal override NativeTransferStatistics CaptureSnapshot(long bindingVersion)
    {
        long first = Volatile.Read(ref _lifetimeFirstVersion);
        long derivedFieldBytes = sizeof(long) + Unsafe.SizeOf<NativeBlockSlot>() + sizeof(bool);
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
        block.Budget?.TraceEnabled != true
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

    private bool TryPark()
    {
        NativeBlock block = OwnedBlock;
        if (!CanPark(block) || IsSharing)
        {
            return false;
        }

        NativeThreadState thread = NativeThreadState.Current;
        ParkedControls stack = thread.GetTyped<ParkedControls>(s_parkedSlot) ?? CreateParkedControls(thread);
        // A block over MaxParkedBlockBytes goes to NativeLargeBlocks and the control parks without it.
        nuint parkedBytes = block.ByteLength <= MaxParkedBlockBytes ? block.ByteLength : 0;
        // A block over the stack's budget skips the thread's stack, which no trimmer reaches, and
        // enters the depot alone; if the depot is full it goes to NativeLargeBlocks below.
        if (parkedBytes > ParkLimitBytes)
        {
            if (!NativeBuilderDepotForTest.Disabled && Depot.TrySpillOne(this, block))
            {
                AfterSharedHandOffForTest?.Invoke();
                return true;
            }

            parkedBytes = 0;
        }

        if (stack.HasRoom(thread, parkedBytes)
            || (!NativeBuilderDepotForTest.Disabled && Depot.TrySpill(stack) && stack.HasRoom(thread, parkedBytes)))
        {
            if (parkedBytes != block.ByteLength)
            {
                NativeBlockAllocator.FreeOrKeep(block);
                block = default;
            }

            BecomeParked(block);
            stack.Push(this, parkedBytes);
            AfterSharedHandOffForTest?.Invoke();
            return true;
        }

        return false;
    }

    // Runs after a control parked and before the returning call completes, so a
    // test can spill and reuse it on another thread inside that window.
    internal static Action? AfterSharedHandOffForTest { get; set; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartTrimmer()
    {
        if (Interlocked.Exchange(ref s_trimmerStarted, 1) == 0)
        {
            _ = new Trimmer();
        }
    }

    // Removes under the depot lock and frees outside it, as NativeLargeBlocks
    // does: recording a free can register the calling thread.
    internal static void TrimShared(bool highLoad)
    {
        int previous = Interlocked.Increment(ref s_collections) - 1;
        Depot.Trim(previous, highLoad);
    }

    private sealed class Trimmer
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A trim failure must not terminate the process; the next collection retries.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "The finalizer is the full-collection callback that trims the shared depots.")]
        ~Trimmer()
        {
            try
            {
                GCMemoryInfo memory = GC.GetGCMemoryInfo();
                TrimShared(highLoad: memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * 9 / 10);
            }
            catch
            {
            }

            GC.ReRegisterForFinalize(this);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ParkedControls CreateParkedControls(NativeThreadState thread)
    {
        ParkedControls stack = new(thread);
        thread.SetTyped(s_parkedSlot, stack);
        return stack;
    }

    // Everything the returning thread writes happens here, before the control
    // becomes visible in a reuse slot; it keeps its finalizer registration.
    // A budgeted block releases its budget charge as it parks, so no parked
    // block is charged to a budget. The parked block stays counted as
    // outstanding, as all storage NAM keeps for reuse does: parking and reusing
    // it record nothing, and a free is recorded when it is freed.
    private void BecomeParked(NativeBlock block)
    {
        if (block.Pointer != IntPtr.Zero)
        {
            block.Budget?.Release(block.ByteLength, block.OwnerId, allocationOrdinal: 1);
        }

        _spare.Set(block with { Budget = null });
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

    // A thread's parked blocks of the current measurement epoch: still
    // counted as outstanding in it. Read without synchronization, for a
    // quiescent test.
    internal static (int Count, long Bytes) ParkedInCurrentEpochForTest(NativeThreadState thread) =>
        thread.GetTyped<ParkedControls>(s_parkedSlot)?.CurrentEpochForTest() ?? (0, 0);

    // Every block of T kept for reuse in the current measurement epoch:
    // parked on any registered thread, live or ended, in the depot, and every
    // block in the large-block cache. It stays counted as outstanding, and no
    // free is recorded for it until NAM frees it. The threads' stacks are read
    // without synchronization: call this once the threads that park are
    // quiescent.
    internal static (int Count, long Bytes) KeptInCurrentEpochForTest()
    {
        (int count, long bytes) = Depot.CurrentEpochForTest();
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

    // Reuse only a block that fits without pinning far more than requested;
    // budgeted acquisitions take only an exact match so committed bytes match
    // what the owner requested.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // A control parked without a block (its block was over MaxParkedBlockBytes) takes any request over that size.
    private static bool Fits(nuint spareBytes, nuint byteLength, bool exactLength) =>
        (exactLength
            ? spareBytes == byteLength
            : spareBytes >= byteLength && spareBytes <= Math.Max(byteLength * 4, SmallReuseBytes))
        || (spareBytes == 0 && byteLength > MaxParkedBlockBytes);

    // A parked spare is still counted, so reusing it records nothing. One from
    // an earlier measurement epoch would hide its next owner from the current
    // epoch, so it goes like one that does not fit: kept if large, or freed.
    private NativeBlock TakeSpare(nuint byteLength, NativeMemoryBudget? budget, long ownerId, ref bool reserved)
    {
        NativeBlock spare = _spare.Value;
        _spare.Clear();
        if (spare.Pointer != IntPtr.Zero)
        {
            if (Fits(spare.ByteLength, byteLength, exactLength: budget is not null)
                && spare.MetricsEpoch == NativeMemoryAccounting.CurrentMetricsEpoch)
            {
                if (reserved)
                {
                    budget!.Commit(byteLength, ownerId, allocationOrdinal: 1);
                    reserved = false;
                }

                return new NativeBlock(spare.Pointer, spare.ByteLength, spare.MetricsEpoch, budget, ownerId);
            }

            NativeBlockAllocator.FreeOrKeep(spare);
        }

        if (budget is null)
        {
            return NativeBlockAllocator.AllocateReusable(
                byteLength,
                nameof(NativeBuilder<T>),
                "NativeBuilder.Constructor",
                ownerId);
        }

        bool alreadyReserved = reserved;
        reserved = false;
        return NativeBlockAllocator.Allocate(
            byteLength,
            nameof(NativeBuilder<T>),
            "NativeBuilder.Constructor",
            budget,
            ownerId,
            alreadyReserved: alreadyReserved);
    }

    private void BeginLifetime(NativeBlock block, long ownerId)
    {
        long first = CurrentAuthorityVersion + 1;
        BeginReusedLifetime(block, ownerId, first);
        Volatile.Write(ref _lifetimeFirstVersion, first);
        _parked = false;
        PublishControlState(Building);
    }

    // Full thread stacks travel between threads whole: a thread whose stack is
    // full hands all of it to the depot as one magazine, and a thread whose
    // stack is empty takes one back, so a producer-consumer pipeline pays one
    // lock per stack of controls instead of one per control. The depot has one
    // partition per processor (32 MiB each); a thread spills into and refills
    // from its processor's partition first, then the others. Magazines already
    // hold parked controls, which published Disposed before they became visible.
    // Deep enough for a batch of thousands of transfers outstanding at once:
    // with 32 magazines, transfers past about 264 outstanding acquired a new
    // control and block each (16 ints: 51 ns per transfer with 256
    // outstanding, 255 ns with 1,024, 335 ns with 4,096). The bytes bound
    // still caps the blocks the depot keeps.
    private sealed class Depot
    {
        private const int MagazineLimit = 512; // per partition
        internal const nuint LimitBytes = 32 * 1024 * 1024; // per partition
        private readonly Lock _gate = new();
        private readonly Magazine?[] _full = new Magazine?[MagazineLimit];
        private readonly Magazine?[] _empty = new Magazine?[MagazineLimit];
        private int _fullCount;
        private int _emptyCount;
        private nuint _bytes;
        private int _epoch = NativeStorageReuse.SharedEpoch;

        // One partition per processor, as ArrayPool<T>.Shared keeps one locked stack per core: async
        // producers and consumers hop between pool threads, so the depot is their only path, and a
        // single lock and cap made it the bottleneck. A thread uses its processor's partition first.
        private static readonly Depot[] s_partitions = CreatePartitions();

        private static Depot[] CreatePartitions()
        {
            Depot[] partitions = new Depot[(int)BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount)];
            foreach (ref Depot partition in partitions.AsSpan())
            {
                partition = new Depot();
            }

            return partitions;
        }

        internal static bool HasFull
        {
            get
            {
                foreach (Depot partition in s_partitions)
                {
                    if (partition.HasFullHere)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        internal static (int Count, long Bytes) CurrentEpochForTest()
        {
            int count = 0;
            long bytes = 0;
            foreach (Depot partition in s_partitions)
            {
                (int partitionCount, long partitionBytes) = partition.CurrentEpochForTestHere();
                count += partitionCount;
                bytes += partitionBytes;
            }

            return (count, bytes);
        }

        internal static bool TrySpill(ParkedControls stack)
        {
            int first = Thread.GetCurrentProcessorId() & (s_partitions.Length - 1);
            for (int i = 0; i < s_partitions.Length; i++)
            {
                if (s_partitions[(first + i) & (s_partitions.Length - 1)].TrySpillHere(stack))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool TrySpillOne(NativeBuilderControl<T> control, NativeBlock block)
        {
            int first = Thread.GetCurrentProcessorId() & (s_partitions.Length - 1);
            for (int i = 0; i < s_partitions.Length; i++)
            {
                if (s_partitions[(first + i) & (s_partitions.Length - 1)].TrySpillOneHere(control, block))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool TryRefill(NativeThreadState thread, ParkedControls stack)
        {
            int first = Thread.GetCurrentProcessorId() & (s_partitions.Length - 1);
            for (int i = 0; i < s_partitions.Length; i++)
            {
                if (s_partitions[(first + i) & (s_partitions.Length - 1)].TryRefillHere(thread, stack))
                {
                    return true;
                }
            }

            return false;
        }

        internal static NativeBuilderControl<T>? TryTakeOne(nuint byteLength, bool exactLength)
        {
            int first = Thread.GetCurrentProcessorId() & (s_partitions.Length - 1);
            for (int i = 0; i < s_partitions.Length; i++)
            {
                if (s_partitions[(first + i) & (s_partitions.Length - 1)].TryTakeOneHere(byteLength, exactLength) is NativeBuilderControl<T> taken)
                {
                    return taken;
                }
            }

            return null;
        }

        internal static void Trim(int previous, bool highLoad)
        {
            foreach (Depot partition in s_partitions)
            {
                partition.TrimHere(previous, highLoad);
            }
        }

        internal bool HasFullHere => Volatile.Read(ref _fullCount) != 0;

        internal (int Count, long Bytes) CurrentEpochForTestHere()
        {
            lock (_gate)
            {
                int count = 0;
                long bytes = 0;
                foreach (ref Magazine? magazine in _full.AsSpan(0, _fullCount))
                {
                    (int magazineCount, long magazineBytes) = CountCurrentEpoch(magazine!.Items.AsSpan(0, magazine.Count));
                    count += magazineCount;
                    bytes += magazineBytes;
                }

                return (count, bytes);
            }
        }

        internal bool TrySpillHere(ParkedControls stack)
        {
            if (stack.Count == 0
                || (Volatile.Read(ref _fullCount) == MagazineLimit
                    && Volatile.Read(ref _epoch) == NativeStorageReuse.SharedEpoch))
            {
                return false;
            }

            lock (_gate)
            {
                DiscardIfStale();
                if (_fullCount == MagazineLimit || _bytes + stack.Bytes > LimitBytes)
                {
                    return false;
                }

                Magazine magazine = _emptyCount != 0 ? _empty[--_emptyCount]! : new Magazine();
                _empty[_emptyCount] = null;
                _bytes += stack.MoveTo(magazine);
                magazine.Stamp = Volatile.Read(ref s_collections);
                _full[_fullCount] = magazine;
                Volatile.Write(ref _fullCount, _fullCount + 1);
            }

            if (Volatile.Read(ref s_trimmerStarted) == 0)
            {
                StartTrimmer();
            }

            return true;
        }

        // A control whose block is over ParkLimitBytes enters the depot alone, parked under the lock
        // so it publishes Disposed before another thread can take it.
        internal bool TrySpillOneHere(NativeBuilderControl<T> control, NativeBlock block)
        {
            if (Volatile.Read(ref _fullCount) == MagazineLimit
                && Volatile.Read(ref _epoch) == NativeStorageReuse.SharedEpoch)
            {
                return false;
            }

            lock (_gate)
            {
                DiscardIfStale();
                if (_fullCount == MagazineLimit || _bytes + block.ByteLength > LimitBytes)
                {
                    return false;
                }

                control.BecomeParked(block);
                Magazine magazine = _emptyCount != 0 ? _empty[--_emptyCount]! : new Magazine();
                _empty[_emptyCount] = null;
                magazine.Items[0] = control;
                magazine.Count = 1;
                magazine.Bytes = block.ByteLength;
                _bytes += block.ByteLength;
                magazine.Stamp = Volatile.Read(ref s_collections);
                _full[_fullCount] = magazine;
                Volatile.Write(ref _fullCount, _fullCount + 1);
            }

            if (Volatile.Read(ref s_trimmerStarted) == 0)
            {
                StartTrimmer();
            }

            return true;
        }

        // Magazines are taken from the top and spilled onto it, so their
        // stamps never decrease upwards: the trimmed ones are a bottom run.
        internal void TrimHere(int previous, bool highLoad)
        {
            Magazine?[] removed;
            int count = 0;
            lock (_gate)
            {
                DiscardIfStale();
                while (count < _fullCount && (highLoad || _full[count]!.Stamp < previous))
                {
                    count++;
                }

                if (count == 0)
                {
                    return;
                }

                removed = _full[..count];
                Array.Copy(_full, count, _full, 0, _fullCount - count);
                Array.Clear(_full, _fullCount - count, count);
                foreach (Magazine? magazine in removed)
                {
                    _bytes -= magazine!.Bytes;
                }

                Volatile.Write(ref _fullCount, _fullCount - count);
            }

            foreach (Magazine? magazine in removed)
            {
                magazine!.Discard();
            }
        }

        internal bool TryRefillHere(NativeThreadState thread, ParkedControls stack)
        {
            lock (_gate)
            {
                DiscardIfStale();
                if (_fullCount == 0)
                {
                    return false;
                }

                int last = _fullCount - 1;
                Magazine magazine = _full[last]!;
                _full[last] = null;
                Volatile.Write(ref _fullCount, last);
                _bytes -= magazine.Bytes;
                stack.TakeFrom(thread, magazine);
                if (_emptyCount != MagazineLimit)
                {
                    _empty[_emptyCount++] = magazine;
                }

                return true;
            }
        }

        internal NativeBuilderControl<T>? TryTakeOneHere(nuint byteLength, bool exactLength)
        {
            lock (_gate)
            {
                DiscardIfStale();
                for (int magIndex = _fullCount - 1; magIndex >= 0; magIndex--)
                {
                    Magazine magazine = _full[magIndex]!;
                    for (int itemIndex = magazine.Count - 1; itemIndex >= 0; itemIndex--)
                    {
                        NativeBuilderControl<T> candidate = magazine.Items[itemIndex]!;
                        nuint bytes = candidate._spare.ByteLength;
                        if (!Fits(bytes, byteLength, exactLength))
                        {
                            continue;
                        }

                        int lastItem = --magazine.Count;
                        magazine.Items[itemIndex] = magazine.Items[lastItem];
                        magazine.Items[lastItem] = null;
                        magazine.Bytes -= bytes;
                        _bytes -= bytes;
                        if (lastItem == 0)
                        {
                            int tailCount = _fullCount - 1 - magIndex;
                            if (tailCount > 0)
                            {
                                Array.Copy(_full, magIndex + 1, _full, magIndex, tailCount);
                            }

                            int newFullCount = _fullCount - 1;
                            _full[newFullCount] = null;
                            Volatile.Write(ref _fullCount, newFullCount);
                            if (_emptyCount != MagazineLimit)
                            {
                                _empty[_emptyCount++] = magazine;
                            }
                        }

                        return candidate;
                    }
                }

                return null;
            }
        }

        private void DiscardIfStale()
        {
            int epoch = NativeStorageReuse.SharedEpoch;
            if (_epoch == epoch)
            {
                return;
            }

            foreach (ref Magazine? magazine in _full.AsSpan(0, _fullCount))
            {
                magazine!.Discard();
                magazine = null;
            }

            _bytes = 0;
            _epoch = epoch;
            Volatile.Write(ref _fullCount, 0);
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
                control!.DiscardSpare();
                control = null;
            }

            Count = 0;
            Bytes = 0;
        }
    }

    // Parked controls of one element type on one thread: at most eight, holding
    // at most ParkLimitBytes of spare blocks together. A stack refilled from a one-control
    // magazine may briefly hold one larger block.
    private sealed class ParkedControls : INativeThreadStorage
    {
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
        internal NativeBuilderControl<T>? TakeCurrent(NativeThreadState thread, nuint byteLength, bool exactLength)
        {
            if (_epoch != thread.ReuseEpoch)
            {
                DiscardAll(thread);
                return null;
            }

            int top = Count - 1;
            NativeBuilderControl<T> control = _items[top]!;
            nuint bytes = control._spare.ByteLength;
            if (!Fits(bytes, byteLength, exactLength))
            {
                return TakeSearched(byteLength, exactLength);
            }

            _items[top] = null;
            Count = top;
            _bytes -= bytes;
            return control;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NativeBuilderControl<T>? TakeSearched(nuint byteLength, bool exactLength)
        {
            int index = -1;
            for (int candidate = Count - 2; candidate >= 0; candidate--)
            {
                if (Fits(_items[candidate]!._spare.ByteLength, byteLength, exactLength))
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
                control!.DiscardSpare();
            }

            Array.Clear(_items);
            Count = 0;
            _bytes = 0;
            _epoch = thread.ReuseEpoch;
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

// Lets an isolated test process exercise the single-control overflow and
// per-thread ceiling without the magazine depot; static readonly folds to false
// in optimized production code.
internal static class NativeBuilderDepotForTest
{
    internal const string Switch = "Supprocom.NativeAllocationManagement.Testing.DepotDisabled";

    internal static readonly bool Disabled =
        AppContext.TryGetSwitch(Switch, out bool disabled) && disabled;
}
