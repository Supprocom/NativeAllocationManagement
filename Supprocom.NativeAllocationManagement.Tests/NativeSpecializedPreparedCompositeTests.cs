namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeSpecializedPreparedCompositeTests
{
    [Fact]
    public void EveryAccessShapeUnwindsAllEnteredBorrowsWhenTheCallbackThrows()
    {
        using NativePreparedPool<int> pool = new(new NativePoolPreparation(3, 1, 3), budget: null);
        using PreparedPooled<int> a = pool.Rent(1, static writer => writer.Write(7));
        using PreparedPooled<int> b = pool.Rent(1, static writer => writer.Write(11));
        using PreparedPooled<int> c = pool.Rent(1, static writer => writer.Write(13));
        using NativePool<int> regularPool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using Pooled<int> p1 = regularPool.Rent(1, 17);
        using Pooled<int> p2 = regularPool.Rent(1, 19);
        int failures = 0;
        try { NativeLeaseOperations.Access(a, b, static (_, _) => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { failures++; }
        try { NativeLeaseOperations.Access(a, b, c, static (_, _, _) => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { failures++; }
        try { NativeLeaseOperations.Access(p1, p2, static (_, _) => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { failures++; }
        Assert.Equal(3, failures);
        Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
        Assert.Equal(7, a.Read(static view => view[0]));
        Assert.Equal(11, b.Read(static view => view[0]));
        Assert.Equal(13, c.Read(static view => view[0]));
        Assert.Equal(17, p1.Read(static view => view[0]));
        Assert.Equal(19, p2.Read(static view => view[0]));
    }
}
