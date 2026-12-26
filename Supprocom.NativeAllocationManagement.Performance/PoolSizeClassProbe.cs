using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class PoolSizeClassProbe
{
    // UGG override: UGG7001
    // Why: A fixed number of warm-up rentals before measuring; changing it would change what earlier runs can be compared with.
    private const int WarmupIterations = 100_000;
    // UGG override: UGG7001
    // Why: A fixed number of measured rentals; changing it would make results incomparable with earlier runs.
    private const int MeasuredIterations = 2_000_000;
    // UGG override: UGG7001
    // Why: A fixed size of this workload; changing it would make results incomparable with earlier runs.
    private const nuint ReservedBytes = 1_048_576;
    private static readonly NativeLeaseInitializer<byte> InitializeOne =
        static writer => writer.Write(1);

    internal static PoolSizeClassProbeReport Run()
    {
        using NativePool<byte> pool = new(
            preLease: 0,
            preAllocateBytes: ReservedBytes,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        long warmupChecksum = RunIterations(pool, WarmupIterations);
        NativeOwnerStatistics before = pool.GetStatistics();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        Stopwatch clock = Stopwatch.StartNew();
        long checksum = RunIterations(pool, MeasuredIterations);
        clock.Stop();
        long allocated = GC.GetAllocatedBytesForCurrentThread()
            - allocatedBefore;
        NativeOwnerStatistics after = pool.GetStatistics();

        return new PoolSizeClassProbeReport(
            WarmupIterations,
            MeasuredIterations,
            (ulong)ReservedBytes,
            clock.Elapsed.TotalMilliseconds,
            MeasuredOperationsPerSecond:
                MeasuredIterations / clock.Elapsed.TotalSeconds,
            allocated,
            after.FreshSegmentAllocationCount
                - before.FreshSegmentAllocationCount,
            after.RetainedBytes,
            warmupChecksum,
            checksum);
    }

    private static long RunIterations(
        NativePool<byte> pool,
        int iterations)
    {
        long checksum = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Pooled<byte> lease = pool.Rent(1, InitializeOne);
            try
            {
                checksum += lease.Length;
            }
            finally
            {
                lease.Dispose();
            }
        }

        return checksum;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PoolSizeClassProbeReport(
    int WarmupIterations,
    int MeasuredIterations,
    ulong ReservedBytes,
    double ElapsedMilliseconds,
    double MeasuredOperationsPerSecond,
    long ManagedAllocatedBytes,
    long FreshSegmentAllocationDelta,
    long RetainedBytes,
    long WarmupChecksum,
    long MeasuredChecksum);
