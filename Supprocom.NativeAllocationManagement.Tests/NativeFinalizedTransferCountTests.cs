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

        using (NativeTransfer<int> disposed = NativeTransfer<int>.Create(4, 1))
        {
        }

        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        Assert.Equal(before + 1, NativeMemoryDiagnostics.Snapshot().FinalizedTransferCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Leak()
    {
        _ = NativeTransfer<int>.Create(4, 1);
    }
}
