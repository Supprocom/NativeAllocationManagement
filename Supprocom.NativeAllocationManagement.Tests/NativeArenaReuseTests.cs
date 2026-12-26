namespace Supprocom.NativeAllocationManagement.Tests;

// A disposed default-policy arena's kernel, with its largest segment within
// the limit, serves the next arena on its thread instead of being detached for
// its finalizer.
public sealed class NativeArenaReuseTests
{
    [Fact]
    public void ADisposedArenasSegmentServesTheNextArenaOnTheThread()
    {
        TestThread.RunOnFreshThread(static () =>
        {
            NativeArena first = new();
            first.Scratch<int>(256, 7);
            Assert.Equal(1, first.GetStatistics().FreshSegmentAllocationCount);
            first.Dispose();

            using NativeArena second = new();
            NativeOwnerStatistics adopted = second.GetStatistics();
            Assert.Equal(1, adopted.SegmentCount);
            Assert.Equal(0, adopted.FreshSegmentAllocationCount);
            ArenaLease<int> lease = second.Scratch<int>(256, 3);
            Assert.Equal(3, lease.AsSpan()[255]);
            Assert.Equal(0, second.GetStatistics().FreshSegmentAllocationCount);
        });
    }

    [Fact]
    public void ArenasThatCannotBeReusedLeaveTheSlotEmpty()
    {
        TestThread.RunOnFreshThread(static () =>
        {
            NativeArena freed = new(4096, NativeMemoryReturn.Free);
            freed.Dispose();
            AssertNextArenaIsFresh();

            NativeArena budgeted = new(new NativeMemoryBudget(65_536), 4096, NativeMemoryReturn.Reuse);
            budgeted.Dispose();
            AssertNextArenaIsFresh();
        });
    }

    // A grown arena keeps its largest segment within the limit, as a region
    // does; one whose segments all exceed it is kept without storage.
    [Fact]
    public void AGrownArenaKeepsItsLargestSegmentAndALargeOneKeepsNone()
    {
        TestThread.RunOnFreshThread(static () =>
        {
            NativeArena grown = new();
            grown.ScratchUninitialized<byte>(3000);
            grown.ScratchUninitialized<byte>(8000);
            Assert.Equal(2, grown.GetStatistics().SegmentCount);
            grown.Dispose();
            using (NativeArena next = new())
            {
                Assert.Equal(1, next.GetStatistics().SegmentCount);
                Assert.Equal(9, next.Scratch<byte>(8000, 9).AsSpan()[7999]);
                Assert.Equal(0, next.GetStatistics().FreshSegmentAllocationCount);
            }

            NativeArena large = new(2 * 1024 * 1024);
            large.Dispose();
            AssertNextArenaIsFresh();
        });
    }

    [Fact]
    public void AnArenaFromAnOlderReuseEpochIsNotReused()
    {
        TestThread.RunOnFreshThread(static () =>
        {
            NativeArena first = new(4096);
            first.Dispose();
            NativeStorageReuse.InvalidateCurrentThreadForTest();
            AssertNextArenaIsFresh();
        });
    }

    private static void AssertNextArenaIsFresh()
    {
        using NativeArena next = new();
        Assert.Equal(0, next.GetStatistics().SegmentCount);
    }
}
