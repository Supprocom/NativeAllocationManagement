using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

// Owners with a budget share the large-block cache with unbudgeted ones. A
// cached block is charged to no budget, so every budget statistic stays exact
// through keep and take. Each test has its own budget; the cache is shared
// with parallel tests, so a reuse check gets a few attempts.
public sealed unsafe class NativeBudgetedLargeBlockTests
{
    private const int Bytes = (3 * 1024 * 1024) + 4096;
    private const long Capacity = 64L * 1024 * 1024;

    [Fact]
    public void ABudgetedArenaMadePerUseTakesTheLargeSegmentOfTheLastOne()
    {
        NativeMemoryBudget budget = new(Capacity);
        Assert.True(ReusedWithinAttempts(() =>
        {
            using NativeArena arena = new(budget, 0, NativeMemoryReturn.Reuse);
            return Address(arena.ScratchUninitialized<byte>(Bytes).AsSpan());
        }));
        AssertSettled(budget);
    }

    [Fact]
    public void ABudgetedRegionMadePerUseTakesTheLargeSegmentOfTheLastOne()
    {
        NativeMemoryBudget budget = new(Capacity);
        Assert.True(ReusedWithinAttempts(() =>
        {
            using NativeRegion region = new(budget, 0, NativeMemoryReturn.Reuse);
            return Address(region.LeaseUninitialized<byte>(Bytes).AsSpan());
        }));
        AssertSettled(budget);
    }

    [Fact]
    public void ABudgetedPoolMadePerUseTakesTheLargeSlabOfTheLastOne()
    {
        NativeMemoryBudget budget = new(Capacity);
        Assert.True(ReusedWithinAttempts(() =>
        {
            using NativePool<byte> pool = new(budget, 0, 0, NativeMemoryReturn.Reuse);
            using Pooled<byte> lease = pool.RentUninitialized(Bytes);
            return Address(lease.AsSpan());
        }));
        AssertSettled(budget);
    }

    [Fact]
    public void ABudgetedLayoutTakesTheBlockTheLastOneReturned()
    {
        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<byte> field = shape.Add<byte>(Bytes);
        NativeLayout layout = shape.Build();
        NativeMemoryBudget budget = new(Capacity);
        Assert.True(ReusedWithinAttempts(() =>
        {
            Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _));
            using NativeLayoutOwner owner = NativeLayoutReservation.Activate(ref permission, field, static (writer, target) => writer.Region(target).Fill(1));
            return owner.Read(field, static (view, target) => (nint)Unsafe.AsPointer(ref Unsafe.AsRef(in view.Region(target)[0])));
        }));
        AssertSettled(budget);
    }

    [Fact]
    public void TwoBudgetedWorkspacesEachReachTheirShareAfterALargerBlockWasKept()
    {
        using (NativeArena arena = new(new NativeMemoryBudget(16_000_000), 0, NativeMemoryReturn.Reuse))
        {
            nint kept = Address(arena.ScratchUninitialized<byte>((3 * 1024 * 1024) + 4096).AsSpan());
            GC.KeepAlive(kept);
        }

        NativeMemoryBudget shared = new(6_000_000);
        using NativeWorkspace<byte> first = new(shared, 3_000_000);
        using NativeWorkspace<byte> second = new(shared, 3_000_000);
        Assert.Equal(6_000_000, shared.CaptureStatistics().CommittedBytes);
    }

    // A budget that traces keeps nothing, so tracing never changes when it refuses.
    [Fact]
    public void ATracedBudgetFreesItsLargeSegment()
    {
        NativeMemoryBudget budget = new(Capacity, traceCapacity: 16);
        nint address;
        using (NativeArena arena = new(budget, 0, NativeMemoryReturn.Reuse))
        {
            address = Address(arena.ScratchUninitialized<byte>(Bytes).AsSpan());
        }

        Assert.False(NativeLargeBlocks.HoldsForTest((void*)address));
        AssertSettled(budget);
    }

    // The statistics through rent, return, trim and dispose, with a block
    // taken from the cache by the second pool.
    [Fact]
    public void BudgetStatisticsStayExactThroughRentReturnTrimAndDispose()
    {
        NativeMemoryBudget budget = new(Capacity);
        long peak = 0;
        for (int cycle = 1; cycle <= 4; cycle++)
        {
            using NativePool<byte> pool = new(budget, 0, 0, NativeMemoryReturn.Reuse);
            using (Pooled<byte> lease = pool.RentUninitialized(Bytes))
            {
                NativeMemoryBudgetStatistics rented = budget.CaptureStatistics();
                Assert.Equal(1, rented.ActiveAllocationCount);
                Assert.Equal(pool.GetStatistics().RetainedBytes, rented.CommittedBytes);
                Assert.Equal(0, rented.ReservedBytes);
                Assert.Equal(cycle, rented.AllocationCount);
                Assert.Equal(cycle - 1, rented.FreeCount);
                peak = Math.Max(peak, rented.CommittedBytes);
            }

            Assert.Equal(1, budget.CaptureStatistics().ActiveAllocationCount);
            if (cycle % 2 == 0)
            {
                Assert.True(pool.TrimRetainedMemory() > 0);
                NativeMemoryBudgetStatistics trimmed = budget.CaptureStatistics();
                Assert.Equal(0, trimmed.CommittedBytes);
                Assert.Equal(0, trimmed.ActiveAllocationCount);
                Assert.Equal(cycle, trimmed.FreeCount);
            }
        }

        NativeMemoryBudgetStatistics last = budget.CaptureStatistics();
        Assert.Equal(peak, last.PeakCommittedBytes);
        Assert.Equal(peak, last.PeakAdmittedBytes);
        AssertSettled(budget);
        Assert.Equal(last.AllocationCount, last.FreeCount);
    }

    // A kept block is charged to nobody: a budget with room for one block
    // admits the next owner while the last one's block waits in the cache.
    [Fact]
    public void AKeptBlockIsNotChargedToTheBudget()
    {
        NativeMemoryBudget budget = new(Bytes + 65536);
        for (int cycle = 0; cycle < 4; cycle++)
        {
            using NativeArena arena = new(budget, 0, NativeMemoryReturn.Reuse);
            arena.ScratchUninitialized<byte>(Bytes).AsSpan()[^1] = 1;
        }

        using NativeRegion other = new(budget, 0, NativeMemoryReturn.Reuse);
        other.LeaseUninitialized<byte>(Bytes).AsSpan()[^1] = 1;
        Assert.Equal(0, budget.CaptureStatistics().RejectedAllocationCount);
    }

    private static void AssertSettled(NativeMemoryBudget budget)
    {
        // Storage kept for the next owner on this thread stays charged; take it back.
        NativeEndedThreads.ReleaseKeptFor(budget);
        NativeMemoryBudgetStatistics statistics = budget.CaptureStatistics();
        Assert.Equal(0, statistics.CommittedBytes);
        Assert.Equal(0, statistics.ReservedBytes);
        Assert.Equal(0, statistics.ActiveAllocationCount);
        Assert.Equal(statistics.AllocationCount, statistics.FreeCount);
        Assert.True(statistics.PeakCommittedBytes <= statistics.PeakAdmittedBytes);
        Assert.True(statistics.PeakAdmittedBytes <= statistics.CapacityBytes);
    }

    private static bool ReusedWithinAttempts(Func<nint> use)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            nint first = use();
            if (NativeLargeBlocks.HoldsForTest((void*)first) && use() == first)
            {
                return true;
            }
        }

        return false;
    }

    private static nint Address(Span<byte> span) => (nint)Unsafe.AsPointer(ref span[0]);
}
