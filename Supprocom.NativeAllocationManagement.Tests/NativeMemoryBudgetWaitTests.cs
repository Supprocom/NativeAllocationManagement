using System.Diagnostics;

namespace Supprocom.NativeAllocationManagement.Tests;

// TryReserve with a timeout waits for released capacity; the plain TryReserve
// never waits.
public sealed class NativeMemoryBudgetWaitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    [Fact]
    public void AWaitWithRoomAdmitsAtOnce()
    {
        NativeMemoryBudget budget = new(64);
        Assert.True(budget.TryReserve<byte>(64, Patience, CancellationToken.None, out NativeMemoryReservation<byte>? permission, out var reason));
        Assert.Equal(NativeMemoryAdmissionExhaustionReason.None, reason);
        permission!.Value.Dispose();
    }

    [Fact]
    public void AWaitTimesOutWithTheCapacityReasonAndOneRefusal()
    {
        NativeMemoryBudget budget = new(64);
        Assert.True(budget.TryReserve<byte>(64, out NativeMemoryReservation<byte>? held, out _));
        long started = Stopwatch.GetTimestamp();
        Assert.False(budget.TryReserve<byte>(1, TimeSpan.FromMilliseconds(100), CancellationToken.None, out NativeMemoryReservation<byte>? none, out var reason));
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(90));
        Assert.Null(none);
        Assert.Equal(NativeMemoryAdmissionExhaustionReason.NativeByteCapacity, reason);
        Assert.Equal(1, budget.CaptureStatistics().RejectedAllocationCount);
        held!.Value.Dispose();
    }

    [Fact]
    public void AZeroTimeoutDoesNotWait()
    {
        NativeMemoryBudget budget = new(64);
        Assert.True(budget.TryReserve<byte>(64, out NativeMemoryReservation<byte>? held, out _));
        long started = Stopwatch.GetTimestamp();
        Assert.False(budget.TryReserve<byte>(1, TimeSpan.Zero, CancellationToken.None, out _, out _));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));
        held!.Value.Dispose();
    }

    [Fact]
    public void ADisposedReservationReleasesTheWaiter()
    {
        NativeMemoryBudget budget = new(64);
        Assert.True(budget.TryReserve<byte>(64, out NativeMemoryReservation<byte>? held, out _));
        Task<bool> waiter = Task.Run(() =>
        {
            bool admitted = budget.TryReserve<byte>(64, Patience, CancellationToken.None, out NativeMemoryReservation<byte>? permission, out _);
            permission?.Dispose();
            return admitted;
        });
        WaitUntilWaiting(waiter);
        held!.Value.Dispose();
        Assert.True(waiter.Wait(Patience));
        Assert.True(waiter.Result);
    }

    [Fact]
    public void AReleasedOwnerChargeReleasesTheWaiter()
    {
        NativeMemoryBudget budget = new(1 << 20);
        NativeArena arena = new(budget, 0, NativeMemoryReturn.Free);
        arena.ScratchUninitialized<byte>(1000).AsSpan()[0] = 1;
        long charged = budget.CaptureStatistics().CommittedBytes;
        Assert.True(charged > 0);
        Task<bool> waiter = Task.Run(() =>
        {
            bool admitted = budget.TryReserve<byte>((int)((1 << 20) - charged + 1), Patience, CancellationToken.None, out NativeMemoryReservation<byte>? permission, out _);
            permission?.Dispose();
            return admitted;
        });
        WaitUntilWaiting(waiter);
        arena.Dispose();
        Assert.True(waiter.Wait(Patience));
        Assert.True(waiter.Result);
    }

    [Fact]
    public void ACancelledWaitThrows()
    {
        NativeMemoryBudget budget = new(64);
        Assert.True(budget.TryReserve<byte>(64, out NativeMemoryReservation<byte>? held, out _));
        using CancellationTokenSource source = new();
        Task waiter = Task.Run(() => budget.TryReserve<byte>(1, Patience, source.Token, out _, out _));
        WaitUntilWaiting(waiter);
        source.Cancel();
        AggregateException failure = Assert.Throws<AggregateException>(() => waiter.Wait(Patience));
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => budget.TryReserve<byte>(1, Patience, cancelled.Token, out _, out _));
        held!.Value.Dispose();
    }

    [Fact]
    public void AnInvalidTimeoutIsRefused()
    {
        NativeMemoryBudget budget = new(64);
        Assert.Throws<ArgumentOutOfRangeException>(() => budget.TryReserve<byte>(1, TimeSpan.FromMilliseconds(-2), CancellationToken.None, out _, out _));
    }

    // Many threads reserve and release against room for three: none misses a
    // wake-up, so every one finishes well before the timeout.
    [Fact]
    public void ManyThreadsReservingAndReleasingNeverMissAWakeUp()
    {
        NativeMemoryBudget budget = new(3 * 64);
        const int Threads = 8;
        const int Rounds = 300;
        int admissions = 0;
        Task[] tasks = new Task[Threads];
        for (int thread = 0; thread < Threads; thread++)
        {
            tasks[thread] = Task.Factory.StartNew(() =>
            {
                for (int round = 0; round < Rounds; round++)
                {
                    Assert.True(budget.TryReserve<byte>(64, Patience, CancellationToken.None, out NativeMemoryReservation<byte>? permission, out _));
                    Interlocked.Increment(ref admissions);
                    Assert.True(budget.CaptureStatistics().ReservedBytes <= 3 * 64);
                    permission!.Value.Dispose();
                }
            }, TaskCreationOptions.LongRunning);
        }

        Assert.True(Task.WaitAll(tasks, TimeSpan.FromSeconds(9)));
        Assert.Equal(Threads * Rounds, admissions);
        NativeMemoryBudgetStatistics statistics = budget.CaptureStatistics();
        Assert.Equal(0, statistics.ReservedBytes);
        Assert.Equal(0, statistics.CommittedBytes);
        Assert.True(statistics.PeakAdmittedBytes <= 3 * 64);
    }

    private static void WaitUntilWaiting(Task waiter)
    {
        // The waiter is blocked once it has had time to refuse and wait.
        Assert.False(waiter.Wait(200));
    }
}
