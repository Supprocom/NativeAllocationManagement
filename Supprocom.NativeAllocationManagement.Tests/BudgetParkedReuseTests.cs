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
        if (depotDisabled && !NativeBuilderDepotForTest.Disabled)
        {
            TestChildProcess.RunWithSwitch(
                NativeBuilderDepotForTest.Switch,
                typeof(BudgetParkedReuseTests),
                nameof(ABudgetedBuilderCommitsItsOwnCapacityAfterALargerBlockWasParked),
                "true");
            return;
        }

        long committed = -1;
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

    private static nint KeepLargeSegment(NativeMemoryBudget budget)
    {
        using NativeArena arena = new(budget, 0, NativeMemoryReturn.Reuse);
        return (nint)Unsafe.AsPointer(ref arena.ScratchUninitialized<byte>((3 * 1024 * 1024) + 4096).AsSpan()[0]);
    }

    [Fact]
    public void TwoBudgetedTransfersEachReachTheirShareAfterALargerBlockWasParked()
    {
        NativeThreadState worker = TestThread.Run(() =>
        {
            NativeTransfer<byte> larger = NativeTransfer<byte>.Create(200 * 1024, 1);
            object largerControl = larger.ControlForTest()!;
            larger.Dispose();

            NativeMemoryBudget shared = new(200 * 1024);
            NativeTransfer<byte> first = NativeTransfer<byte>.Create(shared, 100 * 1024, 7);
            NativeTransfer<byte> second = NativeTransfer<byte>.CreateUninitialized(shared, 100 * 1024);
            Assert.NotSame(largerControl, first.ControlForTest());
            Assert.NotSame(largerControl, second.ControlForTest());
            Assert.Equal(200 * 1024, shared.CaptureStatistics().CommittedBytes);

            Assert.Throws<NativeMemoryBudgetExceededException>(() => NativeTransfer<byte>.Create(shared, 1, 9));
            Assert.Equal(200 * 1024, shared.CaptureStatistics().CommittedBytes);

            object firstControl = first.ControlForTest()!;
            object secondControl = second.ControlForTest()!;
            first.Dispose();
            second.Dispose();
            Assert.Equal(0, shared.CaptureStatistics().CommittedBytes);

            NativeTransfer<byte> reusedSecond = NativeTransfer<byte>.Create(shared, 100 * 1024, 3);
            NativeTransfer<byte> reusedFirst = NativeTransfer<byte>.CreateUninitialized(shared, 100 * 1024);
            Assert.Same(secondControl, reusedSecond.ControlForTest());
            Assert.Same(firstControl, reusedFirst.ControlForTest());
            Assert.Equal(200 * 1024, shared.CaptureStatistics().CommittedBytes);
            reusedFirst.Dispose();
            reusedSecond.Dispose();
            Assert.Equal(0, shared.CaptureStatistics().CommittedBytes);
        });
        NativeEndedThreads.ReleaseEndedForTest();
        GC.KeepAlive(worker);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The worker failure is rethrown on the test thread.")]
    public void BudgetedTransfersFlowAcrossThreadsThroughTheDepotWithZeroRemainingCharge()
    {
        NativeMemoryTestHooks.Reset();
        const int BlockElements = 100 * 1024;
        const int TotalTransfers = 64;
        NativeMemoryBudget budget = new(32 * 1024 * 1024);
        using System.Collections.Concurrent.BlockingCollection<NativeTransfer<BudgetDepotProbe>> queue = new(boundedCapacity: 8);

        Exception? producerFailure = null;
        NativeThreadState? producerState = null;
        Thread producerThread = new(() =>
        {
            try
            {
                for (int i = 0; i < TotalTransfers; i++)
                {
                    NativeTransfer<BudgetDepotProbe>? created = (i & 1) == 0
                        ? NativeTransfer<BudgetDepotProbe>.Create(budget, BlockElements, new BudgetDepotProbe(0x3C))
                        : CreateWrittenUninitialized(budget, BlockElements, 0x3C);
                    producerState ??= NativeThreadState.Current;
                    queue.Add(NativeTransfer<BudgetDepotProbe>.Move(ref created));
                }
            }
            catch (Exception exception)
            {
                producerFailure = exception;
            }
            finally
            {
                queue.CompleteAdding();
            }
        });
        producerThread.Start();

        NativeThreadState consumer = TestThread.Run(() =>
        {
            foreach (NativeTransfer<BudgetDepotProbe> item in queue.GetConsumingEnumerable())
            {
                Assert.Equal((byte)0x3C, item.Read(static view => view[0].Value));
                item.Dispose();
            }
        });

        Assert.True(producerThread.Join(TimeSpan.FromSeconds(30)));
        if (producerFailure is not null)
        {
            throw new InvalidOperationException("Producer failed.", producerFailure);
        }

        NativeMemoryBudgetStatistics stats = budget.CaptureStatistics();
        Assert.Equal(0, stats.CommittedBytes);
        Assert.Equal(0, stats.ReservedBytes);
        Assert.Equal(0, stats.ActiveAllocationCount);
        long allocations = NativeMemoryTestHooks.Snapshot().AllocationCount;
        Assert.True(allocations <= 24, $"Expected budgeted cross-thread depot reuse (<= 24 physical allocations for {TotalTransfers} transfers), observed {allocations}.");
        NativeEndedThreads.ReleaseEndedForTest();
        NativeBuilderControl<BudgetDepotProbe>.TrimShared(highLoad: true);
        KeptStorage.AssertBalanced<BudgetDepotProbe>(NativeMemoryTestHooks.Snapshot());
        GC.KeepAlive(producerState);
        GC.KeepAlive(consumer);
    }

    private static NativeTransfer<BudgetDepotProbe> CreateWrittenUninitialized(NativeMemoryBudget budget, int count, byte value)
    {
        NativeTransfer<BudgetDepotProbe> transfer = NativeTransfer<BudgetDepotProbe>.CreateUninitialized(budget, count);
        transfer.AsMemory().Span[0] = new BudgetDepotProbe(value);
        return transfer;
    }

    private readonly record struct BudgetDepotProbe(byte Value);
}
