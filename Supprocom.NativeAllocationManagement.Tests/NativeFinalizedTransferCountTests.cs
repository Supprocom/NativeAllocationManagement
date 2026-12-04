using System.Runtime.CompilerServices;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeFinalizedTransferCountTests
{
    [Fact]
    public void AnUndisposedTransferCountsOnceWhenTheFinalizerFreesIt()
    {
        NativeMemoryTestHooks.Reset();
        long before = NativeMemoryDiagnostics.Snapshot().FinalizedTransferCount;
        Leak();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        Assert.Equal(before + 1, NativeMemoryDiagnostics.Snapshot().FinalizedTransferCount);

        using NativeConcurrentPool<int> pool = new(preLease: 4);
        using (NativeTransfer<int> disposed = pool.RentTransferable(4, 1))
        {
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        Assert.Equal(before + 1, NativeMemoryDiagnostics.Snapshot().FinalizedTransferCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Leak()
    {
#pragma warning disable CA2000 // The leak is the point.
        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
#pragma warning restore CA2000
        _ = pool.RentTransferable(4, 1);
    }
}
