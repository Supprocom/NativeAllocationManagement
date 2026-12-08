using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

// Reports which counters a fresh process records with its startup switch state.
internal static class DetailedCountersProbe
{
    internal static int Run()
    {
        long liveOutstanding;
        using (NativeBuilder<int> builder = new(preLease: 64))
        {
            builder.Append(1);
            liveOutstanding = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        }

        using (NativePool<int> pool = new(preLease: 8, returnMemoryOnDispose: NativeMemoryReturn.Free))
        {
            using Pooled<int> lease = pool.Rent(8, 1);
            lease.Clear();
            lease.CopyFrom([1, 2, 3, 4, 5, 6, 7, 8]);
        }

        NativeMemoryBudget probeBudget = new(4096);
        int transferPeakBorrow;
        if (!probeBudget.TryReserve<short>(4, out NativeMemoryReservation<short>? reservation, out _))
        {
            throw new InvalidOperationException("Budget reservation failed.");
        }

        using (NativeTransfer<short> transfer = NativeMemoryReservation<short>.Activate(ref reservation, static w => w.Fill(3)))
        {
            _ = transfer.Read(static view => view[0]);
            transferPeakBorrow = transfer.CaptureSnapshot().PeakBorrowCount;
        }

        int preparedOccupied;
        int preparedSlotPeak;
        long preparedRents;
        using (NativePreparedPool<short> preparedPool = new(new NativePoolPreparation(2, 4, 2), probeBudget))
        {
            using (PreparedPooled<short> slot = preparedPool.Rent(4, 5))
            {
                preparedOccupied = preparedPool.CapturePreparedSnapshot().OccupiedSlotCount;
            }

            NativePreparedPoolStatistics poolStats = preparedPool.CapturePreparedSnapshot();
            preparedSlotPeak = poolStats.PeakOccupiedSlotCount;
            preparedRents = poolStats.SuccessfulRentCount;
        }

        long preparedOrdinaryUsed;
        long preparedArenaPeak;
        long preparedScratches;
        using (NativeArena preparedArena = new(new NativeArenaPreparation(64, 0), probeBudget))
        {
            _ = preparedArena.Scratch<short>(4, 7);
            preparedOrdinaryUsed = preparedArena.CapturePreparedSnapshot().OrdinaryUsedBytes;
            preparedArena.Reset();
            NativePreparedArenaStatistics arenaStats = preparedArena.CapturePreparedSnapshot();
            preparedArenaPeak = arenaStats.PeakOrdinaryUsedBytes;
            preparedScratches = arenaStats.SuccessfulScratchCount;
        }

        NativeMemoryStatistics snapshot = NativeMemoryDiagnostics.Snapshot();
        long kept = NativeKeptEvidence.InCurrentEpoch<int>().Bytes;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"enabled={NativeMemoryDiagnostics.DetailedCountersEnabled} allocations={snapshot.AllocationCount} frees={snapshot.FreeCount} clears={snapshot.StorageClearCount} copied={snapshot.CopiedBytes} transferPeak={transferPeakBorrow} prepOccupied={preparedOccupied} prepSlotPeak={preparedSlotPeak} prepRents={preparedRents} arenaUsed={preparedOrdinaryUsed} arenaPeak={preparedArenaPeak} arenaScratches={preparedScratches} live={liveOutstanding} kept={kept} outstanding={snapshot.OutstandingNativeBytes}"));
        return 0;
    }

    internal static int RunTransferBorrowBench(int operations)
    {
        using NativeTransfer<int> transfer = NativeTransfer<int>.Create(16, 7);
        for (int warm = 0; warm < 200_000; warm++)
        {
            _ = transfer.Read(static view => view[0]);
        }

        TimeSpan cpuBefore = Environment.CpuUsage.TotalTime;
        long start = Stopwatch.GetTimestamp();
        long sum = 0;
        for (int i = 0; i < operations; i++)
        {
            sum += transfer.Read(static view => view[0]);
        }

        double wallMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        double cpuMs = (Environment.CpuUsage.TotalTime - cpuBefore).TotalMilliseconds;
        string load = File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "n/a";
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"ops={operations} wall_ms={wallMs:F3} cpu_ms={cpuMs:F3} wall_ns={wallMs * 1e6 / operations:F3} cpu_ns={cpuMs * 1e6 / operations:F3} sum={sum} load=\"{load}\""));
        return 0;
    }
}
