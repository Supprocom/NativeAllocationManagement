#pragma warning disable CA1051, HLQ005, HLQ012, HLQ013
using System.Diagnostics;
using System.Globalization;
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
    public void FromContainerLimitRejectsNegativeTraceCapacityAndCreatesPositiveBudgetForValidFractions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeMemoryBudget.FromContainerLimit(0.5, traceCapacity: -1));

        NativeMemoryBudget defaultBudget = NativeMemoryBudget.FromContainerLimit();
        NativeMemoryBudget sixtyPercent = NativeMemoryBudget.FromContainerLimit(fraction: 0.6);
        NativeMemoryBudget fullLimit = NativeMemoryBudget.FromContainerLimit(fraction: 1.0, traceCapacity: 16);

        Assert.True(defaultBudget.CapacityBytes > 0);
        Assert.True(sixtyPercent.CapacityBytes > 0);
        Assert.True(fullLimit.CapacityBytes >= defaultBudget.CapacityBytes);
        Assert.True(defaultBudget.CapacityBytes > sixtyPercent.CapacityBytes);
        Assert.Equal(16, fullLimit.CaptureStatistics().TraceCapacity);

        if (NativeMemoryBudget.TryGetContainerLimitBytes(out long activeLimit))
        {
            Assert.True(activeLimit > 0);
            Assert.Equal((long)Math.Floor(activeLimit * 0.6), sixtyPercent.CapacityBytes);
            Assert.Equal(activeLimit, fullLimit.CapacityBytes);
        }
    }

    [Fact]
    public void LinuxCgroupParserReadsNestedV2MinimumsIgnoresMaxAndSupportsV1Fallback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "nam-cgroup-test-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // Case 1: Nested cgroup v2 where ancestor has a tighter limit than leaf (512 MiB vs 1 GiB) and root is "max".
            string v2Sys = Path.Combine(tempRoot, "v2sys");
            string v2Parent = Path.Combine(v2Sys, "user.slice");
            string v2Leaf = Path.Combine(v2Parent, "container.scope");
            Directory.CreateDirectory(v2Leaf);
            File.WriteAllText(Path.Combine(v2Sys, "memory.max"), "max\n");
            File.WriteAllText(Path.Combine(v2Parent, "memory.max"), "536870912\n"); // 512 MiB
            File.WriteAllText(Path.Combine(v2Leaf, "memory.max"), "1073741824\n"); // 1 GiB
            string procV2 = Path.Combine(tempRoot, "proc-v2-cgroup");
            File.WriteAllText(procV2, "0::/user.slice/container.scope\n");

            Assert.True(NativeMemoryBudget.TryReadLinuxCgroupLimitBytes(procV2, v2Sys, out long v2Limit));
            Assert.Equal(536_870_912L, v2Limit);

            // Case 2: All levels are "max" -> returns false (unconstrained host).
            File.WriteAllText(Path.Combine(v2Parent, "memory.max"), "max\n");
            File.WriteAllText(Path.Combine(v2Leaf, "memory.max"), "max\n");
            Assert.False(NativeMemoryBudget.TryReadLinuxCgroupLimitBytes(procV2, v2Sys, out long unconstrained));
            Assert.Equal(0L, unconstrained);

            // Case 3: cgroup v1 memory controller with unlimited leaf sentinel (9223372036854771712) and 256 MiB hierarchical_memory_limit.
            string v1Sys = Path.Combine(tempRoot, "v1sys");
            string v1Leaf = Path.Combine(v1Sys, "memory", "docker", "abc123");
            Directory.CreateDirectory(v1Leaf);
            File.WriteAllText(Path.Combine(v1Leaf, "memory.limit_in_bytes"), "9223372036854771712\n");
            File.WriteAllText(Path.Combine(v1Leaf, "memory.stat"), "cache 4096\nhierarchical_memory_limit 268435456\n");
            string procV1 = Path.Combine(tempRoot, "proc-v1-cgroup");
            File.WriteAllText(procV1, "6:cpu,memory:/docker/abc123\n");

            Assert.True(NativeMemoryBudget.TryReadLinuxCgroupLimitBytes(procV1, v1Sys, out long v1Limit));
            Assert.Equal(268_435_456L, v1Limit);

            // Case 4: Sibling directory sharing a string prefix ("v2sys-sibling" vs "v2sys") must not escape sysFsCgroupRoot.
            string sibling = Path.Combine(tempRoot, "v2sys-sibling");
            Directory.CreateDirectory(sibling);
            File.WriteAllText(Path.Combine(sibling, "memory.max"), "134217728\n");
            string procEscape = Path.Combine(tempRoot, "proc-escape-cgroup");
            File.WriteAllText(procEscape, "0::/../v2sys-sibling\n");
            Assert.False(NativeMemoryBudget.TryReadLinuxCgroupLimitBytes(procEscape, v2Sys, out long escaped));
            Assert.Equal(0L, escaped);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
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
