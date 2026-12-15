using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using Supprocom.NativeAllocationManagement.Performance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class PerformanceWorkingSetTests
{
    private const long TransientBytes = 128 * 1024 * 1024;
    // OS RSS/high-water reads are separately sampled and can differ slightly.
    private const long ObservationToleranceBytes = 4 * 1024 * 1024;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkerCapturesReleasedTransientPeak(bool native)
    {
        using Process process = Process.GetCurrentProcess();
        long priorPeak = CreateReleasedTransientPeak(process);
        PooledRegressionWorkerEvidence evidence = PooledPerformanceRegression.RunWorker(
            native ? PooledRegressionImplementation.Pooled : PooledRegressionImplementation.ArrayPool,
            PooledPerformanceRegression.DefaultOptions with { WorkerCount = 1, Iterations = 2, WarmupIterations = 1, SampleCount = 2 });
        Assert.True(evidence.ExactParity);
        long reportedPeak = evidence.PeakObservedWorkingSetBytes;
        long before = evidence.WorkingSetBeforeBytes;
        long after = evidence.WorkingSetAfterBytes;

        Assert.True(priorPeak > Math.Max(before, after) + TransientBytes / 2,
            "The actual released transient extent must exceed both worker endpoints.");
        Assert.True(reportedPeak > Math.Max(before, after) + TransientBytes / 2,
            "Endpoint maxima cannot satisfy the process-lifetime peak contract.");
        Assert.InRange(reportedPeak, priorPeak - ObservationToleranceBytes, long.MaxValue);
    }

    private static long CreateReleasedTransientPeak(Process process)
    {
        using (MemoryMappedFile mapping = MemoryMappedFile.CreateNew(null, TransientBytes))
        using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, TransientBytes, MemoryMappedFileAccess.ReadWrite))
        {
            for (long offset = 0; offset < TransientBytes; offset += Environment.SystemPageSize)
                view.Write(offset, (byte)0x5a);
        }

        process.Refresh();
        return process.PeakWorkingSet64;
    }
}
