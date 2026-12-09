using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;
using Supprocom.NativeAllocationManagement.Performance;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(ProcessCounterGroup.Name)]
public sealed class VoxelHandoffBenchmarkTests
{
    private static void Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        NativeEndedThreads.ReleaseEndedForTest();
    }

    [VoxelDemonstrationFact]
    public void NativeUploadMatchesListMaterializationAndBlockCopy()
    {
        List<uint> source = VoxelHandoffBenchmark.CreateVoxelWords(
            8_192,
            0x51A7);
        byte[] managed = VoxelHandoffBenchmark.CreateManagedUpload(source);

        Assert.Equal(source.Count * sizeof(uint), managed.Length);
        Assert.True(VoxelHandoffBenchmark.VerifyNativeUpload(source, managed));
    }

    [VoxelDemonstrationFact]
    public async Task ManagedAndNativeWorkersProduceEquivalentEvidence()
    {
        Settle();
        VoxelHandoffBenchmarkOptions options = new(
            WordCount: 8_192,
            Iterations: 4,
            WarmupIterations: 8,
            SampleCount: 2,
            Seed: 0x51A7);

        VoxelHandoffWorkerEvidence managed =
            await VoxelHandoffBenchmark.RunWorkerAsync(
                VoxelHandoffImplementation.Managed,
                options).ConfigureAwait(false);
        VoxelHandoffWorkerEvidence native =
            await VoxelHandoffBenchmark.RunWorkerAsync(
                VoxelHandoffImplementation.Native,
                options).ConfigureAwait(false);

        Assert.True(managed.ExactParity);
        Assert.True(native.ExactParity);
        Assert.Equal(managed.ExactOutputSha256, native.ExactOutputSha256);
        Assert.Equal(managed.Checksum, native.Checksum);
        Assert.Equal(managed.LogicalBytes, native.LogicalBytes);
        Assert.True(native.NativeRetainedBytes >= options.WordCount * sizeof(uint));
        Assert.Equal(0, native.NativeFreshSegmentAllocationDelta);
    }

    [VoxelDemonstrationFact]
    public void NativePreparationCoversEverySimultaneousChannelOwner()
    {
        Settle();
        VoxelHandoffBenchmark.PrepareNativeHandoffStorage(8_192);
        long preparedAllocations = NativeMemoryTestHooks.Snapshot().AllocationCount;
        using (NativeTransfer<uint> consumed = NativeTransfer<uint>.Create(8_192, 43u))
        using (NativeTransfer<uint> queued = NativeTransfer<uint>.Create(8_192, 47u))
        using (NativeTransfer<uint> produced = NativeTransfer<uint>.Create(8_192, 53u))
        {
            Assert.Equal(preparedAllocations, NativeMemoryTestHooks.Snapshot().AllocationCount);
            Assert.Equal(43u, consumed.Read(static view => view[8_191]));
            Assert.Equal(47u, queued.Read(static view => view[8_191]));
            Assert.Equal(53u, produced.Read(static view => view[8_191]));
        }
    }

    [VoxelDemonstrationFact]
    public void OnePreleasedPayloadDoesNotCoverTheChannelOwnershipBound()
    {
        Settle();
        NativeStorageReuse.InvalidateCurrentThreadForTest();
        NativeTransfer<uint>.Create(8_192, 41u).Dispose();
        long initialAllocations = NativeMemoryTestHooks.Snapshot().AllocationCount;
        using NativeTransfer<uint> consumed = NativeTransfer<uint>.Create(8_192, 43u);
        using NativeTransfer<uint> queued = NativeTransfer<uint>.Create(8_192, 47u);
        using NativeTransfer<uint> produced = NativeTransfer<uint>.Create(8_192, 53u);
        Assert.True(NativeMemoryTestHooks.Snapshot().AllocationCount > initialAllocations);
    }

    [VoxelDemonstrationFact]
    public async Task NativeWorkerWithMinimalWarmupHasNoMeasuredBackingGrowth()
    {
        Settle();
        VoxelHandoffWorkerEvidence evidence = await VoxelHandoffBenchmark.RunWorkerAsync(
            VoxelHandoffImplementation.Native,
            new VoxelHandoffBenchmarkOptions(WordCount: 8_192, Iterations: 32, WarmupIterations: 1, SampleCount: 2, Seed: 0x51A7)).ConfigureAwait(false);
        Assert.True(evidence.ExactParity);
        Assert.Equal(0, evidence.NativeFreshSegmentAllocationDelta);
        Assert.True(evidence.SetupMilliseconds > 0);
        Assert.True(evidence.NativeRetainedBytes >= 3L * 8_192 * sizeof(uint));
    }

    [VoxelDemonstrationFact]
    public async Task PairedBenchmarkRejectsAnOddSampleCount()
    {
        VoxelHandoffBenchmarkOptions options = new(
            WordCount: 1_024,
            Iterations: 1,
            WarmupIterations: 1,
            SampleCount: 3,
            Seed: 1);

        await Assert.ThrowsAsync<ArgumentException>(
            () => VoxelHandoffBenchmark.RunPairedAsync(options)).ConfigureAwait(false);
    }

    [VoxelDemonstrationFact]
    public void PairedBenchmarkBalancesFirstPosition()
    {
        VoxelHandoffImplementation[] order = Enumerable.Range(0, 6)
            .Select(VoxelHandoffBenchmark.GetFirstImplementation)
            .ToArray();

        Assert.Equal(3, order.Count(value => value == VoxelHandoffImplementation.Managed));
        Assert.Equal(3, order.Count(value => value == VoxelHandoffImplementation.Native));
        Assert.Equal(VoxelHandoffImplementation.Managed, order[0]);
        Assert.Equal(VoxelHandoffImplementation.Native, order[1]);
    }
}
