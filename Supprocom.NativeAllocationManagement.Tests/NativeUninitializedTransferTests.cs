using System.Runtime.CompilerServices;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeUninitializedTransferTests
{
    [Fact]
    public void AnUninitializedTransferableKeepsEarlierContentsAndIsAccounted()
    {
        using NativeConcurrentPool<int> pool = new(preLease: 16);
        using (NativeTransfer<int> first = pool.RentTransferable(16, 7))
        {
        }

        NativeTransfer<int> second = pool.RentTransferableUninitialized(16);
        Assert.Equal(16, second.Read(static view => view.Length));
        Assert.Equal(7, second.Read(static view => view[0]));
        Assert.Equal(64, pool.GetStatistics().RequestedBytes);
        second.Dispose();
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
    }

    [Fact]
    public async Task AnUninitializedTransferableMovesToAnotherThreadAndReturns()
    {
        using NativeConcurrentPool<long> pool = new(preLease: 8);
        NativeTransfer<long>? source = pool.RentTransferableUninitialized(8);
        source.Value.Access(static view => view.AsSpan().Fill(9));
        NativeTransfer<long> moved = NativeTransfer<long>.Move(ref source);
        long sum = await Task.Run(() =>
        {
            using (moved)
            {
                return moved.Read(static view => view.AsSpan().ToArray().Sum());
            }
        });
        Assert.Equal(72, sum);
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
    }
}
