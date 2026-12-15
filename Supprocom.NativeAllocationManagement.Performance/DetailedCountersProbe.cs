using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

// Reports which counters a fresh process records with its startup switch state.
internal static class DetailedCountersProbe
{
    internal static int Run()
    {
        long liveOutstanding;
        using (NativeWorkspace<int> workspace = new(preLease: 64))
        {
            liveOutstanding = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        }

        using (NativePool<int> pool = new(preLease: 8, returnMemoryOnDispose: NativeMemoryReturn.Free))
        {
            using Pooled<int> lease = pool.Rent(8, 1);
            lease.Clear();
            lease.CopyFrom([1, 2, 3, 4, 5, 6, 7, 8]);
        }

        NativeMemoryBudget probeBudget = new(4096);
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
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"enabled={NativeMemoryDiagnostics.DetailedCountersEnabled} allocations={snapshot.AllocationCount} frees={snapshot.FreeCount} clears={snapshot.StorageClearCount} copied={snapshot.CopiedBytes} prepOccupied={preparedOccupied} prepSlotPeak={preparedSlotPeak} prepRents={preparedRents} arenaUsed={preparedOrdinaryUsed} arenaPeak={preparedArenaPeak} arenaScratches={preparedScratches} live={liveOutstanding} outstanding={snapshot.OutstandingNativeBytes}"));
        return 0;
    }
}
