using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

// The builder's only finalizable object. It guards the growing block while the
// builder writes, and Complete publishes it as the transfer control instead of
// acquiring a second finalizable control.
//
// Controls and blocks up to ParkLimitBytes (2 MiB in production; 1 MiB when the
// isolated single-stack test switch is active) are reused across threads through
// per-size-class thread magazines (<= 512 KiB) and direct MRU LIFO shared stacks
// (> 512 KiB, keeping 1-2 MiB payloads warm in L3 cache); > 2 MiB blocks route
// through NativeLargeBlocks. This class intentionally has no static field
// initializers (.cctor) so CoreCLR 10 inlines [ThreadStatic] t_buckets directly.
internal sealed class NativeBuilderControl<T> : NativeTransferControl<T>
    where T : unmanaged
{
    private const int Building = 11;
    private const nuint ParkLimitBytes = 2 * 1024 * 1024;
    private const nuint LegacyParkLimitBytes = 1024 * 1024;
    private const nuint SmallReuseBytes = 1024;
    private const int BucketCount = 17;
    private const int HysteresisMaxBucket = 16;
    private const int DirectDepotFirstBucket = 17;

    [ThreadStatic]
    private static ThreadBuckets? t_buckets;

    private static class ParkedSlot
    {
        internal static readonly int Index = NativeThreadState.AllocateTypedSlot();
    }

    private static class TrimState
    {
        internal static int Collections;
        internal static int TrimmerStarted;
    }

    private NativeBlockSlot _spare;
    private long _lifetimeFirstVersion;

    private NativeBuilderControl(NativeBlock block)
        : base(block, length: 0, capacity: 0, published: false)
    {
        _lifetimeFirstVersion = 1;
        PublishControlState(Building);
    }

    private NativeBuilderControl(NativeBlock block, int length, int capacity)
        : base(block, length, capacity, published: true)
    {
        _lifetimeFirstVersion = 1;
    }

    // Bucket 0: 0..32 B (magazine 8)
    // Bucket 1: 33..64 B, Bucket 2: 65..128 B, ..., Bucket 7: 2049..4096 B,
    // Bucket 11: 32769..65536 B, Bucket 12: 65537..131072 B,
    // Bucket 15: 524289..1048576 B, Bucket 16: 1048577..2097152 B, Bucket 17: 2097153..4194304 B.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BucketOf(nuint byteLength) =>
        byteLength <= 32
            ? 0
            : 32 - BitOperations.LeadingZeroCount((uint)((byteLength - 1) >> 5));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MagazineCapacity(int bucket) =>
        bucket switch
        {
            0 => 8,
            <= 4 => 128,
            <= 7 => 64,
            <= 10 => 32,
            <= 13 => 8,
            14 => 4,
            _ => 2,
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeElementCapacity(nuint byteLength) =>
        (int)Math.Min(int.MaxValue, byteLength / (nuint)Unsafe.SizeOf<T>());

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ThreadBuckets GetOrCreateThreadBuckets()
    {
        NativeThreadState thread = NativeThreadState.Current;
        ThreadBuckets? buckets = thread.GetTyped<ThreadBuckets>(ParkedSlot.Index);
        if (buckets is null)
        {
            buckets = new ThreadBuckets(thread);
            thread.SetTyped(ParkedSlot.Index, buckets);
        }

        t_buckets = buckets;
        return buckets;
    }

    private static ThreadBuckets GetOrCreateThreadBuckets(NativeThreadState thread)
    {
        ThreadBuckets? buckets = t_buckets;
        if (buckets is not null && ReferenceEquals(buckets.Thread, thread))
        {
            return buckets;
        }

        buckets = thread.GetTyped<ThreadBuckets>(ParkedSlot.Index);
        if (buckets is null)
        {
            buckets = new ThreadBuckets(thread);
            thread.SetTyped(ParkedSlot.Index, buckets);
        }

        if (ReferenceEquals(thread, NativeThreadState.Current))
        {
            t_buckets = buckets;
        }

        return buckets;
    }

    internal static NativeBuilderControl<T> Acquire(
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId)
    {
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        return AcquireCore(buckets, byteLength, budget, ownerId);
    }

    internal static NativeBuilderControl<T> Acquire(
        NativeThreadState thread,
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId) =>
        AcquireCore(GetOrCreateThreadBuckets(thread), byteLength, budget, ownerId);

    private static NativeBuilderControl<T> AcquireCore(
        ThreadBuckets buckets,
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId)
    {
        nuint parkLimit = NativeBuilderDepotForTest.Disabled ? LegacyParkLimitBytes : ParkLimitBytes;
        if (budget is null)
        {
            if (byteLength <= parkLimit
                && !NativeMemoryTestHooks.FaultInjectionPending
                && TryAcquireParked(buckets, byteLength, exactLength: false) is NativeBuilderControl<T> parked)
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
            if (byteLength <= parkLimit
                && TryAcquireParked(buckets, byteLength, exactLength: true) is NativeBuilderControl<T> budgetedParked)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeBuilderControl<T>? TryAcquireParked(ThreadBuckets buckets, nuint byteLength, bool exactLength)
    {
        int bucket = BucketOf(byteLength);
        if (bucket >= DirectDepotFirstBucket && !NativeBuilderDepotForTest.Disabled)
        {
            return Depot.TryPopDirect(bucket, byteLength, exactLength);
        }

        BucketStack? stack = buckets.TryGetStack(bucket);
        if (stack is { Count: > 0 } && stack.TakeCurrent(buckets, byteLength, exactLength) is NativeBuilderControl<T> localHit)
        {
            return localHit;
        }

        return TryAcquireParkedSlow(buckets, bucket, byteLength, exactLength);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T>? TryAcquireParkedSlow(
        ThreadBuckets buckets,
        int bucket,
        nuint byteLength,
        bool exactLength)
    {
        if (!exactLength && bucket + 1 < BucketCount)
        {
            int nextBucket = bucket + 1;
            if (nextBucket < DirectDepotFirstBucket || NativeBuilderDepotForTest.Disabled)
            {
                BucketStack? largerLocal = buckets.TryGetStack(nextBucket);
                if (largerLocal is { Count: > 0 } && largerLocal.TakeCurrent(buckets, byteLength, exactLength: false) is NativeBuilderControl<T> largerHit)
                {
                    return largerHit;
                }
            }
        }

        if (!NativeBuilderDepotForTest.Disabled)
        {
            if (Depot.HasFull(bucket))
            {
                BucketStack stack = buckets.GetOrCreateStack(bucket);
                if (stack.Count == 0
                    && Depot.TryRefill(bucket, buckets, stack)
                    && stack.TakeCurrent(buckets, byteLength, exactLength) is NativeBuilderControl<T> refilled)
                {
                    return refilled;
                }

                if (Depot.TryTakeOne(bucket, byteLength, exactLength) is NativeBuilderControl<T> single)
                {
                    return single;
                }
            }

            if (!exactLength && bucket + 1 < BucketCount)
            {
                int nextBucket = bucket + 1;
                if (nextBucket >= DirectDepotFirstBucket)
                {
                    if (Depot.TryPopDirect(nextBucket, byteLength, exactLength: false) is NativeBuilderControl<T> directLarger)
                    {
                        return directLarger;
                    }
                }
                else if (Depot.HasFull(nextBucket)
                    && Depot.TryTakeOne(nextBucket, byteLength, exactLength: false) is NativeBuilderControl<T> nextBucketSingle)
                {
                    return nextBucketSingle;
                }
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBuilderControl<T> AcquireNewDirectTransfer(
        nuint byteLength,
        int length,
        long ownerId)
    {
        NativeBlock block = NativeBlockAllocator.AllocateReusable(
            byteLength,
            nameof(NativeBuilder<T>),
            "NativeBuilder.Constructor",
            ownerId);
        try
        {
            int capacity = block.ByteLength == byteLength ? length : ComputeElementCapacity(block.ByteLength);
            return new NativeBuilderControl<T>(block, length, capacity);
        }
        catch
        {
            NativeBlockAllocator.Free(block);
            throw;
        }
    }

    // Fast path for unbudgeted direct transfers: 1 inlined TLS read, inline per-thread
    // owner-id bump, no intermediate Building state store, and zero redundant Fits check.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static NativeBuilderControl<T> AcquireUnbudgetedDirectTransfer(
        nuint byteLength,
        int length,
        out long publishedVersion)
    {
        NativeMemoryAccounting.PrepareThread();
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        long ownerId = buckets.NextOwnerId();
        nuint parkLimit = NativeBuilderDepotForTest.Disabled ? LegacyParkLimitBytes : ParkLimitBytes;

        if (byteLength <= parkLimit
            && !NativeMemoryTestHooks.FaultInjectionPending
            && TryAcquireParked(buckets, byteLength, exactLength: false) is NativeBuilderControl<T> parked)
        {
            if (parked.TryActivateParkedDirect(byteLength, length, ownerId, out publishedVersion))
            {
                return parked;
            }

            return parked.FallbackActivateParkedDirect(byteLength, length, ownerId, out publishedVersion);
        }

        publishedVersion = 1;
        return AcquireNewDirectTransfer(byteLength, length, ownerId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryActivateParkedDirect(nuint requestedBytes, int length, long ownerId, out long publishedVersion)
    {
        IntPtr sparePtr = _spare.DetachPointer();
        if (sparePtr != IntPtr.Zero)
        {
            nuint spareBytes = _spare.ByteLength;
            long spareEpoch = _spare.MetricsEpoch;
            if (spareEpoch == NativeMemoryAccounting.CurrentMetricsEpoch)
            {
                int capacity = spareBytes == requestedBytes ? length : ComputeElementCapacity(spareBytes);
                long first = CurrentAuthorityVersion + 1;
                ActivateReusedDirectTransfer(sparePtr, spareBytes, spareEpoch, ownerId, first, length, capacity);
                Volatile.Write(ref _lifetimeFirstVersion, first);
                publishedVersion = first;
                return true;
            }

            NativeBlockAllocator.FreeOrKeep(new NativeBlock(sparePtr, spareBytes, spareEpoch));
        }

        publishedVersion = 0;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private NativeBuilderControl<T> FallbackActivateParkedDirect(
        nuint requestedBytes,
        int length,
        long ownerId,
        out long publishedVersion)
    {
        bool unusedReserved = false;
        NativeBlock block = AllocateFreshForSpare(requestedBytes, budget: null, ownerId, ref unusedReserved);
        int capacity = block.ByteLength == requestedBytes ? length : ComputeElementCapacity(block.ByteLength);
        long first = CurrentAuthorityVersion + 1;
        BeginReusedDirectTransfer(in block, ownerId, first, length, capacity);
        Volatile.Write(ref _lifetimeFirstVersion, first);
        publishedVersion = first;
        return this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe NativeTransfer<T> CreateTransfer(scoped ReadOnlySpan<T> values, NativeMemoryBudget? budget = null)
    {
        nuint byteLength = (nuint)values.Length * (nuint)Unsafe.SizeOf<T>();
        if (budget is null)
        {
            NativeBuilderControl<T> fast = AcquireUnbudgetedDirectTransfer(byteLength, values.Length, out long version);
            Span<T> fastDest = new((void*)fast.Pointer, values.Length);
            values.CopyTo(fastDest);
            NativeMemoryAccounting.RecordCopiedRange(values, fastDest);
            if (version != 1)
            {
                fast.PublishControlState(Active);
            }

            return NativeTransfer<T>.CreateAdmitted(fast, version);
        }

        return CreateBudgetedTransfer(values, byteLength, budget);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe NativeTransfer<T> CreateBudgetedTransfer(
        scoped ReadOnlySpan<T> values,
        nuint byteLength,
        NativeMemoryBudget budget)
    {
        NativeMemoryAccounting.PrepareThread();
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        NativeBuilderControl<T> control = AcquireCore(
            buckets,
            byteLength,
            budget,
            buckets.NextOwnerId());
        Span<T> destination = new((void*)control.Pointer, values.Length);
        values.CopyTo(destination);
        NativeMemoryAccounting.RecordCopiedRange(values, destination);
        return control.PublishInstalled(values.Length, byteLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe NativeTransfer<T> CreateTransfer(int length, T value, NativeMemoryBudget? budget = null)
    {
        nuint byteLength = checked((nuint)length * (nuint)Unsafe.SizeOf<T>());
        if (budget is null)
        {
            NativeBuilderControl<T> fast = AcquireUnbudgetedDirectTransfer(byteLength, length, out long version);
            new Span<T>((void*)fast.Pointer, length).Fill(value);
            if (version != 1)
            {
                fast.PublishControlState(Active);
            }

            return NativeTransfer<T>.CreateAdmitted(fast, version);
        }

        return CreateBudgetedTransfer(length, byteLength, value, budget);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe NativeTransfer<T> CreateBudgetedTransfer(
        int length,
        nuint byteLength,
        T value,
        NativeMemoryBudget budget)
    {
        NativeMemoryAccounting.PrepareThread();
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        NativeBuilderControl<T> control = AcquireCore(
            buckets,
            byteLength,
            budget,
            buckets.NextOwnerId());
        new Span<T>((void*)control.Pointer, length).Fill(value);
        return control.PublishInstalled(length, byteLength);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativeTransfer<T> CreateUninitializedTransfer(int length, NativeMemoryBudget? budget = null)
    {
        nuint byteLength = checked((nuint)length * (nuint)Unsafe.SizeOf<T>());
        if (budget is null)
        {
            NativeBuilderControl<T> fast = AcquireUnbudgetedDirectTransfer(byteLength, length, out long version);
            if (version != 1)
            {
                fast.PublishControlState(Active);
            }

            return NativeTransfer<T>.CreateAdmitted(fast, version);
        }

        return CreateBudgetedUninitializedTransfer(length, byteLength, budget);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeTransfer<T> CreateBudgetedUninitializedTransfer(int length, nuint byteLength, NativeMemoryBudget budget)
    {
        NativeMemoryAccounting.PrepareThread();
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        NativeBuilderControl<T> control = AcquireCore(
            buckets,
            byteLength,
            budget,
            buckets.NextOwnerId());
        return control.PublishInstalled(length, byteLength);
    }

    internal NativeBlock Block => OwnedBlock;

    internal IntPtr Pointer => OwnedPointer;

    internal NativeTransfer<T> PublishInstalled(int length, nuint requestedBytes)
    {
        nuint ownedBytes = OwnedByteLength;
        int capacity = ownedBytes == requestedBytes ? length : ComputeElementCapacity(ownedBytes);
        PublishShape(length, capacity);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryParkFromDispose() => TryPark();

    private protected override bool TryHandOffForReuse() => TryPark();

    internal override NativeTransferStatistics CaptureSnapshot(long bindingVersion)
    {
        long first = Volatile.Read(ref _lifetimeFirstVersion);
        long derivedFieldBytes = sizeof(long) + Unsafe.SizeOf<NativeBlockSlot>();
        if (bindingVersion < first)
        {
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanPark(in NativeBlock block)
    {
        nuint parkLimit = NativeBuilderDepotForTest.Disabled ? LegacyParkLimitBytes : ParkLimitBytes;
        return block.ByteLength <= parkLimit
            && block.Budget?.TraceEnabled != true
            && !NativeMemoryTestHooks.FaultInjectionPending;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1816", Justification = "A control that cannot park disarms its acquisition-time finalizer after its storage returned.")]
    private protected override bool TryParkSharedPayload()
    {
        NativeBlock block = OwnedBlock;
        if (!CanPark(in block))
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryPark()
    {
        nuint byteLength = OwnedByteLength;
        nuint parkLimit = NativeBuilderDepotForTest.Disabled ? LegacyParkLimitBytes : ParkLimitBytes;
        NativeMemoryBudget? budget = OwnedBudget;
        if (byteLength > parkLimit
            || IsSharing
            || (budget is not null && budget.TraceEnabled)
            || NativeMemoryTestHooks.FaultInjectionPending)
        {
            return false;
        }

        int bucket = BucketOf(byteLength);
        ThreadBuckets buckets = t_buckets ?? GetOrCreateThreadBuckets();
        BucketStack stack = buckets.GetOrCreateStack(bucket);
        if (buckets.EnsureRoomForPush(bucket, stack, byteLength))
        {
            BecomeParkedFast(byteLength, budget);
            buckets.Push(stack, this, byteLength);
            AfterSharedHandOffForTest?.Invoke();
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BecomeParkedFast(nuint byteLength, NativeMemoryBudget? budget)
    {
        if (budget is not null && OwnedPointer != IntPtr.Zero)
        {
            budget.Release(byteLength, OwnedAllocationId, allocationOrdinal: 1);
        }

        CompleteParkStorageReturn(out IntPtr pointer, out long metricsEpoch);
        _spare.SetParked(pointer, byteLength, metricsEpoch);
        PublishControlState(Disposed);
    }

    internal static Action? AfterSharedHandOffForTest { get; set; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StartTrimmer()
    {
        if (Interlocked.Exchange(ref TrimState.TrimmerStarted, 1) == 0)
        {
            _ = new Trimmer();
        }
    }

    internal static void TrimShared(bool highLoad)
    {
        int previous = Interlocked.Increment(ref TrimState.Collections) - 1;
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

    private void DiscardSpare()
    {
        NativeBlockAllocator.Free(_spare.Value);
        _spare.Clear();
    }

    internal static (int Count, long Bytes) ParkedInCurrentEpochForTest(NativeThreadState thread) =>
        thread.GetTyped<ThreadBuckets>(ParkedSlot.Index)?.CurrentEpochForTest() ?? (0, 0);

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

    private void ReleaseSpareOfEndedThread()
    {
        if (_spare.Pointer != IntPtr.Zero)
        {
            NativeBlockAllocator.FreeOrKeep(_spare.Value);
        }

        _spare.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fits(nuint spareBytes, nuint byteLength, bool exactLength) =>
        exactLength
            ? spareBytes == byteLength
            : spareBytes >= byteLength && spareBytes <= Math.Max(byteLength * 4, SmallReuseBytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private NativeBlock TakeSpare(nuint byteLength, NativeMemoryBudget? budget, long ownerId, ref bool reserved)
    {
        IntPtr sparePtr = _spare.DetachPointer();
        if (sparePtr != IntPtr.Zero)
        {
            nuint spareBytes = _spare.ByteLength;
            long spareEpoch = _spare.MetricsEpoch;
            if (Fits(spareBytes, byteLength, exactLength: budget is not null)
                && spareEpoch == NativeMemoryAccounting.CurrentMetricsEpoch)
            {
                if (reserved)
                {
                    budget!.Commit(byteLength, ownerId, allocationOrdinal: 1);
                    reserved = false;
                }

                return new NativeBlock(sparePtr, spareBytes, spareEpoch, budget, ownerId);
            }

            NativeBlockAllocator.FreeOrKeep(new NativeBlock(sparePtr, spareBytes, spareEpoch));
        }

        return AllocateFreshForSpare(byteLength, budget, ownerId, ref reserved);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeBlock AllocateFreshForSpare(
        nuint byteLength,
        NativeMemoryBudget? budget,
        long ownerId,
        ref bool reserved)
    {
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

    private void BeginLifetime(in NativeBlock block, long ownerId)
    {
        long first = CurrentAuthorityVersion + 1;
        BeginReusedLifetime(in block, ownerId, first);
        Volatile.Write(ref _lifetimeFirstVersion, first);
        PublishControlState(Building);
    }

    private sealed class Magazine(int capacity)
    {
        internal NativeBuilderControl<T>?[] Items = new NativeBuilderControl<T>?[capacity];
        internal int Count;
        internal nuint Bytes;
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

    private sealed class BucketDepot(int bucket)
    {
        private const int MagazineLimit = 512;
        private const int DirectLimit = 1024;
        private readonly int _bucket = bucket;
        private readonly Lock _gate = new();
        private readonly int _magazineCapacity = MagazineCapacity(bucket);
        private readonly Magazine?[] _full = new Magazine?[MagazineLimit];
        private readonly Magazine?[] _empty = new Magazine?[MagazineLimit];
        private readonly NativeBuilderControl<T>?[]? _directItems =
            bucket >= DirectDepotFirstBucket ? new NativeBuilderControl<T>?[DirectLimit] : null;
        private readonly int[]? _directStamps =
            bucket >= DirectDepotFirstBucket ? new int[DirectLimit] : null;
        private int _fullCount;
        private int _emptyCount;
        private int _directCount;
        private int _epoch = NativeStorageReuse.SharedEpoch;

        internal bool HasFull => Volatile.Read(ref _fullCount) != 0;

        internal (int Count, long Bytes) CurrentEpochForTest()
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

                if (_directCount != 0 && _directItems is not null)
                {
                    (int directCount, long directBytes) = CountCurrentEpoch(_directItems.AsSpan(0, _directCount));
                    count += directCount;
                    bytes += directBytes;
                }

                return (count, bytes);
            }
        }

        internal NativeBuilderControl<T>? TryPopDirect(nuint byteLength, bool exactLength)
        {
            if (Volatile.Read(ref _directCount) == 0)
            {
                return null;
            }

            NativeBuilderControl<T>? found = null;
            nuint takenBytes = 0;
            lock (_gate)
            {
                DiscardIfStaleLocked();
                NativeBuilderControl<T>?[] items = _directItems!;
                int[] stamps = _directStamps!;
                for (int i = _directCount - 1; i >= 0; i--)
                {
                    NativeBuilderControl<T> candidate = items[i]!;
                    nuint bytes = candidate._spare.ByteLength;
                    if (!Fits(bytes, byteLength, exactLength))
                    {
                        continue;
                    }

                    int last = _directCount - 1;
                    items[i] = items[last];
                    stamps[i] = stamps[last];
                    items[last] = null;
                    Volatile.Write(ref _directCount, last);
                    takenBytes = bytes;
                    found = candidate;
                    break;
                }
            }

            if (found is not null)
            {
                Depot.ReleaseBytes(takenBytes);
            }

            return found;
        }

        internal bool TrySpill(ThreadBuckets owner, BucketStack stack)
        {
            if (stack.Count == 0
                || (Volatile.Read(ref _fullCount) == MagazineLimit
                    && Volatile.Read(ref _epoch) == NativeStorageReuse.SharedEpoch))
            {
                return false;
            }

            nuint stackBytes = stack.Bytes;
            if (!Depot.TryReserveBytes(_bucket, stackBytes))
            {
                return false;
            }

            bool spilled = false;
            try
            {
                lock (_gate)
                {
                    DiscardIfStaleLocked();
                    if (_fullCount == MagazineLimit)
                    {
                        return false;
                    }

                    Magazine magazine = _emptyCount != 0
                        ? _empty[--_emptyCount]!
                        : new Magazine(_magazineCapacity);
                    if (_emptyCount < MagazineLimit)
                    {
                        _empty[_emptyCount] = null;
                    }

                    stack.SwapOutTo(owner, magazine);
                    magazine.Stamp = Volatile.Read(ref TrimState.Collections);
                    _full[_fullCount] = magazine;
                    Volatile.Write(ref _fullCount, _fullCount + 1);
                    spilled = true;
                }
            }
            finally
            {
                if (!spilled)
                {
                    Depot.ReleaseBytes(stackBytes);
                }
            }

            if (Volatile.Read(ref TrimState.TrimmerStarted) == 0)
            {
                StartTrimmer();
            }

            return true;
        }

        internal bool TryRefill(ThreadBuckets owner, BucketStack stack)
        {
            nuint takenBytes;
            lock (_gate)
            {
                DiscardIfStaleLocked();
                if (_fullCount == 0)
                {
                    return false;
                }

                int last = _fullCount - 1;
                Magazine magazine = _full[last]!;
                _full[last] = null;
                Volatile.Write(ref _fullCount, last);
                takenBytes = magazine.Bytes;
                stack.SwapInFrom(owner, magazine);
                if (_emptyCount != MagazineLimit)
                {
                    _empty[_emptyCount++] = magazine;
                }
            }

            Depot.ReleaseBytes(takenBytes);
            return true;
        }

        internal NativeBuilderControl<T>? TryTakeOne(nuint byteLength, bool exactLength)
        {
            NativeBuilderControl<T>? found = null;
            nuint takenBytes = 0;
            lock (_gate)
            {
                DiscardIfStaleLocked();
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
                        takenBytes = bytes;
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

                        found = candidate;
                        break;
                    }

                    if (found is not null)
                    {
                        break;
                    }
                }
            }

            if (found is not null)
            {
                Depot.ReleaseBytes(takenBytes);
            }

            return found;
        }

        internal nuint EvictUpTo(nuint targetBytes)
        {
            if (Volatile.Read(ref _fullCount) == 0 && Volatile.Read(ref _directCount) == 0)
            {
                return 0;
            }

            Magazine?[]? evictedMags = null;
            int evictedMagCount = 0;
            NativeBuilderControl<T>?[]? evictedDirect = null;
            int evictedDirectCount = 0;
            nuint releasedBytes = 0;

            lock (_gate)
            {
                DiscardIfStaleLocked();
                while (evictedMagCount < _fullCount && releasedBytes < targetBytes)
                {
                    releasedBytes += _full[evictedMagCount]!.Bytes;
                    evictedMagCount++;
                }

                if (evictedMagCount != 0)
                {
                    evictedMags = _full[..evictedMagCount];
                    Array.Copy(_full, evictedMagCount, _full, 0, _fullCount - evictedMagCount);
                    Array.Clear(_full, _fullCount - evictedMagCount, evictedMagCount);
                    Volatile.Write(ref _fullCount, _fullCount - evictedMagCount);
                }

                if (releasedBytes < targetBytes && _directCount != 0 && _directItems is not null)
                {
                    while (evictedDirectCount < _directCount && releasedBytes < targetBytes)
                    {
                        releasedBytes += _directItems[evictedDirectCount]!._spare.ByteLength;
                        evictedDirectCount++;
                    }

                    if (evictedDirectCount != 0)
                    {
                        evictedDirect = _directItems[..evictedDirectCount];
                        int remaining = _directCount - evictedDirectCount;
                        if (remaining != 0)
                        {
                            Array.Copy(_directItems, evictedDirectCount, _directItems, 0, remaining);
                            Array.Copy(_directStamps!, evictedDirectCount, _directStamps!, 0, remaining);
                        }

                        Array.Clear(_directItems, remaining, evictedDirectCount);
                        Volatile.Write(ref _directCount, remaining);
                    }
                }
            }

            if (releasedBytes != 0)
            {
                Depot.ReleaseBytes(releasedBytes);
            }

            if (evictedMags is not null)
            {
                foreach (Magazine? magazine in evictedMags)
                {
                    magazine!.Discard();
                }
            }

            if (evictedDirect is not null)
            {
                foreach (NativeBuilderControl<T>? control in evictedDirect)
                {
                    control!.DiscardSpare();
                }
            }

            return releasedBytes;
        }

        internal void Trim(int previous, bool highLoad)
        {
            Magazine?[]? removed = null;
            int count = 0;
            NativeBuilderControl<T>?[]? removedDirect = null;
            int directRemovedCount = 0;
            nuint releasedBytes = 0;

            lock (_gate)
            {
                DiscardIfStaleLocked();
                while (count < _fullCount && (highLoad || _full[count]!.Stamp < previous))
                {
                    count++;
                }

                if (count != 0)
                {
                    removed = _full[..count];
                    Array.Copy(_full, count, _full, 0, _fullCount - count);
                    Array.Clear(_full, _fullCount - count, count);
                    foreach (Magazine? magazine in removed)
                    {
                        releasedBytes += magazine!.Bytes;
                    }

                    Volatile.Write(ref _fullCount, _fullCount - count);
                }

                if (_directCount != 0 && _directItems is not null && _directStamps is not null)
                {
                    while (directRemovedCount < _directCount && (highLoad || _directStamps[directRemovedCount] < previous))
                    {
                        releasedBytes += _directItems[directRemovedCount]!._spare.ByteLength;
                        directRemovedCount++;
                    }

                    if (directRemovedCount != 0)
                    {
                        removedDirect = _directItems[..directRemovedCount];
                        int remaining = _directCount - directRemovedCount;
                        if (remaining != 0)
                        {
                            Array.Copy(_directItems, directRemovedCount, _directItems, 0, remaining);
                            Array.Copy(_directStamps, directRemovedCount, _directStamps, 0, remaining);
                        }

                        Array.Clear(_directItems, remaining, directRemovedCount);
                        Volatile.Write(ref _directCount, remaining);
                    }
                }
            }

            if (releasedBytes != 0)
            {
                Depot.ReleaseBytes(releasedBytes);
            }

            if (removed is not null)
            {
                foreach (Magazine? magazine in removed)
                {
                    magazine!.Discard();
                }
            }

            if (removedDirect is not null)
            {
                foreach (NativeBuilderControl<T>? control in removedDirect)
                {
                    control!.DiscardSpare();
                }
            }
        }

        private void DiscardIfStaleLocked()
        {
            int epoch = NativeStorageReuse.SharedEpoch;
            if (_epoch == epoch)
            {
                return;
            }

            nuint released = 0;
            foreach (ref Magazine? magazine in _full.AsSpan(0, _fullCount))
            {
                released += magazine!.Bytes;
                magazine.Discard();
                magazine = null;
            }

            if (_directCount != 0 && _directItems is not null)
            {
                foreach (ref NativeBuilderControl<T>? control in _directItems.AsSpan(0, _directCount))
                {
                    released += control!._spare.ByteLength;
                    control.DiscardSpare();
                    control = null;
                }

                Volatile.Write(ref _directCount, 0);
            }

            _epoch = epoch;
            Volatile.Write(ref _fullCount, 0);
            if (released != 0)
            {
                Depot.ReleaseBytes(released);
            }
        }
    }

    private static class Depot
    {
        // Bounded to 512 MiB per element type with cross-bucket LRU eviction on overflow,
        // while Gen2 full collections and high-memory-load trims return idle storage.
        private const long LimitBytes = 512L * 1024 * 1024;
        private static readonly BucketDepot[] s_buckets = CreateBuckets();
        private static long s_totalBytes;

        private static BucketDepot[] CreateBuckets()
        {
            BucketDepot[] buckets = new BucketDepot[BucketCount];
            for (int i = 0; i < BucketCount; i++)
            {
                buckets[i] = new BucketDepot(i);
            }

            return buckets;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool HasFull(int bucket) => s_buckets[bucket].HasFull;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryReserveBytes(int activeBucket, nuint bytes)
        {
            if (bytes == 0)
            {
                return true;
            }

            long added = (long)bytes;
            long observed = Volatile.Read(ref s_totalBytes);
            while (observed + added <= LimitBytes)
            {
                long prev = Interlocked.CompareExchange(ref s_totalBytes, observed + added, observed);
                if (prev == observed)
                {
                    return true;
                }

                observed = prev;
            }

            return TryEvictAndReserveSlow(activeBucket, bytes);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryEvictAndReserveSlow(int activeBucket, nuint bytes)
        {
            long added = (long)bytes;
            if (added > LimitBytes)
            {
                return false;
            }

            nuint freed = 0;
            for (int i = BucketCount - 1; i >= 0 && freed < bytes; i--)
            {
                if (i == activeBucket)
                {
                    continue;
                }

                freed += s_buckets[i].EvictUpTo(bytes - freed);
            }

            long observed = Volatile.Read(ref s_totalBytes);
            while (observed + added <= LimitBytes)
            {
                long prev = Interlocked.CompareExchange(ref s_totalBytes, observed + added, observed);
                if (prev == observed)
                {
                    return true;
                }

                observed = prev;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ReleaseBytes(nuint bytes)
        {
            if (bytes != 0)
            {
                Interlocked.Add(ref s_totalBytes, -(long)bytes);
            }
        }

        internal static NativeBuilderControl<T>? TryPopDirect(int bucket, nuint byteLength, bool exactLength) =>
            s_buckets[bucket].TryPopDirect(byteLength, exactLength);

        internal static bool TrySpill(int bucket, ThreadBuckets owner, BucketStack stack) =>
            s_buckets[bucket].TrySpill(owner, stack);

        internal static bool TryRefill(int bucket, ThreadBuckets owner, BucketStack stack) =>
            s_buckets[bucket].TryRefill(owner, stack);

        internal static NativeBuilderControl<T>? TryTakeOne(int bucket, nuint byteLength, bool exactLength) =>
            s_buckets[bucket].TryTakeOne(byteLength, exactLength);

        internal static void Trim(int previous, bool highLoad)
        {
            foreach (BucketDepot depot in s_buckets)
            {
                depot.Trim(previous, highLoad);
            }
        }

        internal static (int Count, long Bytes) CurrentEpochForTest()
        {
            int count = 0;
            long bytes = 0;
            foreach (BucketDepot depot in s_buckets)
            {
                (int bCount, long bBytes) = depot.CurrentEpochForTest();
                count += bCount;
                bytes += bBytes;
            }

            return (count, bytes);
        }
    }

    private sealed class ThreadBuckets(NativeThreadState thread) : INativeThreadStorage
    {
        internal readonly NativeThreadState Thread = thread;
        private readonly BucketStack?[] _stacks = new BucketStack?[BucketCount];
        private long _nextOwnerId;
        private long _ownerIdEnd;
        private int _mruBucket = -1;
        private BucketStack? _mruStack;
        internal nuint TotalBytes;
        private int _epoch = thread.ReuseEpoch;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long NextOwnerId()
        {
            long next = _nextOwnerId;
            if (next != _ownerIdEnd)
            {
                _nextOwnerId = next + 1;
                return next;
            }

            return ClaimOwnerIdRange();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private long ClaimOwnerIdRange()
        {
            (long first, long end) = NativeOwnerIdentity.ClaimRange();
            _nextOwnerId = first + 1;
            _ownerIdEnd = end;
            return first;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BucketStack? TryGetStack(int bucket)
        {
            if (_epoch != Thread.ReuseEpoch)
            {
                DiscardAllStaleEpoch();
                return null;
            }

            if (bucket == _mruBucket)
            {
                return _mruStack;
            }

            BucketStack? stack = _stacks[bucket];
            if (stack is not null)
            {
                _mruBucket = bucket;
                _mruStack = stack;
            }

            return stack;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal BucketStack GetOrCreateStack(int bucket)
        {
            if (_epoch != Thread.ReuseEpoch)
            {
                DiscardAllStaleEpoch();
            }
            else if (bucket == _mruBucket)
            {
                return _mruStack!;
            }

            BucketStack stack = _stacks[bucket] ?? CreateStack(bucket);
            _mruBucket = bucket;
            _mruStack = stack;
            return stack;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private BucketStack CreateStack(int bucket)
        {
            BucketStack stack = new(MagazineCapacity(bucket), allowHysteresis: bucket <= HysteresisMaxBucket);
            _stacks[bucket] = stack;
            return stack;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool EnsureRoomForPush(int bucket, BucketStack stack, nuint bytes)
        {
            if (NativeBuilderDepotForTest.Disabled)
            {
                return (uint)stack.Count < (uint)stack.Capacity
                    && TotalBytes + bytes <= LegacyParkLimitBytes;
            }

            if ((uint)stack.Count < (uint)stack.Capacity)
            {
                return true;
            }

            return SpillFullStack(bucket, stack);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool SpillFullStack(int bucket, BucketStack stack) =>
            stack.TrySwapToEmptyPrevious()
            || (Depot.TrySpill(bucket, this, stack) && (uint)stack.Count < (uint)stack.Capacity);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Push(BucketStack stack, NativeBuilderControl<T> control, nuint bytes)
        {
            stack.Push(control, bytes);
            TotalBytes += bytes;
        }

        internal (int Count, long Bytes) CurrentEpochForTest()
        {
            int count = 0;
            long bytes = 0;
            foreach (BucketStack? stack in _stacks)
            {
                if (stack is not null)
                {
                    (int sCount, long sBytes) = stack.CurrentEpochForTest();
                    count += sCount;
                    bytes += sBytes;
                }
            }

            return (count, bytes);
        }

        public void ReleaseStorageOfEndedThread()
        {
            foreach (BucketStack? stack in _stacks)
            {
                stack?.ReleaseStorageOfEndedThread();
            }

            _mruBucket = -1;
            _mruStack = null;
            TotalBytes = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DiscardAllStaleEpoch()
        {
            foreach (BucketStack? stack in _stacks)
            {
                stack?.DiscardAll();
            }

            _mruBucket = -1;
            _mruStack = null;
            TotalBytes = 0;
            _epoch = Thread.ReuseEpoch;
        }
    }

    private sealed class BucketStack(int capacity, bool allowHysteresis)
    {
        internal readonly int Capacity = capacity;
        private readonly bool _allowHysteresis = allowHysteresis;
        private NativeBuilderControl<T>?[] _items = new NativeBuilderControl<T>?[capacity];
        // Bonwick & Adams two-magazine hysteresis for <= 32 KiB buckets: allocated only
        // after a thread has refilled from the depot and later needs an empty alternate
        // magazine, so pure consumer threads still spill their first full magazine immediately.
        private NativeBuilderControl<T>?[]? _previousItems;
        private int _previousCount;
        private nuint _previousBytes;
        private nuint _bytes;
        private bool _refilledOnce;

        internal int Count;

        internal nuint Bytes => _bytes;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Push(NativeBuilderControl<T> control, nuint bytes)
        {
            _items[Count++] = control;
            _bytes += bytes;
        }

        internal bool TrySwapToEmptyPrevious()
        {
            if (!_allowHysteresis || !_refilledOnce)
            {
                return false;
            }

            if (_previousItems is null)
            {
                _previousItems = new NativeBuilderControl<T>?[Capacity];
                _previousCount = 0;
                _previousBytes = 0;
            }

            if (_previousCount != 0)
            {
                return false;
            }

            (_items, _previousItems) = (_previousItems, _items);
            _previousCount = Count;
            _previousBytes = _bytes;
            Count = 0;
            _bytes = 0;
            return true;
        }

        internal void SwapOutTo(ThreadBuckets owner, Magazine magazine)
        {
            owner.TotalBytes -= _bytes;
            (magazine.Items, _items) = (_items, magazine.Items);
            magazine.Count = Count;
            magazine.Bytes = _bytes;
            Count = 0;
            _bytes = 0;
        }

        internal void SwapInFrom(ThreadBuckets owner, Magazine magazine)
        {
            (_items, magazine.Items) = (magazine.Items, _items);
            Count = magazine.Count;
            _bytes = magazine.Bytes;
            owner.TotalBytes += _bytes;
            magazine.Count = 0;
            magazine.Bytes = 0;
            _refilledOnce = true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NativeBuilderControl<T>? TakeCurrent(ThreadBuckets owner, nuint byteLength, bool exactLength)
        {
            int top = Count - 1;
            NativeBuilderControl<T> control = _items[top]!;
            nuint bytes = control._spare.ByteLength;
            if (!Fits(bytes, byteLength, exactLength))
            {
                return TakeSearched(owner, byteLength, exactLength);
            }

            _items[top] = null;
            Count = top;
            _bytes -= bytes;
            owner.TotalBytes -= bytes;
            if (top == 0 && _previousCount != 0)
            {
                PromotePrevious();
            }

            return control;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void PromotePrevious()
        {
            (_items, _previousItems!) = (_previousItems!, _items);
            Count = _previousCount;
            _bytes = _previousBytes;
            _previousCount = 0;
            _previousBytes = 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NativeBuilderControl<T>? TakeSearched(ThreadBuckets owner, nuint byteLength, bool exactLength)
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
                if (_previousCount != 0)
                {
                    for (int prevCandidate = _previousCount - 1; prevCandidate >= 0; prevCandidate--)
                    {
                        if (Fits(_previousItems![prevCandidate]!._spare.ByteLength, byteLength, exactLength))
                        {
                            NativeBuilderControl<T> fromPrev = _previousItems[prevCandidate]!;
                            _previousItems[prevCandidate] = _previousItems[--_previousCount];
                            _previousItems[_previousCount] = null;
                            nuint prevBytes = fromPrev._spare.ByteLength;
                            _previousBytes -= prevBytes;
                            owner.TotalBytes -= prevBytes;
                            return fromPrev;
                        }
                    }
                }

                if (Count < Capacity)
                {
                    return null;
                }

                index = Count - 1;
            }

            NativeBuilderControl<T> control = _items[index]!;
            _items[index] = _items[--Count];
            _items[Count] = null;
            nuint removedBytes = control._spare.ByteLength;
            _bytes -= removedBytes;
            owner.TotalBytes -= removedBytes;
            if (Count == 0 && _previousCount != 0)
            {
                PromotePrevious();
            }

            return control;
        }

        internal (int Count, long Bytes) CurrentEpochForTest()
        {
            (int c1, long b1) = CountCurrentEpoch(_items.AsSpan(0, Count));
            if (_previousCount == 0 || _previousItems is null)
            {
                return (c1, b1);
            }

            (int c2, long b2) = CountCurrentEpoch(_previousItems.AsSpan(0, _previousCount));
            return (c1 + c2, b1 + b2);
        }

        internal void ReleaseStorageOfEndedThread()
        {
            foreach (ref readonly NativeBuilderControl<T>? control in _items.AsSpan(0, Count))
            {
                control!.ReleaseSpareOfEndedThread();
            }

            Array.Clear(_items, 0, Count);
            Count = 0;
            _bytes = 0;

            if (_previousCount != 0 && _previousItems is not null)
            {
                foreach (ref readonly NativeBuilderControl<T>? control in _previousItems.AsSpan(0, _previousCount))
                {
                    control!.ReleaseSpareOfEndedThread();
                }

                Array.Clear(_previousItems, 0, _previousCount);
                _previousCount = 0;
                _previousBytes = 0;
            }
        }

        internal void DiscardAll()
        {
            foreach (ref readonly NativeBuilderControl<T>? control in _items.AsSpan(0, Count))
            {
                control!.DiscardSpare();
            }

            Array.Clear(_items, 0, Count);
            Count = 0;
            _bytes = 0;

            if (_previousCount != 0 && _previousItems is not null)
            {
                foreach (ref readonly NativeBuilderControl<T>? control in _previousItems.AsSpan(0, _previousCount))
                {
                    control!.DiscardSpare();
                }

                Array.Clear(_previousItems, 0, _previousCount);
                _previousCount = 0;
                _previousBytes = 0;
            }
        }
    }

    /// <summary>Returns an abandoned builder's unpublished block or a parked spare block.</summary>
    /// <remarks>The base finalizer then sees a returned control; published transfers keep its path.</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "MA0055", Justification = "Emergency native-memory cleanup supplements mandatory deterministic disposal.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An emergency finalizer must never let cleanup exceptions terminate the process.")]
    ~NativeBuilderControl()
    {
        if (_spare.Pointer != IntPtr.Zero)
        {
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
