using System.Reflection;
using System.Runtime.InteropServices;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class RuntimeLifecycleTests
{
    [Fact]
    public void EmptyAndPreallocatedPoolsExposeTypedLeases()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> lazy = new();
        ConcurrentPooled<int> empty = lazy.Rent(0, static writer => writer.Fill(default!));
        Assert.Equal(0, empty.Length);
        Assert.Equal(0, empty.Capacity);
        empty.Dispose();
        lazy.Dispose();

        NativeConcurrentPool<int> preallocated = new(preLease: 8, returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<int> lease = preallocated.Rent(3, static writer => writer.Fill(default!));
        Assert.Equal(3, lease.Length);
        Assert.Equal(8, lease.Capacity);
        lease.Dispose();
        preallocated.Dispose();

        NativeMemoryTestMetrics metrics = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(1, metrics.AllocationCount);
        Assert.Equal(0, metrics.ZeroedAllocationCount);
        Assert.Equal(1, metrics.FreeCount);
        Assert.Equal(0, metrics.ReusedNativeSegmentCount);
    }

    [Fact]
    public void PoolPublishesOnlyACompletelyInitializedLease()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.Write(17);
                    writer.Write(19);
                }));
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);

        ConcurrentPooled<int> lease = pool.Rent(
            4,
            static writer =>
            {
                writer.Write(1);
                writer.Write(2);
                writer.Write(3);
                writer.Write(4);
            });
        Assert.Equal(1, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(4, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().ZeroedAllocationCount);

        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void SequentialWriterPublishesOnlyItsCompleteValueRange()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 6,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        ConcurrentPooled<int> lease = pool.Rent(
            6,
            static writer =>
            {
                NativeSequentialLeaseWriter<int> range =
                    writer.BeginSequentialRange(0, 6);
                range.Write(1);
                range.Write(stackalloc int[] { 2, 3, 4 });
                range.Fill(2, 5);
                Assert.Equal(1, range.ReadWritten(0));
                Assert.Equal(5, range.ReadWritten(5));
                range.Complete();
            });

        Assert.Equal(1, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(2, lease.Read(__namIndexedView => __namIndexedView[1]));
        Assert.Equal(3, lease.Read(__namIndexedView => __namIndexedView[2]));
        Assert.Equal(4, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(5, lease.Read(__namIndexedView => __namIndexedView[4]));
        Assert.Equal(5, lease.Read(__namIndexedView => __namIndexedView[5]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void SequentialWriterRejectsIncompleteAndExcessWrites()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    NativeSequentialLeaseWriter<int> range =
                        writer.BeginSequentialRange(0, 4);
                    try
                    {
                        _ = range.ReadWritten(0);
                        throw new InvalidDataException(
                            "The writer exposed an unwritten value.");
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    range.Write(1);
                }));
        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    NativeSequentialLeaseWriter<int> range =
                        writer.BeginSequentialRange(0, 2);
                    range.Write(stackalloc int[] { 1, 2 });
                    range.Write(3);
                }));
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);

        pool.Dispose();
    }

    [Fact]
    public void SequentialWriterRejectsGapsAndRewritesInitializedRanges()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    _ = writer.BeginSequentialRange(1, 2);
                    writer.Fill(0);
                }));

        ConcurrentPooled<int> lease = pool.Rent(
            4,
            static writer =>
            {
                NativeSequentialLeaseWriter<int> initial =
                    writer.BeginSequentialRange(0, 4);
                initial.Fill(7);
                initial.Complete();

                NativeSequentialLeaseWriter<int> replacement =
                    writer.BeginSequentialRange(1, 2);
                replacement.Write(stackalloc int[] { 11, 13 });
                replacement.Complete();
            });

        Assert.Equal(7, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[1]));
        Assert.Equal(13, lease.Read(__namIndexedView => __namIndexedView[2]));
        Assert.Equal(7, lease.Read(__namIndexedView => __namIndexedView[3]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void InitializedValueSpanSupportsCheckedBulkRewrite()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 5,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        ConcurrentPooled<int> lease = pool.Rent(
            5,
            static writer =>
            {
                writer.Fill(3);
                Span<int> initialized =
                    writer.RewriteInitializedSpan(1, 3);
                initialized[0] = 5;
                initialized[1] = 7;
                initialized[2] = 11;
            });

        Assert.Equal(3, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(5, lease.Read(__namIndexedView => __namIndexedView[1]));
        Assert.Equal(7, lease.Read(__namIndexedView => __namIndexedView[2]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(3, lease.Read(__namIndexedView => __namIndexedView[4]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void InitializedValueSpanRejectsUnwrittenAndReferenceStorage()
    {
        NativeConcurrentPool<int> values = new(
            preLease: 2,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Assert.Throws<InvalidOperationException>(
            () => values.Rent(
                2,
                static writer =>
                {
                    writer.Write(1);
                    _ = writer.RewriteInitializedSpan(0, 2);
                }));
        Assert.Equal(0, values.CurrentAllocationRecordCountForTest);
        values.Dispose();

        NativeConcurrentPool<object> references = new(
            preLease: 2,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Assert.Throws<NotSupportedException>(
            () => references.Rent(
                2,
                static writer =>
                {
                    writer.Fill(new object());
                    _ = writer.RewriteInitializedSpan(0, 2);
                }));
        Assert.Equal(0, references.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, references.CurrentReferenceRootCountForTest);
        references.Dispose();
    }

    [Fact]
    public void FailedSequentialReferenceWriteRemovesEveryRoot()
    {
        NativeConcurrentPool<object> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        object first = new();
        object second = new();

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                writer =>
                {
                    NativeSequentialLeaseWriter<object> range =
                        writer.BeginSequentialRange(0, 4);
                    range.Write(first);
                    range.Write(second);
                    throw new InvalidOperationException(
                        "Stop the test initializer.");
                }));

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.CurrentReferenceRootCountForTest);
        pool.Dispose();
    }

    [Fact]
    public void InitializerReadsAndReplacesOnlyItsInitializedPrefix()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 6,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        ConcurrentPooled<int> lease = pool.Rent(
            6,
            static writer =>
            {
                writer.WriteAt(0, 3);
                writer.WriteAt(
                    0,
                    writer.ReadInitialized(0) + 4);
                writer.Fill(1, 3, 11);
                writer.WriteAt(
                    2,
                    writer.ReadInitialized(1)
                    + writer.ReadInitialized(2));
                writer.WriteAt(4, 29);
                writer.Fill(5, 1, 31);
            });

        Assert.Equal(7, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[1]));
        Assert.Equal(22, lease.Read(__namIndexedView => __namIndexedView[2]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(29, lease.Read(__namIndexedView => __namIndexedView[4]));
        Assert.Equal(31, lease.Read(__namIndexedView => __namIndexedView[5]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void InitializerRejectsDirtyReadsAndUninitializedGaps()
    {
        NativeConcurrentPool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<int> dirty = pool.Rent(
            4,
            static writer => writer.Fill(91));
        dirty.Dispose();

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    _ = writer.ReadInitialized(0);
                    writer.Fill(0);
                }));
        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.WriteAt(1, 7);
                    writer.Fill(0);
                }));
        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.Fill(1, 1, 7);
                    writer.Fill(0);
                }));
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);

        ConcurrentPooled<int> valid = pool.Rent(
            4,
            static writer =>
            {
                writer.Write(1);
                writer.Write(2);
                writer.Write(3);
                writer.Write(4);
            });
        Assert.Equal(1, valid.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(4, valid.Read(__namIndexedView => __namIndexedView[3]));
        valid.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void FailedReferenceReplacementRemovesAllInitializerRoots()
    {
        NativeConcurrentPool<object> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        object first = new();
        object replacement = new();

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                writer =>
                {
                    writer.Write(first);
                    writer.WriteAt(0, replacement);
                    Assert.Same(
                        replacement,
                        writer.ReadInitialized(0));
                    writer.Fill(1, 2, first);
                    throw new InvalidOperationException(
                        "Stop the test initializer.");
                }));

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.CurrentReferenceRootCountForTest);
        ConcurrentPooled<object> valid = pool.Rent(
            4,
            writer =>
            {
                writer.Write(replacement);
                writer.Fill(1, 3, first);
            });
        Assert.Same(replacement, valid.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Same(first, valid.Read(__namIndexedView => __namIndexedView[3]));
        valid.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void FailedReferenceInitializationRemovesEveryPublishedRoot()
    {
        NativeConcurrentPool<object> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        object marker = new();

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                writer =>
                {
                    writer.Write(marker);
                    writer.Write(new object());
                    throw new InvalidOperationException(
                        "Stop the test initializer.");
                }));

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.CurrentReferenceRootCountForTest);

        ConcurrentPooled<object> lease = pool.Rent(
            4,
            static writer => writer.Fill(null!));
        Assert.Null(lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Null(lease.Read(__namIndexedView => __namIndexedView[3]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void DelayedPoolActivationIsAllocationFreeAndPublishesTheReservedGeneration()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (int preLease in new[] { 0, 8 })
            {
                NativeMemoryTestHooks.Reset();
                NativeConcurrentPool<int> pool = new(
                    preLease,
                    policy,
                    doNotLeaseOnDeclaration: true);
                NativeMemoryTestMetrics before = NativeMemoryTestHooks.Snapshot();

                Assert.Equal(NativeOwnerLifecycle.Unleased, pool.CurrentLifecycle);
                NativeAllocationStateException rentBeforeActivation = Assert.Throws<NativeAllocationStateException>(() => pool.Rent(1, static writer => writer.Fill(default!)));
                Assert.Equal(NativeOwnerLifecycle.Unleased, rentBeforeActivation.CurrentLifecycle);
                NativeAllocationStateException nativeReturnBeforeActivation = Assert.Throws<NativeAllocationStateException>(pool.ReturnMemoryToNativeMemory);
                NativeAllocationStateException garbageReturnBeforeActivation = Assert.Throws<NativeAllocationStateException>(pool.ReturnMemoryToGarbageCollector);
                Assert.Equal(NativeOwnerLifecycle.Unleased, nativeReturnBeforeActivation.CurrentLifecycle);
                Assert.Equal(NativeOwnerLifecycle.Unleased, garbageReturnBeforeActivation.CurrentLifecycle);
                Assert.Throws<NativeAllocationStateException>(pool.ReleaseLeasesToNativeMemory);
                Assert.Throws<NativeAllocationStateException>(pool.ReleaseLeasesToGarbageCollector);
                Assert.Throws<NativeAllocationStateException>(() => _ = pool.BeginScope());
                Assert.Equal((nuint)0, pool.TrimRetainedMemory());
                Assert.Equal((nuint)0, pool.TrimRetainedMemoryByBytes(1));
                Assert.Equal((nuint)0, pool.TrimRetainedMemoryByLeaseSize(1));
                Assert.Equal(before.AllocationCount, NativeMemoryTestHooks.Snapshot().AllocationCount);

                pool.LeaseFromMemory();
                Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
                ConcurrentPooled<int> values = pool.Rent(preLease == 0 ? 0 : 3, static writer => writer.Fill(default!));
                Assert.Equal(preLease == 0 ? 0 : preLease, values.Capacity);
                values.Dispose();
                Assert.Throws<NativeAllocationStateException>(pool.LeaseFromMemory);
                if (policy == NativeMemoryReturn.Free)
                {
                    pool.ReturnMemoryToNativeMemory();
                }
                else
                {
                    pool.ReturnMemoryToGarbageCollector();
                }

                Assert.Equal(NativeOwnerLifecycle.Returned, pool.CurrentLifecycle);
                pool.LeaseFromMemory();
                ConcurrentPooled<int> next = pool.Rent(0, static writer => writer.Fill(default!));
                next.Dispose();
                pool.Dispose();
            }
        }
    }

    [Fact]
    public void DisposingUnleasedPoolAndArenaIsTerminalAndAllocationFree()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 8, doNotLeaseOnDeclaration: true);
        NativeConcurrentArena arena = new(preAllocateBytes: 64, doNotLeaseOnDeclaration: true);
        NativeMemoryTestMetrics before = NativeMemoryTestHooks.Snapshot();

        pool.Dispose();
        arena.Dispose();

        Assert.Equal(NativeOwnerLifecycle.Disposed, pool.CurrentLifecycle);
        Assert.Equal(NativeOwnerLifecycle.Disposed, arena.CurrentLifecycle);
        Assert.Equal(before.AllocationCount, NativeMemoryTestHooks.Snapshot().AllocationCount);
        Assert.Throws<NativeAllocationDisposedException>(() => pool.LeaseFromMemory());
        Assert.Throws<NativeAllocationDisposedException>(() => arena.LeaseFromMemory());
    }

    [Fact]
    public void DelayedPoolActivationFailuresRemainUnleasedAndRetryAtomically()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 4, doNotLeaseOnDeclaration: true);
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException poolFailure = Assert.Throws<NativeAllocationFailedException>(pool.LeaseFromMemory);
        Assert.Equal(NativeOwnerLifecycle.Unleased, poolFailure.CurrentLifecycle);
        Assert.Equal(NativeOwnerLifecycle.Unleased, pool.CurrentLifecycle);
        pool.LeaseFromMemory();
        ConcurrentPooled<int> poolLease = pool.Rent(1, static writer => writer.Fill(default!));
        poolLease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void ConcurrentInitialActivationPublishesExactlyOneGeneration()
    {
        NativeConcurrentPool<int> pool = new(doNotLeaseOnDeclaration: true);
        int poolSuccesses = 0;
        int poolFailures = 0;
        Parallel.For(0, 16, _ =>
        {
            try
            {
                pool.LeaseFromMemory();
                Interlocked.Increment(ref poolSuccesses);
            }
            catch (NativeAllocationStateException)
            {
                Interlocked.Increment(ref poolFailures);
            }
        });

        Assert.Equal(1, poolSuccesses);
        Assert.Equal(15, poolFailures);
        pool.Dispose();

    }

    [Fact]
    public void PoolGrowthAndSmallestSlabReuseWorkWithoutManagedBackingArrays()
    {
        NativeConcurrentPool<int> pool = new(preLease: 4);
        ConcurrentPooled<int> first = pool.Rent(4, static writer => writer.Fill(default!));
        ConcurrentPooled<int> second = pool.Rent(9, static writer => writer.Fill(default!));
        Assert.Equal(4, first.Capacity);
        Assert.True(second.Capacity >= 9);
        Assert.Equal(0, second.Read(__namIndexedView => __namIndexedView[0]));

        first.Access(static span => span.Fill(17));
        first.Dispose();
        second.Dispose();

        ConcurrentPooled<int> reused = pool.Rent(3, static writer => writer.Fill(default!));
        Assert.Equal(4, reused.Capacity);
        Assert.Equal(0, reused.Read(static span => span[0]));
        reused.Dispose();
        Assert.True(NativeMemoryDiagnostics.Snapshot().ReusedNativeSegmentCount > 0);
        pool.Dispose();
    }

    [Fact]
    public void ReusedSlabsAreZeroedForShortAndLongLogicalRanges()
    {
        NativeConcurrentPool<int> pool = new(preLease: 8);
        ConcurrentPooled<int> longLease = pool.Rent(8, static writer => writer.Fill(default!));
        longLease.Access(static span => span.Fill(99));
        longLease.Dispose();

        ConcurrentPooled<int> shortLease = pool.Rent(2, static writer => writer.Fill(default!));
        Assert.Equal(0, shortLease.Read(static span => span[0]));
        Assert.Equal(0, shortLease.Read(static span => span[1]));
        shortLease.Dispose();

        ConcurrentPooled<int> longAgain = pool.Rent(8, static writer => writer.Fill(default!));
        Assert.Equal(0, longAgain.Read(static span =>
        {
            for (int index = 0; index < span.Length; index++)
            {
                if (span[index] != 0)
                {
                    return 1;
                }
            }

            return 0;
        }));
        longAgain.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void NativeMemoryReturnInvalidatesOldHandlesFreesImmediatelyAndAllowsNewGeneration()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 4, returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<int> oldLease = pool.Rent(1, static writer => writer.Fill(default!));
        oldLease.Access(__namIndexedView => __namIndexedView[0] = 12);

        ConcurrentPooled<int> copy = oldLease;
        Assert.Throws<NativeAllocationInUseException>(pool.ReturnMemoryToNativeMemory);
        oldLease.Dispose();

        pool.ReturnMemoryToNativeMemory();
        long freeAfterReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
        Assert.True(freeAfterReturn >= 1);
        Assert.IsAssignableFrom<NativeAllocationException>(CaptureStale(copy));

        pool.LeaseFromMemory();
        ConcurrentPooled<int> newLease = pool.Rent(1, static writer => writer.Fill(default!));
        Assert.Equal(0, newLease.Read(__namIndexedView => __namIndexedView[0]));
        newLease.Dispose();
        pool.Dispose();
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= freeAfterReturn + 1);
    }

    [Fact]
    public void GarbageCollectorReturnDetachesPhysicalCleanupUntilGenerationOwnerFinalizes()
    {
        NativeMemoryTestHooks.Reset();
        DetachOneGeneration();

        NativeMemoryTestMetrics detached = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(0, detached.FreeCount);
        Assert.Equal(1, detached.DetachedGenerationCount);

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= 1);
    }

    [Fact]
    public void LeaseFromMemoryDoesNotReviveOldValuesAndDisposeIsPermanent()
    {
        NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> oldLease = pool.Rent(1, static writer => writer.Fill(default!));
        ConcurrentPooled<int> copy = oldLease;
        Assert.Throws<NativeAllocationInUseException>(pool.ReturnMemoryToGarbageCollector);
        oldLease.Dispose();
        pool.ReturnMemoryToGarbageCollector();
        pool.LeaseFromMemory();
        ConcurrentPooled<int> newLease = pool.Rent(1, static writer => writer.Fill(default!));
        Assert.Equal(0, newLease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.IsAssignableFrom<NativeAllocationException>(CaptureStale(copy));
        newLease.Dispose();

        pool.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(pool.LeaseFromMemory);
        oldLease.Dispose();
    }

    [Fact]
    public void ConcurrentReLeasePublishesExactlyOneGeneration()
    {
        NativeConcurrentPool<int> pool = new(preLease: 2);
        pool.ReturnMemoryToNativeMemory();
        int successes = 0;
        int stateFailures = 0;

        Parallel.For(0, 16, _ =>
        {
            try
            {
                pool.LeaseFromMemory();
                Interlocked.Increment(ref successes);
            }
            catch (NativeAllocationStateException)
            {
                Interlocked.Increment(ref stateFailures);
            }
        });

        Assert.Equal(1, successes);
        Assert.Equal(15, stateFailures);
        pool.Dispose();
    }

    [Fact]
    public void RegionLeasesMixedTypesAndReclaimsAllSegmentsTogether()
    {
        NativeMemoryTestHooks.Reset();
        using NativeRegion region = new(preAllocateBytes: 16, returnMemoryOnDispose: NativeMemoryReturn.Free);
        Local<byte> bytes = region.Lease<byte>(3, static writer => writer.Fill(default!));
        Local<long> longs = region.Lease<long>(2, static writer => writer.Fill(default!));
        bytes.Access(static span =>
        {
            span[0] = 3;
            span[1] = 4;
            span[2] = 5;
        });
        Assert.Equal(12, bytes.Read(static span => span[0] + span[1] + span[2]));
        longs.Access(static span =>
        {
            span[0] = 40;
            span[1] = 2;
        });
        Assert.Equal(42, longs.Read(static span => span[0] + span[1]));
        region.Dispose();
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= 1);
        Assert.IsType<NativeAllocationDisposedException>(CaptureDisposed(bytes));
    }

    [Fact]
    public void RegionGrowthAndGarbageCollectorCleanupUseOneLifetimeGate()
    {
        NativeMemoryTestHooks.Reset();
        NativeRegion region = new(preAllocateBytes: 1, returnMemoryOnDispose: NativeMemoryReturn.Reuse);
        // Occupy this thread's region reuse slot and the regions kept behind
        // it, so the grown region is not kept for the next region.
        OccupyRegionReuse(NativeReuseStack<NativeRegionKernel>.MaxCount + 1);
        Local<long> first = region.Lease<long>(32, static writer => writer.Fill(default!));
        first.Access(static span => span[0] = 8);
        long freesBefore = NativeMemoryTestHooks.Snapshot().FreeCount;
        region.Dispose();
        Assert.IsType<NativeAllocationDisposedException>(CaptureDisposed(first));
        // A region its thread cannot keep frees its storage on disposal;
        // nothing is left for finalization.
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freesBefore);
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedGenerationCount);
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedNativeBytes);
    }

    // Nested regions disposed innermost first fill the slot, then the regions
    // kept behind it.
    private static void OccupyRegionReuse(int depth)
    {
        NativeRegion region = new(preAllocateBytes: 64);
        if (depth > 1)
        {
            OccupyRegionReuse(depth - 1);
        }

        region.Dispose();
    }

    [Fact]
    public void RegionUsingCleanupRunsOnFallthroughReturnAndException()
    {
        NativeMemoryTestHooks.Reset();
        long freeBefore = NativeMemoryTestHooks.Snapshot().FreeCount;
        RegionFallthrough();
        RegionReturn();
        RegionGoto();
        RegionLoop();
        try
        {
            RegionThrow();
        }
        catch (InvalidOperationException)
        {
        }

        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= freeBefore + 5);
    }

    [Fact]
    public void DetachedOldGenerationIsReclaimedWhileAReLeasedGenerationRemainsActive()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<long> pool = new(preLease: 4);
        long detachedAfterReturn =
            DetachOldGenerationAndReleaseHandle(pool);
        pool.LeaseFromMemory();
        ConcurrentPooled<long> currentLease = pool.Rent(4, static writer => writer.Fill(default!));
        Assert.Equal(0, currentLease.Read(__namIndexedView => __namIndexedView[0]));

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        Assert.True(NativeMemoryTestHooks.Snapshot().DetachedNativeBytes < detachedAfterReturn);
        Assert.Equal(0, currentLease.Read(__namIndexedView => __namIndexedView[0]));
        currentLease.Dispose();
        pool.Dispose();
    }

    private static long DetachOldGenerationAndReleaseHandle(
        NativeConcurrentPool<long> pool)
    {
        ConcurrentPooled<long> lease = pool.Rent(
            4,
            static writer => writer.Fill(default!));
        lease.Access(static span => span.Fill(41));
        lease.Dispose();
        pool.ReturnMemoryToGarbageCollector();
        long detachedBytes =
            NativeMemoryTestHooks.Snapshot().DetachedNativeBytes;
        return detachedBytes;
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void CallbackExceptionsReleaseTheOperationToken()
    {
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        Exception? callbackException = null;
        try
        {
            lease.Access(static _ => throw new InvalidOperationException("callback"));
        }
        catch (Exception exception)
        {
            callbackException = exception;
        }

        Assert.IsType<InvalidOperationException>(callbackException);
        lease.Dispose();
        pool.ReturnMemoryToNativeMemory();
        pool.Dispose();
    }

    [Fact]
    public void ArgumentValidationOccursBeforeCopyOperationEntry()
    {
        NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 0));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 1));
        Assert.IsType<ArgumentOutOfRangeException>(CaptureArgumentFailure(lease, 2));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void ZeroLengthLeasesStillCarryGenerationIdentity()
    {
        NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> lease = pool.Rent(0, static writer => writer.Fill(default!));
        Assert.Equal(0, lease.Read(static span => span.Length));
        ConcurrentPooled<int> copy = lease;
        lease.Dispose();
        pool.ReturnMemoryToNativeMemory();
        Assert.IsAssignableFrom<NativeAllocationException>(CaptureStale(copy));
        pool.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void InvalidPoliciesAndLengthsDoNotCreateOwners()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeConcurrentPool<int>(returnMemoryOnDispose: (NativeMemoryReturn)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeRegion(returnMemoryOnDispose: (NativeMemoryReturn)99));

        NativeConcurrentPool<int> pool = new();
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1, static writer => writer.Fill(default!)));
        pool.Dispose();

        NativeRegion region = new();
        Exception? regionException = null;
        try
        {
            region.Lease<int>(-1, static writer => writer.Fill(default!));
        }
        catch (Exception exception)
        {
            regionException = exception;
        }

        Assert.IsType<ArgumentOutOfRangeException>(regionException);
        region.Dispose();
    }

    [Fact]
    public void DefaultOwnersAndHandlesFailOnEveryMeaningfulMember()
    {
        AssertUninitialized(ReadDefaultPooled);
        AssertUninitialized(ReadDefaultPooledCapacity);
        AssertUninitialized(ReadDefaultPooledIndexer);
        AssertUninitialized(ClearDefaultPooled);
        AssertUninitialized(CopyFromDefaultPooled);
        AssertUninitialized(CopyToDefaultPooled);
        AssertUninitialized(AccessDefaultPooled);
        AssertUninitialized(ReadCallbackDefaultPooled);
        AssertUninitialized(DisposeDefaultPooled);
        Local<int> defaultLocal = default;
        Assert.Equal(0, defaultLocal.Length);
        Assert.Equal(0, defaultLocal.Capacity);
        AssertUninitialized(ClearDefaultLocal);
        AssertUninitialized(CopyFromDefaultLocal);
        AssertUninitialized(CopyToDefaultLocal);
        AssertUninitialized(AccessDefaultLocal);
        AssertUninitialized(ReadCallbackDefaultLocal);
        AssertUninitialized(ProcessDefaultLocal);
        AssertUninitialized(LeaseDefaultRegion);
        AssertUninitialized(GetStatisticsDefaultRegion);
        AssertUninitialized(DisposeDefaultRegion);
    }

    [Fact]
    public void PublicHandlesDoNotExposeCachedNativeViews()
    {
        PropertyInfo[] pooledProperties = typeof(ConcurrentPooled<int>).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo[] localProperties = typeof(Local<int>).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.Contains(pooledProperties, property => string.Equals(property.Name, "Length", StringComparison.Ordinal) && property.PropertyType == typeof(int));
        Assert.Contains(pooledProperties, property => string.Equals(property.Name, "Capacity", StringComparison.Ordinal) && property.PropertyType == typeof(int));
        Assert.DoesNotContain(pooledProperties, property => property.PropertyType == typeof(Span<int>));
        Assert.DoesNotContain(localProperties, property => property.PropertyType == typeof(Span<int>));
        Assert.DoesNotContain(
            localProperties,
            property => string.Equals(property.Name, "Item", StringComparison.Ordinal));
        Assert.Null(typeof(ConcurrentPooled<int>).GetProperty("DangerousPointer", BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void NativeRegionExposesOnlyItsSingleLifetimeOperations()
    {
        MethodInfo[] methods = typeof(NativeRegion).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        Assert.Contains(methods, method => string.Equals(method.Name, "Lease", StringComparison.Ordinal) && method.IsGenericMethodDefinition);
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "Allocate", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "LeaseScoped", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "RecycleScoped", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "LeaseFromMemory", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => method.Name.StartsWith("ReturnMemoryTo", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => method.Name.StartsWith("TrimRetainedMemory", StringComparison.Ordinal));
    }

    [Fact]
    public void AllocationFailureLeavesEarlierPoolStateValid()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 2);
        ConcurrentPooled<int> existing = pool.Rent(2, static writer => writer.Fill(default!));
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException failure = Assert.Throws<NativeAllocationFailedException>(() => pool.Rent(100, static writer => writer.Fill(default!)));
        Assert.Equal(NativeOwnerLifecycle.Active, failure.CurrentLifecycle);
        existing.Access(__namIndexedView => __namIndexedView[0] = 7);
        Assert.Equal(7, existing.Read(__namIndexedView => __namIndexedView[0]));
        existing.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void OwnerStatisticsExposeLiveRequestsRetainedSegmentsAndTerminalRelease()
    {
        NativeMemoryTestHooks.Reset();
        using NativeConcurrentPool<int> pool = new(preLease: 4, returnMemoryOnDispose: NativeMemoryReturn.Free);

        NativeOwnerStatistics initial = pool.GetStatistics();
        Assert.Equal(NativeOwnerLifecycle.Active, initial.Lifecycle);
        Assert.True(initial.RetainedBytes >= 4 * sizeof(int));
        Assert.Equal(1, initial.SegmentCount);

        {
            using NativeConcurrentScope<int> scope = pool.BeginScope();
            ConcurrentPooled<int> lease = scope.Lease(4, static writer => writer.Fill(default!));
            NativeOwnerStatistics live = pool.GetStatistics();
            Assert.True(live.RequestedBytes >= 4 * sizeof(int));
            Assert.Equal(initial.RetainedBytes, live.RetainedBytes);
        }

        NativeOwnerStatistics recycled = pool.GetStatistics();
        Assert.Equal(0, recycled.RequestedBytes);
        Assert.Equal(initial.RetainedBytes, recycled.RetainedBytes);
        Assert.True(recycled.FreshSegmentAllocationCount >= initial.FreshSegmentAllocationCount);

        pool.Dispose();
        NativeOwnerStatistics disposed = pool.GetStatistics();
        Assert.Equal(NativeOwnerLifecycle.Disposed, disposed.Lifecycle);
        Assert.Equal(0, disposed.RetainedBytes);
    }

    [Fact]
    public void ReLeaseAllocationFailureDoesNotPublishAPartialGeneration()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 2);
        pool.ReturnMemoryToNativeMemory();
        NativeMemoryTestHooks.FailNextAllocation();

        NativeAllocationFailedException failure = Assert.Throws<NativeAllocationFailedException>(pool.LeaseFromMemory);
        Assert.Equal(NativeOwnerLifecycle.Returned, failure.CurrentLifecycle);
        Assert.Throws<NativeAllocationReturnedException>(() => pool.Rent(1, static writer => writer.Fill(default!)));

        pool.LeaseFromMemory();
        ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
        Assert.Equal(0, lease.Read(__namIndexedView => __namIndexedView[0]));
        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void AllocationFailuresReportInitialActiveGrowthAndReturnedReLeaseLifecycle()
    {
        NativeMemoryTestHooks.Reset();
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException initial = Assert.Throws<NativeAllocationFailedException>(
            () => new NativeConcurrentPool<int>(preLease: 2));
        Assert.Equal(NativeOwnerLifecycle.Active, initial.CurrentLifecycle);

        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException initialRegion = Assert.Throws<NativeAllocationFailedException>(
            () => new NativeRegion(preAllocateBytes: 8));
        Assert.Equal(NativeOwnerLifecycle.Active, initialRegion.CurrentLifecycle);

        NativeRegion region = new(preAllocateBytes: 1);
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException regionGrowth;
        try
        {
            _ = region.Lease<long>(32, static writer => writer.Fill(default!));
            throw new Xunit.Sdk.XunitException("Expected a native region growth allocation failure.");
        }
        catch (NativeAllocationFailedException exception)
        {
            regionGrowth = exception;
        }
        Assert.Equal(NativeOwnerLifecycle.Active, regionGrowth.CurrentLifecycle);
        region.Dispose();

        NativeConcurrentPool<int> pool = new(preLease: 2);
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException growth = Assert.Throws<NativeAllocationFailedException>(() => pool.Rent(4, static writer => writer.Fill(default!)));
        Assert.Equal(NativeOwnerLifecycle.Active, growth.CurrentLifecycle);

        pool.ReturnMemoryToNativeMemory();
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException reLease = Assert.Throws<NativeAllocationFailedException>(pool.LeaseFromMemory);
        Assert.Equal(NativeOwnerLifecycle.Returned, reLease.CurrentLifecycle);

        pool.LeaseFromMemory();
        pool.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void FailedIndividualLeaseReturnRestoresActiveStateWithoutRequeueing()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<object> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<object> lease = pool.Rent(
            4,
            static writer => writer.Fill(null!));
        object marker = new();
        lease.Access(__namIndexedView => __namIndexedView[0] = marker);
        NativeMemoryTestHooks.FailNextClear();

        Exception? failure = null;
        try
        {
            lease.Dispose();
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        Assert.IsType<InvalidOperationException>(failure);
        Assert.Same(marker, lease.Read(__namIndexedView => __namIndexedView[0]));

        lease.Dispose();
        ConcurrentPooled<object> reused = pool.Rent(
            2,
            static writer => writer.Fill(null!));
        Assert.Null(reused.Read(__namIndexedView => __namIndexedView[0]));
        reused.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void ReturnPoliciesCoverPoolsAndRegionsWithAndWithoutInitialReservation()
    {
        NativeMemoryTestHooks.Reset();
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (int reservationUnits in new[] { 0, 4 })
            {
                NativeMemoryTestMetrics poolBefore = NativeMemoryTestHooks.Snapshot();
                NativeConcurrentPool<int> pool = new(reservationUnits, policy);
                ConcurrentPooled<int> lease = pool.Rent(reservationUnits == 0 ? 1 : 3, static writer => writer.Fill(default!));
                lease.Dispose();
                pool.Dispose();
                NativeMemoryTestMetrics poolAfter = NativeMemoryTestHooks.Snapshot();
                Assert.True(poolAfter.AllocationCount > poolBefore.AllocationCount);
                // A concurrent pool keeps nothing for reuse, so disposal frees its
                // storage under either policy.
                Assert.True(poolAfter.FreeCount > poolBefore.FreeCount);
                Assert.Equal(poolBefore.DetachedGenerationCount, poolAfter.DetachedGenerationCount);

                NativeMemoryTestMetrics regionBefore = NativeMemoryTestHooks.Snapshot();
                bool reusesKernel = policy == NativeMemoryReturn.Reuse
                    && NativeRegionKernel.HasReusableKernelForTest;
                NativeRegion region = new((nuint)(reservationUnits * sizeof(long)), policy);
                Local<long> local = region.Lease<long>(2, static writer => writer.Fill(default!));
                local.Access(static span => span[0] = 8);

                region.Dispose();
                NativeMemoryTestMetrics regionAfter = NativeMemoryTestHooks.Snapshot();
                Assert.True(reusesKernel || regionAfter.AllocationCount > regionBefore.AllocationCount);
                if (policy == NativeMemoryReturn.Free)
                {
                    Assert.True(regionAfter.FreeCount > regionBefore.FreeCount);
                }
                else
                {
                    // A one-segment region is kept for the thread's next region;
                    // one that is not kept frees its storage.
                    Assert.True(regionAfter.FreeCount > regionBefore.FreeCount
                        || NativeRegionKernel.HasReusableKernelForTest);
                }

                Assert.Equal(regionBefore.DetachedGenerationCount, regionAfter.DetachedGenerationCount);
            }
        }
    }

    [Fact]
    public void DoubleReturnAndPostDisposeExposeStructuredLifecycleFacts()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: policy);
            ConcurrentPooled<int> stale = pool.Rent(1, static writer => writer.Fill(default!));
            if (policy == NativeMemoryReturn.Free)
            {
                Assert.Throws<NativeAllocationInUseException>(pool.ReturnMemoryToNativeMemory);
            }
            else
            {
                Assert.Throws<NativeAllocationInUseException>(pool.ReturnMemoryToGarbageCollector);
            }

            ConcurrentPooled<int> copy = stale;
            stale.Dispose();
            if (policy == NativeMemoryReturn.Free)
            {
                pool.ReturnMemoryToNativeMemory();
            }
            else
            {
                pool.ReturnMemoryToGarbageCollector();
            }

            NativeAllocationException returned = CaptureStale(copy);
            Assert.Equal(NativeOwnerLifecycle.Returned, returned.CurrentLifecycle);
            Assert.True(returned.CurrentGeneration >= returned.Generation);
            Assert.DoesNotContain("0x", returned.Message, StringComparison.OrdinalIgnoreCase);
            if (policy == NativeMemoryReturn.Free)
            {
                Assert.Throws<NativeAllocationReturnedException>(pool.ReturnMemoryToNativeMemory);
            }
            else
            {
                Assert.Throws<NativeAllocationReturnedException>(pool.ReturnMemoryToGarbageCollector);
            }

            pool.LeaseFromMemory();
            pool.Dispose();
            NativeAllocationDisposedException disposed = Assert.Throws<NativeAllocationDisposedException>(() => pool.Rent(1, static writer => writer.Fill(default!)));
            Assert.Equal(NativeOwnerLifecycle.Disposed, disposed.CurrentLifecycle);
            Assert.Contains("lifecycle", disposed.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void StateExceptionsReportTheObservedActiveLifecycle()
    {
        NativeConcurrentPool<int> pool = new();
        NativeAllocationStateException state = Assert.Throws<NativeAllocationStateException>(pool.LeaseFromMemory);
        Assert.Equal(NativeOwnerLifecycle.Active, state.CurrentLifecycle);
        pool.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "The expected arrays are one-shot before-and-after test assertions.")]
    public void InvalidCopyArgumentsDoNotChangeNativeOrManagedState()
    {
        NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        lease.Access(__namIndexedView => __namIndexedView[0] = 11);
        lease.Access(__namIndexedView => __namIndexedView[1] = 12);
        int[] source = [31];
        int[] destination = [41];

        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 0));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 1));
        Assert.Equal(new[] { 31 }, source);
        Assert.Equal(new[] { 41 }, destination);
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(12, lease.Read(__namIndexedView => __namIndexedView[1]));

        lease.Dispose();
        pool.Dispose();
    }

    [Fact]
    public void NullCallbacksFailBeforeNativeStateChanges()
    {
        NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> pooled = pool.Rent(1, static writer => writer.Fill(default!));
        NativeMemoryTestMetrics before = NativeMemoryTestHooks.Snapshot();
        Assert.IsType<ArgumentNullException>(CaptureNullPooledCallback(pooled, read: false));
        Assert.IsType<ArgumentNullException>(CaptureNullPooledCallback(pooled, read: true));
        NativeMemoryTestMetrics afterPooled = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(before.OutstandingNativeBytes, afterPooled.OutstandingNativeBytes);
        pooled.Dispose();
        pool.Dispose();

        NativeRegion region = new();
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        NativeMemoryTestMetrics beforeLocal = NativeMemoryTestHooks.Snapshot();
        Assert.IsType<ArgumentNullException>(CaptureNullLocalCallback(local, read: false));
        Assert.IsType<ArgumentNullException>(CaptureNullLocalCallback(local, read: true));
        NativeMemoryTestMetrics afterLocal = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(beforeLocal.OutstandingNativeBytes, afterLocal.OutstandingNativeBytes);
        region.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The pool is intentionally abandoned so detached native bytes remain until finalization.")]
    public void DetachedNativeBytesRemainAccountedUntilFinalization()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<long> pool = new(preLease: 4);
        ConcurrentPooled<long> lease = pool.Rent(4, static writer => writer.Fill(default!));
        long allocatedBytes = NativeMemoryTestHooks.Snapshot().OutstandingNativeBytes;
        lease.Dispose();
        pool.ReturnMemoryToGarbageCollector();
        NativeMemoryTestMetrics detached = NativeMemoryTestHooks.Snapshot();
        Assert.True(allocatedBytes > 0);
        Assert.Equal(allocatedBytes, detached.DetachedNativeBytes);
        Assert.Equal(allocatedBytes, detached.OutstandingNativeBytes);
        pool = null!;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The detached generation is intentionally abandoned for the finalization test.")]
    private static void DetachOneGeneration()
    {
        NativeConcurrentPool<int> pool = new(preLease: 4);
        ConcurrentPooled<int> lease = pool.Rent(4, static writer => writer.Fill(default!));
        lease.Access(static span => span.Fill(1));
        lease.Dispose();
        pool.ReturnMemoryToGarbageCollector();
    }

    private static void RegionFallthrough()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        local.Access(static values => values[0] = 1);
    }

    private static int RegionReturn()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        return local.Process(
            2,
            static (values, value) =>
            {
                values[0] = value;
                return values[0];
            });
    }

    private static void RegionGoto()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        if (local.Length == 1)
        {
            goto End;
        }

        local.Access(static values => values[0] = 4);
    End:
        _ = local.Length;
    }

    private static void RegionLoop()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        for (int index = 0; index < 2; index++)
        {
            if (index == 0)
            {
                continue;
            }

            _ = local.Process(
                index,
                static (values, value) =>
                {
                    values[0] = value;
                    return value;
                });
            break;
        }
    }

    private static void RegionThrow()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        local.Access(static values => values[0] = 3);
        throw new InvalidOperationException("region exit");
    }

    private static void ReadFirst(ConcurrentPooled<int> lease)
    {
        _ = lease.Read(__namIndexedView => __namIndexedView[0]);
    }

    private static void ReadLocal(Local<byte> local)
    {
        _ = local.Read(static values => values[0]);
    }

    private static void AssertUninitialized(Action operation)
    {
        NativeAllocationUninitializedException exception = Assert.Throws<NativeAllocationUninitializedException>(operation);
        Assert.Equal(NativeOwnerLifecycle.Uninitialized, exception.CurrentLifecycle);
    }

    private static void ReadDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        _ = value.Length;
    }

    private static void DisposeDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        value.Dispose();
    }

    private static void ReadDefaultPooledCapacity()
    {
        ConcurrentPooled<int> value = default;
        _ = value.Capacity;
    }

    private static void ReadDefaultPooledIndexer()
    {
        ConcurrentPooled<int> value = default;
        _ = value.Read(__namIndexedView => __namIndexedView[0]);
    }

    private static void ClearDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        value.Clear();
    }

    private static void CopyFromDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        value.CopyFrom(ReadOnlySpan<int>.Empty);
    }

    private static void CopyToDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        value.CopyTo(Span<int>.Empty);
    }

    private static void AccessDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        value.Access(static _ => { });
    }

    private static void ReadCallbackDefaultPooled()
    {
        ConcurrentPooled<int> value = default;
        _ = value.Read(static _ => 0);
    }

    private static void ClearDefaultLocal()
    {
        Local<int> value = default;
        value.Clear();
    }

    private static void CopyFromDefaultLocal()
    {
        Local<int> value = default;
        value.CopyFrom(ReadOnlySpan<int>.Empty);
    }

    private static void CopyToDefaultLocal()
    {
        Local<int> value = default;
        value.CopyTo(Span<int>.Empty);
    }

    private static void AccessDefaultLocal()
    {
        Local<int> value = default;
        value.Access(static _ => { });
    }

    private static void ReadCallbackDefaultLocal()
    {
        Local<int> value = default;
        _ = value.Read(static _ => 0);
    }

    private static void ProcessDefaultLocal()
    {
        Local<int> value = default;
        _ = value.Process(
            0,
            static (values, state) => state + values.Length);
    }

    private static void LeaseDefaultRegion()
    {
        NativeRegion value = default;
        _ = value.Lease<int>(1, static writer => writer.Fill(default!));
    }

    private static void GetStatisticsDefaultRegion()
    {
        NativeRegion value = default;
        _ = value.GetStatistics();
    }

    private static void DisposeDefaultRegion()
    {
        NativeRegion value = default;
        value.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureArgumentFailure(ConcurrentPooled<int> lease, int operation)
    {
        try
        {
            switch (operation)
            {
                case 0:
                    lease.CopyFrom(new int[1]);
                    break;
                case 1:
                    lease.CopyTo(new int[1]);
                    break;
                default:
                    _ = lease.Read(__namIndexedView => __namIndexedView[2]);
                    break;
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureNullPooledCallback(ConcurrentPooled<int> pooled, bool read)
    {
        try
        {
            if (read)
            {
                _ = pooled.Read<int>(null!);
            }
            else
            {
                pooled.Access(null!);
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureNullLocalCallback(Local<int> local, bool read)
    {
        try
        {
            if (read)
            {
                _ = local.Read<int>(null!);
            }
            else
            {
                local.Access(null!);
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    private static NativeAllocationException CaptureStale(ConcurrentPooled<int> lease)
    {
        try
        {
            ReadFirst(lease);
        }
        catch (NativeAllocationException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationException.");
    }

    private static NativeAllocationDisposedException CaptureDisposed(Local<byte> local)
    {
        try
        {
            ReadLocal(local);
        }
        catch (NativeAllocationDisposedException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationDisposedException.");
    }

    private static NativeAllocationDisposedException CaptureDisposed(Local<long> local)
    {
        try
        {
            _ = local.Read(static values => values[0]);
        }
        catch (NativeAllocationDisposedException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationDisposedException.");
    }
}
