using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

// A budget commits the bytes its owners asked for, whatever the thread parked before.
// NativeSharingTests saw 1,024,000 committed for a 1,000,000-byte budgeted builder when a
// 1000*1024-byte unbudgeted transfer block had been parked on the same thread
// (NativeBuilderReuseTests.ParkedBlocksStayWithinThePerThreadByteCeiling). Each case runs on a
// fresh thread so only the block parked here can be reused. The depot switch is process-wide.
[Collection(ProcessCounterGroup.Name)]
public sealed unsafe class BudgetParkedReuseTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABudgetedBuilderCommitsItsOwnCapacityAfterALargerBlockWasParked(bool depotDisabled)
    {
        long committed = -1;
        NativeBuilderControl<byte>.DepotDisabledForTest = depotDisabled;
        try
        {
            _ = TestThread.Run(() =>
            {
                NativeTransfer<byte> parked = NativeTransfer<byte>.Create(1000 * 1024, 1);
                parked.Dispose();
                NativeMemoryBudget budget = new(2_000_000);
                NativeTransfer<byte>? result;
                using (NativeBuilder<byte> builder = new(budget, 1_000_000))
                {
                    builder.Append(42);
                    result = builder.Complete();
                }

                committed = budget.CaptureStatistics().CommittedBytes;
                NativeTransfer<byte> owned = NativeTransfer<byte>.Move(ref result);
                owned.Dispose();
            });
        }
        finally
        {
            NativeBuilderControl<byte>.DepotDisabledForTest = false;
        }

        Assert.Equal(1_000_000, committed);
    }

    // The large-block cache is process-wide (blocks of 256 KiB or more; an arena keeps a dedicated large
    // segment there). A budgeted owner that takes a larger kept block must not
    // charge its budget more than it asked for, or the commit depends on what other threads returned.
    [Fact]
    public void ABudgetedBuilderCommitsItsOwnCapacityAfterALargerBlockWasKept()
    {
        NativeMemoryBudget first = new(16_000_000);
        nint kept;
        using (NativeArena arena = new(first, 0, NativeMemoryReturn.Reuse))
        {
            kept = (nint)Unsafe.AsPointer(ref arena.ScratchUninitialized<byte>((3 * 1024 * 1024) + 4096).AsSpan()[0]);
        }

        Assert.True(NativeLargeBlocks.HoldsForTest((void*)kept));
        NativeMemoryBudget second = new(16_000_000);
        NativeTransfer<byte>? result;
        using (NativeBuilder<byte> builder = new(second, 3_000_000))
        {
            builder.Append(42);
            result = builder.Complete();
        }

        long committed = second.CaptureStatistics().CommittedBytes;
        NativeTransfer<byte> owned = NativeTransfer<byte>.Move(ref result);
        owned.Dispose();
        Assert.Equal(3_000_000, committed);
    }

    // Two owners of one budget each reach their full share after a larger block was kept: the first
    // must not take the larger block and leave the second short.
    [Fact]
    public void TwoBudgetedBuildersEachReachTheirShareAfterALargerBlockWasKept()
    {
        nint kept = KeepLargeSegment(new NativeMemoryBudget(16_000_000));
        Assert.True(NativeLargeBlocks.HoldsForTest((void*)kept));
        NativeMemoryBudget shared = new(6_000_000);
        using NativeBuilder<byte> first = new(shared, 3_000_000);
        using NativeBuilder<byte> second = new(shared, 3_000_000);
        first.Append(1);
        second.Append(2);
        Assert.Equal(6_000_000, shared.CaptureStatistics().CommittedBytes);
    }

    // Unbudgeted owners still take a longer kept block (up to twice their length): a dedicated large
    // segment 8 KiB shorter than the kept one reuses it.
    [Fact]
    public void AnUnbudgetedArenaTakesAKeptBlockUpToTwiceItsLength()
    {
        nint kept = KeepLargeSegment(null);
        Assert.True(NativeLargeBlocks.HoldsForTest((void*)kept));
        using NativeArena arena = new(0, NativeMemoryReturn.Reuse);
        nint taken = (nint)Unsafe.AsPointer(ref arena.ScratchUninitialized<byte>((3 * 1024 * 1024) - 4096).AsSpan()[0]);
        Assert.Equal(kept, taken);
    }

    private static nint KeepLargeSegment(NativeMemoryBudget? budget)
    {
        using NativeArena arena = budget is null
            ? new(0, NativeMemoryReturn.Reuse)
            : new(budget, 0, NativeMemoryReturn.Reuse);
        return (nint)Unsafe.AsPointer(ref arena.ScratchUninitialized<byte>((3 * 1024 * 1024) + 4096).AsSpan()[0]);
    }
}
