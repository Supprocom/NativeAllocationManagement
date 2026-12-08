namespace Supprocom.NativeAllocationManagement.Tests;

// What a thread kept for its next owners returns once the thread ended and
// later threads start using NAM, not when a collection finalizes it. Tests
// keep the ended thread's state alive, so only that release can free it.
[Collection(EndedThreadGroup.Name)]
public sealed class NativeEndedThreadTests
{
    [Fact]
    public void APoolAnEndedThreadKeptForReuseIsFreed()
    {
        NativePool<int>? pool = null;
        NativeThreadState state = TestThread.Run(() =>
        {
            pool = new NativePool<int>();
            using (pool.Rent(1000, 1))
            {
            }

            pool.Dispose();
        });

        Assert.NotNull(pool);
        Assert.NotEqual(IntPtr.Zero, pool.FirstSegmentPointerForTest());
        NativeEndedThreads.ReleaseEndedForTest();

        Assert.Equal(IntPtr.Zero, pool.FirstSegmentPointerForTest());
        GC.KeepAlive(state);
    }

    [Fact]
    public void ThreadsStartingLaterReleaseWhatAnEndedThreadKept()
    {
        NativePool<int>? pool = null;
        NativeThreadState state = TestThread.Run(() =>
        {
            pool = new NativePool<int>();
            using (pool.Rent(1000, 1))
            {
            }

            pool.Dispose();
        });

        Assert.NotNull(pool);
        for (int started = 0; started < 1000 && pool.FirstSegmentPointerForTest() != IntPtr.Zero; started++)
        {
            TestThread.Run(static () => { });
        }

        Assert.Equal(IntPtr.Zero, pool.FirstSegmentPointerForTest());
        GC.KeepAlive(state);
    }

    [Fact]
    public void ALiveThreadKeepsWhatItKeptForReuse()
    {
        using ManualResetEventSlim disposed = new();
        using ManualResetEventSlim end = new();
        NativePool<int>? pool = null;
        NativeThreadState? state = null;
        Thread thread = new(() =>
        {
            state = NativeThreadState.Current;
            pool = new NativePool<int>();
            using (pool.Rent(1000, 1))
            {
            }

            pool.Dispose();
            disposed.Set();
            end.Wait();
        });
        thread.Start();
        disposed.Wait();

        Assert.NotNull(pool);
        NativeEndedThreads.ReleaseEndedForTest();
        Assert.NotEqual(IntPtr.Zero, pool.FirstSegmentPointerForTest());

        end.Set();
        thread.Join();
        NativeEndedThreads.ReleaseEndedForTest();
        Assert.Equal(IntPtr.Zero, pool.FirstSegmentPointerForTest());
        // Reachable until here: a collected state would leave its pool to
        // finalization instead of this release.
        GC.KeepAlive(state);
    }

    [Fact]
    public void AnEndedThreadsSharedPoolIsDisposedAndFreedWithAnUndisposedLease()
    {
        NativePool<long>? shared = null;
        NativeThreadState state = TestThread.Run(() =>
        {
            shared = NativePool<long>.Shared;
            _ = shared.Rent(64, 1);
        });

        Assert.NotNull(shared);
        Assert.NotEqual(IntPtr.Zero, shared.FirstSegmentPointerForTest());
        NativeEndedThreads.ReleaseEndedForTest();

        Assert.Equal(NativeOwnerLifecycle.Disposed, shared.CurrentLifecycle);
        Assert.Equal(IntPtr.Zero, shared.FirstSegmentPointerForTest());
        Assert.Throws<NativeAllocationStateException>(() => shared.GetStatistics());
        GC.KeepAlive(state);
    }

    [Fact]
    public void ARetiredSharedPoolIsLeftToItsCoordinator()
    {
        NativePool<short>? shared = null;
        NativeThreadState state = TestThread.Run(() =>
        {
            shared = NativePool<short>.Shared;
            using (shared.Rent(64, 1))
            {
            }

            shared.Retire();
        });

        Assert.NotNull(shared);
        Assert.NotEqual(IntPtr.Zero, shared.FirstSegmentPointerForTest());
        NativeEndedThreads.ReleaseEndedForTest();
        Assert.NotEqual(IntPtr.Zero, shared.FirstSegmentPointerForTest());

        shared.ReleaseRetiredStorage();
        Assert.Equal(IntPtr.Zero, shared.FirstSegmentPointerForTest());
        GC.KeepAlive(state);
    }

    [Fact]
    public void RegionAndArenaKernelsAnEndedThreadKeptAreReleased()
    {
        NativeArena? arena = null;
        NativeThreadState state = TestThread.Run(() =>
        {
            using (NativeRegion region = new())
            {
                _ = region.Lease<int>(1000, 1);
                using NativeRegion nested = new();
                _ = nested.Lease<int>(1000, 1);
            }

            arena = new NativeArena();
            _ = arena.Scratch<int>(1000, 1);
            using (NativeArena nested = new())
            {
                _ = nested.Scratch<int>(1000, 1);
            }

            arena.Dispose();
        });

        Assert.NotNull(state.ReusableRegion);
        Assert.NotNull(state.ReusableArena);
        NativeEndedThreads.ReleaseEndedForTest();

        Assert.Null(state.ReusableRegion);
        Assert.Null(state.ReusableArena);
        Assert.True(state.MoreReusableRegions?.IsEmpty ?? true);
        Assert.True(state.MoreReusableArenas?.IsEmpty ?? true);
        Assert.Throws<NativeAllocationStateException>(() => arena!.GetStatistics());
        Assert.Throws<NativeAllocationStateException>(() => arena!.CaptureDiagnosticSnapshot());
    }

    [Fact]
    public void ATransferBlockAnEndedThreadParkedIsReleased()
    {
        NativeTransfer<int> transfer = default;
        NativeThreadState state = TestThread.Run(() =>
        {
            transfer = NativeTransfer<int>.Create(1000, 1);
            transfer.Dispose();
        });

        NativeBuilderControl<int> control = Assert.IsType<NativeBuilderControl<int>>(transfer.ControlForTest());
        Assert.True(control.HasSpareForTest());
        NativeEndedThreads.ReleaseEndedForTest();

        Assert.False(control.HasSpareForTest());
        GC.KeepAlive(state);
    }

    [Fact]
    public void BudgetedOwnersAnEndedThreadKeptReturnTheirCharges()
    {
        NativeMemoryBudget budget = new(1 << 20);
        NativeThreadState state = TestThread.Run(() =>
        {
            using (NativeRegion region = new(budget, 0, NativeMemoryReturn.Reuse))
            {
                _ = region.LeaseUninitialized<byte>(10_000);
            }

            using (NativeArena arena = new(budget, 0, NativeMemoryReturn.Reuse))
            {
                _ = arena.ScratchUninitialized<byte>(10_000);
            }

            using NativePool<byte> pool = new(budget, 0, 0, NativeMemoryReturn.Reuse);
            using Pooled<byte> lease = pool.RentUninitialized(10_000);
        });

        Assert.NotEqual(0, budget.CaptureStatistics().CommittedBytes);
        NativeEndedThreads.ReleaseEndedForTest();

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(0, budget.CaptureStatistics().ActiveAllocationCount);
        Assert.Null(state.KeptBudgetedRegion);
        Assert.Null(state.KeptBudgetedArena);
    }
}
