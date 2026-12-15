using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeAllocatorBudgetTests
{
    [Fact]
    public void AlignedExtentIncludesKnownBackendRoundingWithoutChangingUsableBytes()
    {
        long expected = OperatingSystem.IsWindows() ? 17 : 64;
        NativeMemoryBudget budget = new(expected);
        using NativePool<byte> pool = new(budget, 0, 17, NativeMemoryReturn.Free);
        NativeOwnerStatistics statistics = pool.GetStatistics();
        Assert.Equal(expected, statistics.RetainedBytes);
        Assert.Equal(17, statistics.UsableCapacityBytes);
        Assert.Equal(expected, budget.CaptureStatistics().CommittedBytes);
        using Pooled<byte> lease = pool.Rent(17, static writer => writer.Fill(3));
        Assert.Equal(17, lease.Capacity);
        Assert.Equal(3, lease.Read(static view => view[16]));
    }

    [Fact]
    public void PoolReturnRetainsChargeUntilItsPhysicalTrim()
    {
        long extent = OperatingSystem.IsWindows() ? sizeof(int) : 64;
        NativeMemoryBudget budget = new(extent);
        using NativePool<int> pool = new(budget, 1, 0, NativeMemoryReturn.Free);
        using (Pooled<int> lease = pool.Rent(1, static writer => writer.Write(42)))
        {
            Assert.Equal(42, lease.Read(static view => view[0]));
        }
        Assert.Equal(extent, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal((nuint)extent, pool.TrimRetainedMemory());
        NativeMemoryBudgetStatistics released = budget.CaptureStatistics();
        Assert.Equal(0, released.CommittedBytes);
        Assert.Equal(1, released.AllocationCount);
        Assert.Equal(1, released.FreeCount);
    }

    [Fact]
    public void PoolCeilingRefusesBeforeInitializerOrNativeFailureConsumption()
    {
        NativeMemoryBudget budget = new(0);
        using NativePool<int> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
        bool initialized = false;
        NativeMemoryTestHooks.FailNextAllocation();
        try
        {
            Assert.Throws<NativeMemoryBudgetExceededException>(() =>
            {
                using Pooled<int> lease = pool.Rent(1, writer =>
                {
                    initialized = true;
                    writer.Fill(7);
                });
            });
            Assert.False(initialized);
            Assert.Throws<NativeAllocationFailedException>(static () => new NativeWorkspace<int>(1));
            Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
            Assert.Equal(0, budget.CaptureStatistics().FailedAllocationCount);
            Assert.Equal(1, budget.CaptureStatistics().RejectedAllocationCount);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
        }
    }

    [Fact]
    public void FastArenaFallsBackWithinACompleteHeaderAndPayloadCeiling()
    {
        long extent = OperatingSystem.IsWindows() ? 64 + sizeof(int) + 3 : 128;
        NativeMemoryBudget budget = new(extent);
        using NativeArena arena = new(budget, 0, NativeMemoryReturn.Free);
        ArenaLease<int> lease = arena.Scratch<int>(1, static writer => writer.Write(42));
        Assert.Equal(42, lease.Read(static view => view[0]));
        Assert.Equal(extent, arena.GetStatistics().RetainedBytes);
        Assert.Equal(extent, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(0, budget.CaptureStatistics().RejectedAllocationCount);
        Assert.True(arena.GetStatistics().UsableCapacityBytes < 4096);
    }

    [Fact]
    public void RegionFallbackChargesItsHeaderAndReleasesAtLexicalExit()
    {
        long extent = OperatingSystem.IsWindows() ? 64 + sizeof(int) : 128;
        NativeMemoryBudget budget = new(extent);
        using (NativeRegion region = new(budget, 0, NativeMemoryReturn.Free))
        {
            Local<int> lease = region.Lease<int>(1, static writer => writer.Write(42));
            Assert.Equal(42, lease.Read(static view => view[0]));
            Assert.Equal(extent, region.GetStatistics().RetainedBytes);
            Assert.Equal(sizeof(int), region.GetStatistics().UsableCapacityBytes);
            Assert.Equal(extent, budget.CaptureStatistics().CommittedBytes);
        }
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(1, budget.CaptureStatistics().FreeCount);
    }

    [Fact]
    public void AllOwnerFamiliesCompeteInTheSameDomain()
    {
        long pooledExtent = OperatingSystem.IsWindows() ? 17 : 64;
        long arenaExtent = OperatingSystem.IsWindows() ? 65 : 128;
        NativeMemoryBudget budget = new(64 + pooledExtent + arenaExtent);
        using NativeWorkspace<int> workspace = new(budget, 16);
        using NativePool<byte> pool = new(budget, 0, 17, NativeMemoryReturn.Free);
        using NativeArena arena = new(budget, 1, NativeMemoryReturn.Free);
        workspace.Initialize(1, static writer => writer.Write(42));
        Assert.Equal(budget.CapacityBytes, budget.CaptureStatistics().CommittedBytes);
        Assert.Throws<NativeMemoryBudgetExceededException>(() => new NativeWorkspace<int>(budget, 1));
        Assert.Equal(1, workspace.Length);
        Assert.Equal((nuint)pooledExtent, pool.TrimRetainedMemory());
        arena.Dispose();
        using (NativeWorkspace<int> extra = new(budget, 16))
        {
            extra.Initialize(1, static writer => writer.Write(7));
            Assert.Equal(128, budget.CaptureStatistics().CommittedBytes);
            Assert.Equal(7, extra.Read(static view => view[0]));
        }
        Assert.Equal(42, workspace.Read(static view => view[0]));
        workspace.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void PartialPoolConstructionFailureReturnsEveryAcquiredCharge()
    {
        long extent = OperatingSystem.IsWindows() ? sizeof(int) : 64;
        NativeMemoryBudget budget = new(extent);
        Assert.Throws<NativeMemoryBudgetExceededException>(() =>
            new NativePool<int>(budget, 1, 4, NativeMemoryReturn.Free));
        NativeMemoryBudgetStatistics statistics = budget.CaptureStatistics();
        Assert.Equal(0, statistics.CommittedBytes);
        Assert.Equal(0, statistics.ReservedBytes);
        Assert.Equal(1, statistics.AllocationCount);
        Assert.Equal(1, statistics.FreeCount);
        Assert.Equal(1, statistics.RejectedAllocationCount);
    }

    [Fact]
    public void ExternalMappedArenaRetainsProviderOwnedExtentWithoutBudgetCharge()
    {
        using AlignedBuffer buffer = new(128);
        NativeMemoryBudget budget = new(64);
        NativeArena arena = new(buffer, 0, new NativeArenaPreparation(128, 0), budget);
        buffer.Dispose();
        ArenaLease<int> lease = arena.Scratch<int>(4, static writer => writer.Fill(42));
        Assert.Equal(42, lease.Read(static view => view[3]));
        NativeOwnerStatistics statistics = arena.GetStatistics();
        Assert.Equal(64, statistics.RetainedBytes);
        Assert.Equal(0, statistics.UsableCapacityBytes);
        Assert.Equal(128, statistics.BorrowedBytes);
        Assert.Equal(0, statistics.RetiredBorrowedBytes);
        Assert.Equal(64, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(1, budget.CaptureStatistics().AllocationCount);
        Assert.Equal(0, buffer.ReleaseCount);
        arena.Dispose();
        Assert.Equal(0, arena.CapturePreparedSnapshot().RetainedBorrowedBytes);
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(1, buffer.ReleaseCount);
    }

    private sealed unsafe class AlignedBuffer : SafeBuffer
    {
        internal AlignedBuffer(nuint bytes) : base(ownsHandle: true)
        {
            SetHandle((IntPtr)NativeMemory.AlignedAlloc(bytes, 64));
            Initialize(bytes);
        }

        internal int ReleaseCount { get; private set; }

        protected override bool ReleaseHandle()
        {
            NativeMemory.AlignedFree((void*)handle);
            ReleaseCount++;
            return true;
        }
    }
}
