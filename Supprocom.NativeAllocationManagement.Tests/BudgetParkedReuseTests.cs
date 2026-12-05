namespace Supprocom.NativeAllocationManagement.Tests;

// A budget commits the bytes its owners asked for, whatever the thread parked before.
// NativeSharingTests saw 1,024,000 committed for a 1,000,000-byte budgeted builder when a
// 1000*1024-byte unbudgeted transfer block had been parked on the same thread
// (NativeBuilderReuseTests.ParkedBlocksStayWithinThePerThreadByteCeiling). Each case runs on a
// fresh thread so only the block parked here can be reused. The depot switch is process-wide.
[Collection(ProcessCounterGroup.Name)]
public sealed class BudgetParkedReuseTests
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
}
