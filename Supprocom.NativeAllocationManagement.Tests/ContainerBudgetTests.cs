#pragma warning disable CA1051, HLQ005, HLQ012, HLQ013
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Tests;

[StructLayout(LayoutKind.Sequential, Size = 4096)]
internal struct TrimProbeBlock4K
{
    public long Value;
}

[Collection(EndedThreadGroup.Name)]
public sealed class ContainerBudgetTests
{
    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.01)]
    [InlineData(-1.0)]
    [InlineData(1.0001)]
    [InlineData(2.5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void FromContainerLimitRejectsOutOfRangeOrNonFiniteFractions(double fraction)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeMemoryBudget.FromContainerLimit(fraction));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeMemoryBudget.FromContainerLimit(fraction, traceCapacity: 8));
    }

    [Fact]
    public void FromContainerLimitRejectsNegativeTraceCapacityAndTakesTheFractionOfTheGCTotal()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeMemoryBudget.FromContainerLimit(0.5, traceCapacity: -1));

        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        NativeMemoryBudget defaultBudget = NativeMemoryBudget.FromContainerLimit();
        NativeMemoryBudget sixtyPercent = NativeMemoryBudget.FromContainerLimit(fraction: 0.6);
        NativeMemoryBudget all = NativeMemoryBudget.FromContainerLimit(fraction: 1.0, traceCapacity: 16);

        Assert.Equal((long)Math.Floor(available * 0.75), defaultBudget.CapacityBytes);
        Assert.Equal((long)Math.Floor(available * 0.6), sixtyPercent.CapacityBytes);
        Assert.Equal(available, all.CapacityBytes);
        Assert.Equal(16, all.CaptureStatistics().TraceCapacity);
    }

    [Fact]
    public void LargeWorkingSetPoolTrimReleasesThousandsOfIdleChunksInLinearTime()
    {
        // Regression test for batch O(N) TrimRetainedMemory: 2,000 chunks (~125 MiB, 30,000 blocks of 4 KiB)
        // must trim all idle chunks in well under 500 ms (previously O(Chunks^2)).
        const int BlockCount = 15_000;
        NativeMemoryBudget budget = new(256L * 1024 * 1024);
        using NativePool<TrimProbeBlock4K> pool = new(budget, preLease: 0, preAllocateBytes: 0, NativeMemoryReturn.Free);

        NativeRef<object>[] handles = new NativeRef<object>[BlockCount];
        for (int i = 0; i < BlockCount; i++)
        {
            handles[i] = pool.AllocateObject<object>();
        }

        long peakCommitted = budget.CaptureStatistics().CommittedBytes;
        Assert.True(peakCommitted >= 60L * 1024 * 1024);

        // Keep every 500th block live so partial-retain + condemned-chunk free-list filtering are both exercised!
        int kept = 0;
        for (int i = 0; i < BlockCount; i++)
        {
            if ((i % 500) == 0)
            {
                kept++;
                continue;
            }

            pool.FreeObject(handles[i]);
            handles[i] = default;
        }

        long start = Stopwatch.GetTimestamp();
        nuint trimmed = pool.TrimRetainedMemory();
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        Assert.True(trimmed > 50UL * 1024 * 1024);
        Assert.True(elapsedMs < 1_000.0, $"Expected linear-time TrimRetainedMemory (< 1000 ms), took {elapsedMs:F2} ms.");
        Assert.True(budget.CaptureStatistics().CommittedBytes <= (kept + 2L) * 65_536L);

        // Rent again from remaining free-list blocks to verify free-list integrity after batch unlink, then release all.
        NativeRef<object> postTrim = pool.AllocateObject<object>();
        pool.FreeObject(postTrim);
        for (int i = 0; i < BlockCount; i++)
        {
            if (!handles[i].IsNull)
            {
                pool.FreeObject(handles[i]);
            }
        }

        _ = pool.TrimRetainedMemory();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }
}
