using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class MechanismRegressionTests
{
    [Fact]
    public void ReferenceContainingLeasesUseNativeHandleSlotsAndOneOwnerRootTable()
    {
        Assert.Null(typeof(NativeAllocation).GetProperty("ManagedValues", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.Null(typeof(NativeSlab).GetProperty("ManagedValues", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.NotNull(typeof(NativeAllocation).GetProperty("ReferenceRoots", BindingFlags.Instance | BindingFlags.NonPublic));

        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<string> pool = new(preLease: 2, returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<string> first = pool.Rent(2, static writer => writer.Fill(default!));
            first.Access(__namIndexedView => __namIndexedView[0] = "first");
            first.Access(__namIndexedView => __namIndexedView[1] = "second");
            Assert.Equal("first", first.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal("second", first.Read(__namIndexedView => __namIndexedView[1]));
            Assert.Equal(2, pool.CurrentReferenceRootCountForTest);
            first.Dispose();
            Assert.Equal(0, pool.CurrentReferenceRootCountForTest);
            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);

            ConcurrentPooled<string> reused = pool.Rent(2, static writer => writer.Fill(default!));
            Assert.Null(reused.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Null(reused.Read(__namIndexedView => __namIndexedView[1]));
            reused.Dispose();
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void ReferenceContainingStructsWorkForPoolAndArenaGenerations()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<ReferenceCell> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<ReferenceCell> pooled = pool.Rent(1, static writer => writer.Fill(default!));
            pooled.Access(__namIndexedView => __namIndexedView[0] = new ReferenceCell("pool", 7));
            Assert.Equal(new ReferenceCell("pool", 7), pooled.Read(__namIndexedView => __namIndexedView[0]));
            pooled.Dispose();

            ConcurrentArenaLease<ReferenceCell> arenaLease = arena.Scratch<ReferenceCell>(1, static writer => writer.Fill(default!));
            arenaLease.Access(__namIndexedView => __namIndexedView[0] = new ReferenceCell("arena", 9));
            Assert.Equal(new ReferenceCell("arena", 9), arenaLease.Read(__namIndexedView => __namIndexedView[0]));
            arena.ReleaseLeasesToNativeMemory();
            Assert.Equal(0, arena.CurrentReferenceRootCountForTest);
            ConcurrentArenaLease<ReferenceCell> freshArenaLease = arena.Scratch<ReferenceCell>(1, static writer => writer.Fill(default!));
            Assert.Equal(default, freshArenaLease.Read(__namIndexedView => __namIndexedView[0]));

        }
        finally
        {
            arena.Dispose();
            pool.Dispose();
        }
    }

    [Fact]
    public void ScopedReferenceRootsAreClearedBeforePoolAndArenaReuse()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<string> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            using (NativeConcurrentScope<string> scope = pool.BeginScope())
            {
                ConcurrentPooled<string> pooled = scope.Lease(1, static writer => writer.Fill(default!));
                pooled.Access(__namIndexedView => __namIndexedView[0] = "pool scoped");
            }

            Assert.Equal(0, pool.CurrentReferenceRootCountForTest);
            ConcurrentPooled<string> pooledReuse = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Null(pooledReuse.Read(__namIndexedView => __namIndexedView[0]));
            pooledReuse.Dispose();

            scoped ConcurrentArenaLease<string> scratch = arena.ScratchScoped<string>(1, static writer => writer.Fill(default!));
            scratch.Access(__namIndexedView => __namIndexedView[0] = "arena scoped");
            arena.RecycleScoped();
            Assert.Equal(0, arena.CurrentReferenceRootCountForTest);
            ConcurrentArenaLease<string> scratchReuse = arena.Scratch<string>(1, static writer => writer.Fill(default!));
            Assert.Null(scratchReuse.Read(__namIndexedView => __namIndexedView[0]));
        }
        finally
        {
            arena.Dispose();
            pool.Dispose();
        }
    }

    [Fact]
    public void SeveralScopedLeasesAreCompletedByOneRecycleAndTheRetainedSlabIsReused()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 4, returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            NativeConcurrentScope<int> scope = pool.BeginScope();
            ConcurrentPooled<int> staleFirst = scope.Lease(4, static writer => writer.Fill(default!));
            ConcurrentPooled<int> staleSecond = scope.Lease(4, static writer => writer.Fill(default!));
            staleFirst.Access(__namIndexedView => __namIndexedView[0] = 17);
            staleSecond.Access(__namIndexedView => __namIndexedView[0] = 23);
            long[] ordinalsBeforeRecycle = pool.CurrentSegmentOrdinalsForTest;

            Assert.Equal(2, pool.CurrentAllocationRecordCountForTest);
            scope.Dispose();
            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
            Assert.Equal(0, pool.CurrentReferenceRootCountForTest);

            try
            {
                _ = staleFirst.Read(__namIndexedView => __namIndexedView[0]);
                Assert.Fail("A scoped handle must be stale after its scope is disposed.");
            }
            catch (NativeAllocationException)
            {
            }

            ConcurrentPooled<int> reused = pool.Rent(4, static writer => writer.Fill(default!));
            Assert.Equal(ordinalsBeforeRecycle, pool.CurrentSegmentOrdinalsForTest);
            Assert.Equal(0, reused.Read(__namIndexedView => __namIndexedView[0]));
            reused.Dispose();
            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
            _ = staleSecond;
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void IndividualPoolReturnsRetireRecordsForLongAndZeroLengthCycles()
    {
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            for (int index = 0; index < 2_000; index++)
            {
                ConcurrentPooled<int> lease = pool.Rent(index % 2 == 0 ? 0 : 1, static writer => writer.Fill(default!));
                lease.Dispose();
            }

            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
            pool.ReleaseLeasesToNativeMemory();
            Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void RetiredSnapshotPreparationFailureLeavesTheActiveGenerationUntouched()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
            lease.Access(__namIndexedView => __namIndexedView[0] = 57);
            NativeMemoryTestHooks.FailNextRetiredSnapshotPreparation();

            Assert.Throws<InvalidOperationException>(() => pool.ReturnMemoryToGarbageCollector());
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            Assert.Equal(57, lease.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);

            pool.ReturnMemoryToNativeMemory();
            Assert.Equal(NativeOwnerLifecycle.Returned, pool.CurrentLifecycle);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public async Task QuarantineReservationFailureLeavesTheActiveGenerationUntouched()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task<int> worker = Task.Run(() =>
            {
                ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                lease.Access(__namIndexedView => __namIndexedView[0] = 91);
                lease.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
                return lease.Read(__namIndexedView => __namIndexedView[0]);
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            NativeMemoryTestHooks.FailNextQuarantineReservation();
            Assert.Throws<InvalidOperationException>(() => pool.ReleaseLeasesToGarbageCollector());
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);

            allowCallback.Set();
            Assert.Equal(91, await worker.ConfigureAwait(true));
            Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);
            pool.ReleaseLeasesToGarbageCollector();
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public void NativeReferenceSlotOffsetsValidateInNuintBeforeMutation()
    {
        int slotCount = checked(int.MaxValue / IntPtr.Size + 2);
        int lastIndex = checked(slotCount - 1);
        nuint expected = checked((nuint)lastIndex * (nuint)IntPtr.Size);
        Assert.Equal(expected, NativeReferenceRootTable.ComputeSlotOffsetForTest(0, lastIndex, slotCount));

        nuint overflowingOffset = checked(nuint.MaxValue - (nuint)IntPtr.Size + 1);
        Assert.Throws<OverflowException>(() =>
            NativeReferenceRootTable.ComputeSlotOffsetForTest(overflowingOffset, 0, 2));
    }

    [Fact]
    public void ScopeEpochOverflowIsPrecomputedBeforeScopedClear()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<string> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            NativeConcurrentScope<string> scope = pool.BeginScope();
            ConcurrentPooled<string> lease = scope.Lease(1, static writer => writer.Fill(default!));
            lease.Access(__namIndexedView => __namIndexedView[0] = "before epoch overflow");
            pool.SetScopeEpochForTest(long.MaxValue);

            // A ref struct scope cannot be captured by Assert.Throws.
            try
            {
                scope.Dispose();
                Assert.Fail("The scope epoch overflow must be refused.");
            }
            catch (OverflowException)
            {
            }

            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            Assert.Equal(long.MaxValue, pool.CurrentScopeEpochForTest);
            Assert.Equal(1, pool.CurrentReferenceRootCountForTest);
            Assert.Equal("before epoch overflow", lease.Read(__namIndexedView => __namIndexedView[0]));

            pool.SetScopeEpochForTest(0);
            scope.Dispose();
            Assert.Equal(0, pool.CurrentReferenceRootCountForTest);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public void DisposeGenerationOverflowIsPrecomputedBeforeClear()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<string> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<string> lease = pool.Rent(1, static writer => writer.Fill(default!));
            lease.Access(__namIndexedView => __namIndexedView[0] = "before generation overflow");
            pool.SetGenerationCounterForTest(long.MaxValue);

            Assert.Throws<OverflowException>(() => pool.Dispose());
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            Assert.Equal(long.MaxValue, pool.GenerationCounterForTest);
            Assert.Equal(1, pool.CurrentReferenceRootCountForTest);
            Assert.Equal("before generation overflow", lease.Read(__namIndexedView => __namIndexedView[0]));

            pool.SetGenerationCounterForTest(0);
            pool.Dispose();
            Assert.Equal(NativeOwnerLifecycle.Disposed, pool.CurrentLifecycle);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public void RolloverCommitBoundaryFailuresPreserveTheActiveGenerationAndNativeValues()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<string> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<string> first = pool.Rent(1, static writer => writer.Fill(default!));
            first.Access(__namIndexedView => __namIndexedView[0] = "first");
            ConcurrentPooled<string> second = pool.Rent(2, static writer => writer.Fill(default!));
            second.Access(__namIndexedView => __namIndexedView[0] = "second-0");
            second.Access(__namIndexedView => __namIndexedView[1] = "second-1");

            NativeMemoryTestHooks.FailAtCommitBoundary(1);
            Assert.Throws<InvalidOperationException>(() => pool.ReleaseLeasesToNativeMemory());
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            Assert.Equal("first", first.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal("second-0", second.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal("second-1", second.Read(__namIndexedView => __namIndexedView[1]));
            Assert.Equal(3, pool.CurrentReferenceRootCountForTest);

            NativeMemoryTestHooks.FailAtCommitBoundary(3);
            Assert.Throws<InvalidOperationException>(() => pool.ReleaseLeasesToNativeMemory());
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
            Assert.Equal("first", first.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal("second-0", second.Read(__namIndexedView => __namIndexedView[0]));
            Assert.Equal("second-1", second.Read(__namIndexedView => __namIndexedView[1]));
            Assert.Equal(3, pool.CurrentReferenceRootCountForTest);

            pool.ReleaseLeasesToNativeMemory();
            Assert.Equal(NativeOwnerLifecycle.Active, pool.CurrentLifecycle);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public void ReturnAndScopedRecycleCommitBoundaryFailuresLeaveUsableState()
    {
        NativeConcurrentPool<int> returnPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeConcurrentPool<int> scopedPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentPooled<int> returned = returnPool.Rent(1, static writer => writer.Fill(default!));
            returned.Access(__namIndexedView => __namIndexedView[0] = 41);
            NativeMemoryTestHooks.FailAtCommitBoundary(1);
            Assert.Throws<InvalidOperationException>(() => returnPool.ReturnMemoryToNativeMemory());
            Assert.Equal(NativeOwnerLifecycle.Active, returnPool.CurrentLifecycle);
            Assert.Equal(41, returned.Read(__namIndexedView => __namIndexedView[0]));
            returnPool.ReturnMemoryToNativeMemory();

            NativeConcurrentScope<int> scope = scopedPool.BeginScope();
            ConcurrentPooled<int> scoped = scope.Lease(1, static writer => writer.Fill(default!));
            scoped.Access(__namIndexedView => __namIndexedView[0] = 73);
            NativeMemoryTestHooks.FailAtCommitBoundary(1);
            try
            {
                scope.Dispose();
                Assert.Fail("The commit boundary failure must be reported.");
            }
            catch (InvalidOperationException)
            {
            }

            Assert.Equal(NativeOwnerLifecycle.Active, scopedPool.CurrentLifecycle);
            Assert.Equal(73, scoped.Read(__namIndexedView => __namIndexedView[0]));
            scope.Dispose();
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            returnPool.Dispose();
            scopedPool.Dispose();
        }
    }

    [Fact]
    public async Task TolerantLeaseReleaseDoesNotClearAReusedSlabUnderAnEnteredOperation()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task<int> worker = Task.Run(() =>
            {
                ConcurrentPooled<int> lease = pool.Rent(
                    1,
                    static writer => writer.Write(42));
                int observed = 0;
                lease.Access(view =>
                {
                    allowCallback.Wait(TimeSpan.FromSeconds(10));
                    observed = view[0];
                });
                return observed;
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReleaseLeasesToGarbageCollector();
            allowCallback.Set();
            Assert.Equal(42, await worker.ConfigureAwait(true));
            pool.Dispose();
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public async Task TolerantMemoryReturnKeepsEnteredDataUntilTheOperationExits()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task<int> worker = Task.Run(() =>
            {
                ConcurrentPooled<int> lease = pool.Rent(
                    1,
                    static writer => writer.Write(73));
                int observed = 0;
                lease.Access(view =>
                {
                    allowCallback.Wait(TimeSpan.FromSeconds(10));
                    observed = view[0];
                });
                return observed;
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReturnMemoryToGarbageCollector();
            Assert.Equal(NativeOwnerLifecycle.Returned, pool.CurrentLifecycle);
            allowCallback.Set();
            Assert.Equal(73, await worker.ConfigureAwait(true));
            pool.Dispose();
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public async Task TolerantMemoryReturnDefersDetachedSegmentFreeUntilTheGenerationOwnerFinalizes()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeGenerationOwner? retainedOwner = null;
        NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner((operation, owner) =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                retainedOwner = owner;
                entered.Set();
            }
        });

        try
        {
            Task worker = Task.Run(() =>
            {
                ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                lease.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReturnMemoryToGarbageCollector();
            long freeAfterReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
            allowCallback.Set();
            await worker.ConfigureAwait(true);
            Assert.Equal(freeAfterReturn, NativeMemoryTestHooks.Snapshot().FreeCount);

            WeakReference weakOwner = ReleaseStrongOwner(ref retainedOwner);
            NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner(null);
            ForceFinalization(weakOwner);
            Assert.False(weakOwner.IsAlive);
            Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freeAfterReturn);
            pool.Dispose();
        }
        finally
        {
            allowCallback.Set();
            retainedOwner = null;
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public async Task RetiredArenaRejoinRestoresPhysicalOrderAndTheScopedTraversalFrontier()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentArenaLease<byte>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task worker = Task.Run(() =>
            {
                ConcurrentArenaLease<byte> first = arena.Scratch<byte>(4_096, static writer => writer.Fill(default!));
                first.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            _ = arena.Scratch<byte>(4_096, static writer => writer.Fill(default!));
            arena.ReleaseLeasesToGarbageCollector();
            _ = arena.Scratch<byte>(8_192, static writer => writer.Fill(default!));
            allowCallback.Set();
            await worker.ConfigureAwait(true);

            Assert.Equal([1L, 2L, 3L], arena.CurrentSegmentOrdinalsForTest);
            ConcurrentArenaLease<byte> scoped = arena.ScratchScoped<byte>(1, static writer => writer.Fill(default!));
            Assert.Equal(3, arena.CurrentBumpTraversalForTest.SegmentCount);
            arena.RecycleScoped();
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    public async Task RetiredPoolRejoinPreservesReversePhysicalTrimOrder()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task worker = Task.Run(() =>
            {
                ConcurrentPooled<int> first = pool.Rent(1, static writer => writer.Fill(default!));
                first.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            _ = pool.Rent(2, static writer => writer.Fill(default!));
            pool.ReleaseLeasesToGarbageCollector();
            allowCallback.Set();
            await worker.ConfigureAwait(true);

            Assert.Equal([1L, 2L], pool.CurrentSegmentOrdinalsForTest);
            Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(2 * sizeof(int)), pool.TrimRetainedMemoryByBytes(1));
            Assert.Equal([1L], pool.CurrentSegmentOrdinalsForTest);
            Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(sizeof(int)), pool.TrimRetainedMemory());
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task RetiredDrainClearFailureQuarantinesStorageInsteadOfReusingIt()
    {
        NativeMemoryTestHooks.Reset();
        Assert.Null(typeof(NativeOwnerKernel).Assembly.GetType("Supprocom.NativeAllocationManagement.NativeQuarantinedSegment"));
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task<Exception?> worker = Task.Run(() =>
            {
                try
                {
                    ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                    lease.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
                    return null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReleaseLeasesToGarbageCollector();
            NativeMemoryTestHooks.FailAfterCommitBoundary(1);
            NativeOwnerDiagnosticSnapshot retiring = pool.CaptureDiagnosticSnapshot();
            Assert.Equal(1, retiring.RetiredGenerationCount);
            Assert.Equal(1, retiring.RetiredSegmentCount);
            Assert.True(retiring.RetiredBytes > 0);
            Assert.Equal(0, retiring.QuarantinedGenerationCount);
            allowCallback.Set();
            NativeAllocationQuarantinedException failure = Assert.IsType<NativeAllocationQuarantinedException>(await worker.ConfigureAwait(true));
            Assert.Equal("clear", failure.Boundary);
            Assert.Equal(1, failure.SegmentOrdinal);
            Assert.Equal(1, pool.QuarantinedSegmentCountForTest);
            Assert.Equal(1, pool.QuarantinedGenerationCountForTest);
            NativeOwnerDiagnosticSnapshot quarantined = pool.CaptureDiagnosticSnapshot();
            Assert.Equal(0, quarantined.RetiredGenerationCount);
            Assert.Equal(1, quarantined.RetiredSegmentCount);
            Assert.True(quarantined.RetiredBytes > 0);
            Assert.Equal(1, quarantined.QuarantinedGenerationCount);
            Assert.Equal(1, quarantined.QuarantinedSegmentCount);
            Assert.False(quarantined.CurrentGenerationQuarantined);
            Assert.Empty(pool.CurrentSegmentOrdinalsForTest);
            long freeBeforeFreshRent = NativeMemoryTestHooks.Snapshot().FreeCount;

            ConcurrentPooled<int> fresh = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Equal([2L], pool.CurrentSegmentOrdinalsForTest);
            fresh.Access(__namIndexedView => __namIndexedView[0] = 9);
            fresh.Dispose();
            Assert.Equal(freeBeforeFreshRent, NativeMemoryTestHooks.Snapshot().FreeCount);
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    public async Task RetiredDrainQuarantinesTheWholeGenerationWithMultipleBusySegments()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim bothEntered = new();
        using ManualResetEventSlim allowCallback = new();
        int enteredCount = 0;
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal) && Interlocked.Increment(ref enteredCount) == 2)
            {
                bothEntered.Set();
            }
        });

        try
        {
            Task<Exception?> firstWorker = Task.Run(() =>
                HoldBusyLease(pool, 1, 12, allowCallback));
            Task<Exception?> secondWorker = Task.Run(() =>
                HoldBusyLease(pool, 2, 34, allowCallback));

            Assert.True(bothEntered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReleaseLeasesToGarbageCollector();
            NativeMemoryTestHooks.FailAfterCommitBoundary(1);
            allowCallback.Set();
            Exception? firstFailure = await firstWorker.ConfigureAwait(true);
            Exception? secondFailure = await secondWorker.ConfigureAwait(true);
            NativeAllocationQuarantinedException failure =
                Assert.IsType<NativeAllocationQuarantinedException>(firstFailure ?? secondFailure);
            Assert.Equal("clear", failure.Boundary);
            Assert.Equal(2, pool.QuarantinedSegmentCountForTest);
            Assert.Equal(1, pool.QuarantinedGenerationCountForTest);
            Assert.Empty(pool.CurrentSegmentOrdinalsForTest);

            ConcurrentPooled<int> fresh = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Equal([3L], pool.CurrentSegmentOrdinalsForTest);
            fresh.Dispose();
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task RetiredDrainTransferFailureQuarantinesTheTransferredSegment()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(preLease: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim allowCallback = new();
        NativeMemoryTestHooks.SetOperationEntered(operation =>
        {
            if (string.Equals(operation, nameof(ConcurrentPooled<int>.Access), StringComparison.Ordinal))
            {
                entered.Set();
            }
        });

        try
        {
            Task<Exception?> worker = Task.Run(() =>
            {
                try
                {
                    ConcurrentPooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                    lease.Access(_ => allowCallback.Wait(TimeSpan.FromSeconds(10)));
                    return null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            });

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            pool.ReleaseLeasesToGarbageCollector();
            NativeMemoryTestHooks.FailAfterCommitBoundary(2);
            allowCallback.Set();
            NativeAllocationQuarantinedException failure = Assert.IsType<NativeAllocationQuarantinedException>(await worker.ConfigureAwait(true));
            Assert.Equal("slab transfer", failure.Boundary);
            Assert.Equal(1, failure.SegmentOrdinal);
            Assert.Equal(1, pool.QuarantinedSegmentCountForTest);
            Assert.Equal(1, pool.QuarantinedGenerationCountForTest);
            Assert.Empty(pool.CurrentSegmentOrdinalsForTest);

            ConcurrentPooled<int> fresh = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Equal([2L], pool.CurrentSegmentOrdinalsForTest);
            fresh.Dispose();
        }
        finally
        {
            allowCallback.Set();
            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task PoolCumulativeRetiredReservationsHandleOldGenerationDrainAndMixedOrder()
    {
        const int generationCount = 6;
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ManualResetEventSlim[] allows = new ManualResetEventSlim[generationCount];
        ManualResetEventSlim[] entered = new ManualResetEventSlim[generationCount];
        Task<Exception?>[] workers = new Task<Exception?>[generationCount];

        try
        {
            for (int index = 0; index < generationCount; index++)
            {
                allows[index] = new();
                entered[index] = new();
                int generationIndex = index;
                workers[index] = Task.Run(() => HoldBusyLease(
                    pool,
                    generationIndex + 1,
                    generationIndex + 1,
                    allows[generationIndex],
                    entered[generationIndex]));

                Assert.True(entered[index].Wait(TimeSpan.FromSeconds(10)));
                pool.ReleaseLeasesToGarbageCollector();
                Assert.Equal(index + 1, pool.RetiredGenerationCountForTest);
            }

            (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) capacities =
                pool.CurrentBankCapacitiesForTest;
            int quarantineCapacity = pool.QuarantineCapacityForTest;
            Assert.True(capacities.Slabs >= generationCount);
            Assert.True(capacities.AvailableSlabs >= generationCount);
            Assert.True(capacities.OwnerSegments >= generationCount);
            Assert.True(quarantineCapacity >= generationCount);

            int[] drainOrder = [0, 4, 1, 5, 2, 3];
            for (int step = 0; step < drainOrder.Length; step++)
            {
                int index = drainOrder[step];
                allows[index].Set();
                Assert.Null(await workers[index].ConfigureAwait(true));
                Assert.Equal(generationCount - step - 1, pool.RetiredGenerationCountForTest);
                Assert.Equal(capacities, pool.CurrentBankCapacitiesForTest);
                Assert.Equal(quarantineCapacity, pool.QuarantineCapacityForTest);
            }

            Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], pool.CurrentSegmentOrdinalsForTest);
            ConcurrentPooled<int> fresh = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], pool.CurrentSegmentOrdinalsForTest);
            fresh.Dispose();
            Assert.Equal(capacities, pool.CurrentBankCapacitiesForTest);
        }
        finally
        {
            foreach (ManualResetEventSlim allow in allows)
            {
                allow?.Set();
            }

            foreach (Task<Exception?> worker in workers)
            {
                if (worker is not null)
                {
                    try
                    {
                        _ = await worker.ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
            }

            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task PoolCumulativeQuarantineReservationsCoverEveryRetiredGeneration()
    {
        const int generationCount = 6;
        NativeMemoryTestHooks.Reset();
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ManualResetEventSlim[] allows = new ManualResetEventSlim[generationCount];
        ManualResetEventSlim[] entered = new ManualResetEventSlim[generationCount];
        Task<Exception?>[] workers = new Task<Exception?>[generationCount];

        try
        {
            for (int index = 0; index < generationCount; index++)
            {
                allows[index] = new();
                entered[index] = new();
                int generationIndex = index;
                workers[index] = Task.Run(() => HoldBusyLease(
                    pool,
                    generationIndex + 1,
                    generationIndex + 1,
                    allows[generationIndex],
                    entered[generationIndex]));

                Assert.True(entered[index].Wait(TimeSpan.FromSeconds(10)));
                pool.ReleaseLeasesToGarbageCollector();
            }

            (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) capacities =
                pool.CurrentBankCapacitiesForTest;
            int quarantineCapacity = pool.QuarantineCapacityForTest;
            Assert.True(quarantineCapacity >= generationCount);

            for (int index = 0; index < generationCount; index++)
            {
                NativeMemoryTestHooks.FailAfterCommitBoundary(1);
                allows[index].Set();
                NativeAllocationQuarantinedException failure =
                    Assert.IsType<NativeAllocationQuarantinedException>(await workers[index].ConfigureAwait(true));
                Assert.Equal("clear", failure.Boundary);
                Assert.Equal(index + 1, pool.QuarantinedGenerationCountForTest);
                Assert.Equal(index + 1, pool.QuarantinedSegmentCountForTest);
                Assert.Equal(generationCount - index - 1, pool.RetiredGenerationCountForTest);
                Assert.Equal(capacities, pool.CurrentBankCapacitiesForTest);
                Assert.Equal(quarantineCapacity, pool.QuarantineCapacityForTest);
            }

            ConcurrentPooled<int> fresh = pool.Rent(1, static writer => writer.Fill(default!));
            Assert.Equal([7L], pool.CurrentSegmentOrdinalsForTest);
            fresh.Dispose();
            Assert.Equal(capacities, pool.CurrentBankCapacitiesForTest);
        }
        finally
        {
            foreach (ManualResetEventSlim allow in allows)
            {
                allow?.Set();
            }

            foreach (Task<Exception?> worker in workers)
            {
                if (worker is not null)
                {
                    try
                    {
                        _ = await worker.ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
            }

            NativeMemoryTestHooks.Reset();
            pool.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task ArenaCumulativeRetiredReservationsHandleOldGenerationDrainAndMixedOrder()
    {
        const int generationCount = 6;
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ManualResetEventSlim[] allows = new ManualResetEventSlim[generationCount];
        ManualResetEventSlim[] entered = new ManualResetEventSlim[generationCount];
        Task<Exception?>[] workers = new Task<Exception?>[generationCount];

        try
        {
            for (int index = 0; index < generationCount; index++)
            {
                allows[index] = new();
                entered[index] = new();
                int generationIndex = index;
                workers[index] = Task.Run(() => HoldBusyArenaLease(
                    arena,
                    generationIndex + 1,
                    generationIndex + 1,
                    allows[generationIndex],
                    entered[generationIndex]));

                Assert.True(entered[index].Wait(TimeSpan.FromSeconds(10)));
                arena.ReleaseLeasesToGarbageCollector();
                Assert.Equal(index + 1, arena.RetiredGenerationCountForTest);
            }

            (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) capacities =
                arena.CurrentBankCapacitiesForTest;
            int quarantineCapacity = arena.QuarantineCapacityForTest;
            Assert.True(capacities.Bumps >= generationCount);
            Assert.True(capacities.OwnerSegments >= generationCount);
            Assert.True(quarantineCapacity >= generationCount);

            int[] drainOrder = [0, 4, 1, 5, 2, 3];
            for (int step = 0; step < drainOrder.Length; step++)
            {
                int index = drainOrder[step];
                allows[index].Set();
                Assert.Null(await workers[index].ConfigureAwait(true));
                Assert.Equal(generationCount - step - 1, arena.RetiredGenerationCountForTest);
                Assert.Equal(capacities, arena.CurrentBankCapacitiesForTest);
                Assert.Equal(quarantineCapacity, arena.QuarantineCapacityForTest);
            }

            Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], arena.CurrentSegmentOrdinalsForTest);
            ConcurrentArenaLease<int> fresh = arena.Scratch<int>(1, static writer => writer.Fill(default!));
            Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], arena.CurrentSegmentOrdinalsForTest);
            fresh.Access(__namIndexedView => __namIndexedView[0] = 99);
            Assert.Equal(capacities, arena.CurrentBankCapacitiesForTest);
        }
        finally
        {
            foreach (ManualResetEventSlim allow in allows)
            {
                allow?.Set();
            }

            foreach (Task<Exception?> worker in workers)
            {
                if (worker is not null)
                {
                    try
                    {
                        _ = await worker.ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
            }

            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public async Task ArenaCumulativeQuarantineReservationsCoverEveryRetiredGeneration()
    {
        const int generationCount = 6;
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ManualResetEventSlim[] allows = new ManualResetEventSlim[generationCount];
        ManualResetEventSlim[] entered = new ManualResetEventSlim[generationCount];
        Task<Exception?>[] workers = new Task<Exception?>[generationCount];

        try
        {
            for (int index = 0; index < generationCount; index++)
            {
                allows[index] = new();
                entered[index] = new();
                int generationIndex = index;
                workers[index] = Task.Run(() => HoldBusyArenaLease(
                    arena,
                    generationIndex + 1,
                    generationIndex + 1,
                    allows[generationIndex],
                    entered[generationIndex]));

                Assert.True(entered[index].Wait(TimeSpan.FromSeconds(10)));
                arena.ReleaseLeasesToGarbageCollector();
            }

            (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) capacities =
                arena.CurrentBankCapacitiesForTest;
            int quarantineCapacity = arena.QuarantineCapacityForTest;
            Assert.True(quarantineCapacity >= generationCount);

            for (int index = 0; index < generationCount; index++)
            {
                NativeMemoryTestHooks.FailAfterCommitBoundary(1);
                allows[index].Set();
                NativeAllocationQuarantinedException failure =
                    Assert.IsType<NativeAllocationQuarantinedException>(await workers[index].ConfigureAwait(true));
                // The worker's scratch comes from its thread's arena lane, which keeps no
                // allocation record to clear, so the drain's first boundary moves its segment.
                Assert.Equal("bump transfer", failure.Boundary);
                Assert.Equal(index + 1, arena.QuarantinedGenerationCountForTest);
                Assert.Equal(index + 1, arena.QuarantinedSegmentCountForTest);
                Assert.Equal(generationCount - index - 1, arena.RetiredGenerationCountForTest);
                Assert.Equal(capacities, arena.CurrentBankCapacitiesForTest);
                Assert.Equal(quarantineCapacity, arena.QuarantineCapacityForTest);
            }

            ConcurrentArenaLease<int> fresh = arena.Scratch<int>(1, static writer => writer.Fill(default!));
            Assert.Equal([7L], arena.CurrentSegmentOrdinalsForTest);
            fresh.Access(__namIndexedView => __namIndexedView[0] = 99);
            Assert.Equal(capacities, arena.CurrentBankCapacitiesForTest);
        }
        finally
        {
            foreach (ManualResetEventSlim allow in allows)
            {
                allow?.Set();
            }

            foreach (Task<Exception?> worker in workers)
            {
                if (worker is not null)
                {
                    try
                    {
                        _ = await worker.ConfigureAwait(true);
                    }
                    catch
                    {
                    }
                }
            }

            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    public void TrimUsesLifecycleNoOpsExactPhysicalUnitsAndAllocationOrder()
    {
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free, preLease: 4);
        ConcurrentPooled<int> initial = pool.Rent(4, static writer => writer.Fill(default!));
        ConcurrentPooled<int> growth = pool.Rent(8, static writer => writer.Fill(default!));
        growth.Dispose();
        initial.Dispose();
        nuint firstRelease = pool.TrimRetainedMemoryByBytes(1);
        Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(8 * sizeof(int)), firstRelease);
        nuint secondRelease = pool.TrimRetainedMemory();
        Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(4 * sizeof(int)), secondRelease);
        pool.Dispose();

        NativeConcurrentPool<string> referencePool = new(preLease: 2, returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<string> referenceLease = referencePool.Rent(2, static writer => writer.Fill(default!));
        referenceLease.Access(__namIndexedView => __namIndexedView[0] = "root");
        referenceLease.Dispose();
        Assert.Equal(NativeAlignedAllocation.GetBackingByteLength((nuint)(2 * IntPtr.Size)), referencePool.TrimRetainedMemoryByLeaseSize(1));
        referencePool.Dispose();
    }

    [Fact]
    public void TrimLeaseSizingIncludesAlignmentAndGeometricArenaGrowth()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            ConcurrentArenaLease<byte> first = arena.Scratch<byte>(4_096, static writer => writer.Fill(default!));
            ConcurrentArenaLease<byte> second = arena.Scratch<byte>(4_096, static writer => writer.Fill(default!));
            Assert.Equal(2, arena.CurrentBumpTraversalForTest.SegmentCount);
            Assert.True(NativeMemoryTestHooks.Snapshot().OutstandingNativeBytes >= 12_288);
            arena.ReleaseLeasesToNativeMemory();
            Assert.Equal(0, arena.CurrentBumpTraversalForTest.Ordinary);
            Assert.Equal(1, arena.CurrentBumpTraversalForTest.Scoped);
            nuint released = arena.TrimRetainedMemoryByLeaseSize<long>(1);
            Assert.True(released >= 12_288);
            Assert.Equal(0, NativeMemoryTestHooks.Snapshot().OutstandingNativeBytes);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void ArenaTraversalAdvancesFromTheCurrentSegmentInsteadOfRescanningTheBank()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        try
        {
            for (int index = 0; index < 128; index++)
            {
                _ = arena.Scratch<byte>(4_096, static writer => writer.Fill(default!));
            }

            NativeMemoryTestMetrics metrics = NativeMemoryTestHooks.Snapshot();
            Assert.True(arena.CurrentBumpTraversalForTest.SegmentCount > 1);
            Assert.True(metrics.BumpTraversalVisitCount <= 128, metrics.ToString());

            arena.ReleaseLeasesToNativeMemory();
            Assert.Equal(0, arena.CurrentBumpTraversalForTest.Ordinary);
            Assert.True(arena.CurrentBumpTraversalForTest.SegmentCount > 1);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void TrimOnUnleasedAndReturnedOwnersIsAZeroNoOpButDisposedOwnersThrow()
    {
        NativeConcurrentPool<int> unleasedPool = new(doNotLeaseOnDeclaration: true);
        Assert.Equal((nuint)0, unleasedPool.TrimRetainedMemory());
        Assert.Equal((nuint)0, unleasedPool.TrimRetainedMemoryByBytes(1));
        Assert.Equal((nuint)0, unleasedPool.TrimRetainedMemoryByLeaseSize(1));
        unleasedPool.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(() => unleasedPool.TrimRetainedMemory());

        NativeConcurrentPool<int> returnedPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        returnedPool.ReturnMemoryToNativeMemory();
        Assert.Equal((nuint)0, returnedPool.TrimRetainedMemory());
        Assert.Equal((nuint)0, returnedPool.TrimRetainedMemoryByBytes(1));
        Assert.Equal((nuint)0, returnedPool.TrimRetainedMemoryByLeaseSize(1));
        returnedPool.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(() => returnedPool.TrimRetainedMemory());

        NativeConcurrentArena arena = new();
        arena.ReturnMemoryToNativeMemory();
        Assert.Equal((nuint)0, arena.TrimRetainedMemory());
        Assert.Equal((nuint)0, arena.TrimRetainedMemoryByBytes(1));
        Assert.Equal((nuint)0, arena.TrimRetainedMemoryByLeaseSize<int>(1));
        arena.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(() => arena.TrimRetainedMemory());
    }

    private static void ForceFinalization(WeakReference owner)
    {
        for (int attempt = 0; attempt < 20 && owner.IsAlive; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    private static WeakReference ReleaseStrongOwner(ref NativeGenerationOwner? owner)
    {
        WeakReference weakOwner = new(owner!);
        owner = null;
        return weakOwner;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? HoldBusyLease(
        NativeConcurrentPool<int> pool,
        int length,
        int value,
        ManualResetEventSlim allowCallback,
        ManualResetEventSlim? entered = null)
    {
        try
        {
            ConcurrentPooled<int> lease = pool.Rent(
                length,
                writer => writer.Fill(value));
            lease.Access(_ =>
            {
                entered?.Set();
                allowCallback.Wait(TimeSpan.FromSeconds(10));
            });
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? HoldBusyArenaLease(
        NativeConcurrentArena arena,
        int length,
        int value,
        ManualResetEventSlim allowCallback,
        ManualResetEventSlim? entered = null)
    {
        try
        {
            ConcurrentArenaLease<int> lease = arena.Scratch<int>(
                length,
                writer => writer.Fill(value));
            lease.Access(_ =>
            {
                entered?.Set();
                allowCallback.Wait(TimeSpan.FromSeconds(10));
            });
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private readonly record struct ReferenceCell(string? Text, int Number);
}
