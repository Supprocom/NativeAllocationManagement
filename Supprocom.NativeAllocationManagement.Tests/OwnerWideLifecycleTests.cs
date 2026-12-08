using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(ProcessCounterGroup.Name)]
public sealed class OwnerWideLifecycleTests
{
    [Fact]
    public async Task ArenaStrictReturnRejectsRetiredOperationsAndThenReleasesEveryGeneration()
    {
        NativeMemoryTestHooks.Reset();
        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        BusyGenerationSet busy = StartBusyArenaGenerations(arena, 2);

        try
        {
            WaitForEntry(busy);
            {
                ConcurrentArenaLease<int> current = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                current.Access(__namIndexedView => __namIndexedView[0] = 7);

                NativeAllocationInUseException rejection =
                    Assert.Throws<NativeAllocationInUseException>(arena.ReturnMemoryToNativeMemory);
                Assert.Equal(2, rejection.ActiveOperationCount);
                Assert.Equal(2, rejection.OwnerWideBusyGenerationCount);
                Assert.Equal(NativeOwnerLifecycle.Active, arena.CurrentLifecycle);
                Assert.Equal(2, arena.RetiredGenerationCountForTest);

            }
            await ReleaseBusyAsync(busy, [1, 0]);
            Assert.Equal(0, arena.RetiredGenerationCountForTest);
            long freeBeforeReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
            arena.ReturnMemoryToNativeMemory();
            Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
            Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freeBeforeReturn);
            arena.Dispose();
        }
        finally
        {
            await FinishBusyAsync(busy);
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    public async Task ArenaStrictDisposeUsesOwnerWideAdmissionAndReleasesRetiredStorage()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        BusyGenerationSet busy = StartBusyArenaGenerations(arena, 2);

        try
        {
            WaitForEntry(busy);

            NativeAllocationInUseException rejection = Assert.Throws<NativeAllocationInUseException>(arena.Dispose);
            Assert.Equal(2, rejection.ActiveOperationCount);
            Assert.Equal(2, rejection.OwnerWideBusyGenerationCount);
            Assert.Equal(NativeOwnerLifecycle.Active, arena.CurrentLifecycle);

            await ReleaseBusyAsync(busy, [0, 1]);
            long freeBeforeDispose = NativeMemoryTestHooks.Snapshot().FreeCount;
            arena.Dispose();
            Assert.Equal(NativeOwnerLifecycle.Disposed, arena.CurrentLifecycle);
            Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freeBeforeDispose);
        }
        finally
        {
            await FinishBusyAsync(busy);
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    public async Task ArenaGarbageCollectorReturnDetachesRetiredGenerationsAndNeverReusesTheirSegments()
    {
        NativeMemoryTestHooks.Reset();
        NativeMemoryBudget budget = new(1L << 30);
        NativeConcurrentArena arena = new(budget, preAllocateBytes: 0, returnMemoryOnDispose: NativeMemoryReturn.Free, doNotLeaseOnDeclaration: false);
        BusyGenerationSet busy = StartBusyArenaGenerations(arena, 2);

        try
        {
            WaitForEntry(busy);
            long freeBeforeDrain;
            {
                ConcurrentArenaLease<int> current = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                current.Access(__namIndexedView => __namIndexedView[0] = 8);
                long budgetFreeBeforeReturn = budget.CaptureStatistics().FreeCount;
                long freeBeforeReturn = NativeMemoryTestHooks.Snapshot().FreeCount;

                arena.ReturnMemoryToGarbageCollector();
                Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
                Assert.Equal(0, arena.RetiredGenerationCountForTest);
                Assert.Equal(budgetFreeBeforeReturn, budget.CaptureStatistics().FreeCount);
                Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= freeBeforeReturn);
                arena.LeaseFromMemory();
                ConcurrentArenaLease<int> fresh = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                Assert.Equal([4L], arena.CurrentSegmentOrdinalsForTest);
                Assert.Equal(4, budget.CaptureStatistics().AllocationCount);
                Assert.Equal(0, fresh.Read(__namIndexedView => __namIndexedView[0]));
                long budgetFreeBeforeStrictReturn = budget.CaptureStatistics().FreeCount;
                long freeBeforeStrictReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
                arena.ReturnMemoryToNativeMemory();
                Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
                long budgetFreeAfterStrictReturn = budget.CaptureStatistics().FreeCount;
                long freeAfterStrictReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
                Assert.True(budgetFreeAfterStrictReturn > budgetFreeBeforeStrictReturn);
                Assert.True(freeAfterStrictReturn > freeBeforeStrictReturn);
                freeBeforeDrain = freeAfterStrictReturn;

                // While the two busy workers are still inside Access, their detached generations remain pinned by operation tokens.
                NativeMemoryBudgetStatistics whileBusy = budget.CaptureStatistics();
                Assert.True(whileBusy.ActiveAllocationCount >= 2);
                Assert.True(whileBusy.FreeCount <= 2);
            }
            await ReleaseBusyAsync(busy, [1, 0]);
            // Process-wide FreeCount: another ended thread's state can be released while awaiting (only raising FreeCount);
            // the arena's dedicated budget counts stay bounded to its 4 segments and settle to exact 4/4 after finalization.
            Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= freeBeforeDrain);
            Assert.True(budget.CaptureStatistics().FreeCount <= 4);
            arena.Dispose();
            ForceFinalizationUntilDetachedStorageIsGone(budget);
            NativeMemoryBudgetStatistics ended = budget.CaptureStatistics();
            Assert.Equal(4, ended.AllocationCount);
            Assert.Equal(4, ended.FreeCount);
            Assert.Equal(0, ended.CommittedBytes);
            Assert.Equal(0, ended.ActiveAllocationCount);
            Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedNativeBytes);
        }
        finally
        {
            await FinishBusyAsync(busy);
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    [Fact]
    public async Task ArenaMultipleDetachedGenerationsDoNotBlockFreshTransitions()
    {
        NativeMemoryTestHooks.Reset();
        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        List<NativeGenerationOwner> retainedOwners = [];
        NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner((operation, owner) =>
        {
            if (string.Equals(operation, nameof(ConcurrentArenaLease<int>.Access), StringComparison.Ordinal))
            {
                retainedOwners.Add(owner);
            }
        });
        long detachedBytesAfterFinalization = -1;

        BusyGenerationSet first = StartBusyArenaGenerations(arena, 1);
        using ManualResetEventSlim secondAllow = new();
        using ManualResetEventSlim secondEntered = new();
        Task<Exception?>? secondWorker = null;

        try
        {
            arena.ReturnMemoryToGarbageCollector();
            arena.LeaseFromMemory();
            secondWorker = Task.Run(() => HoldBusyArenaLease(arena, 2, 2, secondAllow, secondEntered));
            Assert.True(secondEntered.Wait(TimeSpan.FromSeconds(10)));
            arena.ReleaseLeasesToGarbageCollector();
            arena.ReturnMemoryToGarbageCollector();
            Assert.Equal(0, arena.RetiredGenerationCountForTest);

            arena.LeaseFromMemory();
            Assert.Empty(arena.CurrentSegmentOrdinalsForTest);
            arena.ReturnMemoryToNativeMemory();
            Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
            long freeBeforeDrain = NativeMemoryTestHooks.Snapshot().FreeCount;

            secondAllow.Set();
            Assert.Null(await secondWorker.ConfigureAwait(true));
            await ReleaseBusyAsync(first, [0]);
            Assert.Equal(freeBeforeDrain, NativeMemoryTestHooks.Snapshot().FreeCount);
        }
        finally
        {
            secondAllow.Set();
            await FinishBusyAsync(first);
            if (secondWorker is not null)
            {
                _ = await secondWorker.ConfigureAwait(true);
            }

            retainedOwners.Clear();
            NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner(null);
            arena.Dispose();
            ForceFinalizationUntilDetachedStorageIsGone();
            detachedBytesAfterFinalization = NativeMemoryTestHooks.Snapshot().DetachedNativeBytes;
            NativeMemoryTestHooks.Reset();
        }

        Assert.Equal(0, detachedBytesAfterFinalization);
    }

    [Fact]
    public async Task DetachedArenaDrainFailureRemainsFinalizableAndOutsideAllocatorOwnership()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeGenerationOwner? retainedOwner = null;
        NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner((operation, owner) =>
        {
            if (string.Equals(operation, nameof(ConcurrentArenaLease<int>.Access), StringComparison.Ordinal))
            {
                retainedOwner = owner;
            }
        });
        BusyGenerationSet busy = StartBusyArenaGenerations(arena, 1);
        long freeBeforeFreshReturn = -1;
        long detachedBytesAfterFinalization = -1;
        long freeAfterFinalization = -1;

        try
        {
            arena.ReturnMemoryToGarbageCollector();
            arena.LeaseFromMemory();
            Assert.Empty(arena.CurrentSegmentOrdinalsForTest);
            NativeMemoryTestHooks.FailAfterCommitBoundary(1);
            busy.Allows[0].Set();
            NativeAllocationQuarantinedException failure =
                Assert.IsType<NativeAllocationQuarantinedException>(await busy.Workers[0].ConfigureAwait(true));
            Assert.Equal("clear", failure.Boundary);
            Assert.Equal(0, arena.RetiredGenerationCountForTest);
            Assert.Equal(0, arena.QuarantinedGenerationCountForTest);

            freeBeforeFreshReturn = NativeMemoryTestHooks.Snapshot().FreeCount;
            arena.ReturnMemoryToNativeMemory();
            Assert.Equal(freeBeforeFreshReturn, NativeMemoryTestHooks.Snapshot().FreeCount);
            Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);
        }
        finally
        {
            await FinishBusyAsync(busy);
            retainedOwner = null;
            NativeMemoryTestHooks.SetOperationEnteredWithGenerationOwner(null);
            arena.Dispose();
            ForceFinalizationUntilDetachedStorageIsGone();
            detachedBytesAfterFinalization = NativeMemoryTestHooks.Snapshot().DetachedNativeBytes;
            freeAfterFinalization = NativeMemoryTestHooks.Snapshot().FreeCount;
            NativeMemoryTestHooks.Reset();
        }

        Assert.Equal(0, detachedBytesAfterFinalization);
        Assert.True(freeAfterFinalization > freeBeforeFreshReturn);
    }

    [Fact]
    public async Task ArenaDisposalPoliciesIgnoreDetachedOperationsAndNeverFreeDetachedStorage()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeMemoryTestHooks.Reset();
            using NativeConcurrentArena arena = new(returnMemoryOnDispose: policy);
            BusyGenerationSet busy = StartBusyArenaGenerations(arena, 2);

            try
            {
                WaitForEntry(busy);
                arena.ReturnMemoryToGarbageCollector();
                Assert.Equal(NativeOwnerLifecycle.Returned, arena.CurrentLifecycle);

                long freeBeforeDispose = NativeMemoryTestHooks.Snapshot().FreeCount;
                arena.Dispose();
                Assert.Equal(NativeOwnerLifecycle.Disposed, arena.CurrentLifecycle);
                Assert.Equal(freeBeforeDispose, NativeMemoryTestHooks.Snapshot().FreeCount);

                await ReleaseBusyAsync(busy, [1, 0]);
                Assert.Equal(freeBeforeDispose, NativeMemoryTestHooks.Snapshot().FreeCount);
                ForceFinalizationUntilDetachedStorageIsGone();
                Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedNativeBytes);
            }
            finally
            {
                await FinishBusyAsync(busy);
                NativeMemoryTestHooks.Reset();
                arena.Dispose();
            }
        }
    }

    [Fact]
    public async Task ArenaQuarantinedStorageFollowsBothWholeMemoryPolicies()
    {
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            NativeMemoryTestHooks.Reset();
            using NativeConcurrentArena arena = new(returnMemoryOnDispose: policy);
            BusyGenerationSet busy = StartBusyArenaGenerations(arena, 1);

            try
            {
                WaitForEntry(busy);
                NativeMemoryTestHooks.FailAfterCommitBoundary(1);
                busy.Allows[0].Set();
                NativeAllocationQuarantinedException failure =
                    Assert.IsType<NativeAllocationQuarantinedException>(await busy.Workers[0].ConfigureAwait(true));
                // The worker's scratch comes from its thread's arena lane, which keeps no
                // allocation record to clear, so the drain's first boundary moves its segment.
                Assert.Equal("bump transfer", failure.Boundary);
                Assert.Equal(1, arena.QuarantinedGenerationCountForTest);
                long freeBeforeReturn = NativeMemoryTestHooks.Snapshot().FreeCount;

                if (policy == NativeMemoryReturn.Free)
                {
                    arena.ReturnMemoryToNativeMemory();
                    Assert.Equal(0, arena.QuarantinedGenerationCountForTest);
                    Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freeBeforeReturn);
                }
                else
                {
                    arena.ReturnMemoryToGarbageCollector();
                    Assert.Equal(freeBeforeReturn, NativeMemoryTestHooks.Snapshot().FreeCount);
                    Assert.Equal(0, arena.QuarantinedGenerationCountForTest);
                    ForceFinalizationUntilDetachedStorageIsGone();
                    Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedNativeBytes);
                    long freeAfterDetachedFinalization = NativeMemoryTestHooks.Snapshot().FreeCount;
                    arena.LeaseFromMemory();
                    Assert.Empty(arena.CurrentSegmentOrdinalsForTest);
                    arena.ReturnMemoryToNativeMemory();
                    arena.Dispose();
                    Assert.Equal(freeAfterDetachedFinalization, NativeMemoryTestHooks.Snapshot().FreeCount);
                }
            }
            finally
            {
                await FinishBusyAsync(busy);
                NativeMemoryTestHooks.Reset();
                arena.Dispose();
            }
        }
    }

    [Fact]
    public async Task ArenaDetachedQuarantineIsNotFreedAgainByNativePolicyDispose()
    {
        NativeMemoryTestHooks.Reset();
        NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        BusyGenerationSet busy = StartBusyArenaGenerations(arena, 1);

        try
        {
            WaitForEntry(busy);
            NativeMemoryTestHooks.FailAfterCommitBoundary(1);
            busy.Allows[0].Set();
            _ = Assert.IsType<NativeAllocationQuarantinedException>(await busy.Workers[0].ConfigureAwait(true));
            long freeBeforeHandoff = NativeMemoryTestHooks.Snapshot().FreeCount;

            arena.ReturnMemoryToGarbageCollector();
            Assert.Equal(0, arena.QuarantinedGenerationCountForTest);
            ForceFinalizationUntilDetachedStorageIsGone();
            long freeAfterDetachedFinalization = NativeMemoryTestHooks.Snapshot().FreeCount;
            Assert.True(freeAfterDetachedFinalization > freeBeforeHandoff);

            arena.LeaseFromMemory();
            {
                ConcurrentArenaLease<int> fresh = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                Assert.Equal([2L], arena.CurrentSegmentOrdinalsForTest);
                Assert.Equal(0, fresh.Read(__namIndexedView => __namIndexedView[0]));
                arena.Dispose();
                Assert.Equal(freeAfterDetachedFinalization + 1, NativeMemoryTestHooks.Snapshot().FreeCount);
            }
        }
        finally
        {
            await FinishBusyAsync(busy);
            NativeMemoryTestHooks.Reset();
            arena.Dispose();
        }
    }

    private static BusyGenerationSet StartBusyArenaGenerations(NativeConcurrentArena arena, int count)
    {
        ManualResetEventSlim[] allows = new ManualResetEventSlim[count];
        ManualResetEventSlim[] entered = new ManualResetEventSlim[count];
        Task<Exception?>[] workers = new Task<Exception?>[count];
        for (int index = 0; index < count; index++)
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

        return new BusyGenerationSet(allows, entered, workers);
    }

    private static void WaitForEntry(BusyGenerationSet busy)
    {
        foreach (ManualResetEventSlim entry in busy.Entered)
        {
            Assert.True(entry.Wait(TimeSpan.FromSeconds(10)));
        }
    }

    private static async Task ReleaseBusyAsync(BusyGenerationSet busy, int[] order)
    {
        foreach (int index in order)
        {
            busy.Allows[index].Set();
            Assert.Null(await busy.Workers[index].ConfigureAwait(true));
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static async Task FinishBusyAsync(BusyGenerationSet busy)
    {
        for (int index = 0; index < busy.Allows.Length; index++)
        {
            busy.Allows[index]?.Set();
        }

        foreach (Task<Exception?> worker in busy.Workers)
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
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? HoldBusyArenaLease(
        NativeConcurrentArena arena,
        int length,
        int value,
        ManualResetEventSlim allow,
        ManualResetEventSlim entry)
    {
        try
        {
            ConcurrentArenaLease<int> lease = arena.Scratch<int>(length, static writer => writer.Fill(default!));
            lease.Access(__namIndexedView => __namIndexedView[0] = value);
            lease.Access(_ =>
            {
                entry.Set();
                allow.Wait(TimeSpan.FromSeconds(10));
            });
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void ForceFinalizationUntilDetachedStorageIsGone(NativeMemoryBudget? budget = null)
    {
        for (int attempt = 0;
            attempt < 20
            && (NativeMemoryTestHooks.Snapshot().DetachedNativeBytes != 0
                || (budget is not null && budget.CaptureStatistics().ActiveAllocationCount != 0));
            attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
    }

    private sealed class BusyGenerationSet(
        ManualResetEventSlim[] allows,
        ManualResetEventSlim[] entered,
        Task<Exception?>[] workers)
    {
        internal ManualResetEventSlim[] Allows { get; } = allows;
        internal ManualResetEventSlim[] Entered { get; } = entered;
        internal Task<Exception?>[] Workers { get; } = workers;
    }
}
