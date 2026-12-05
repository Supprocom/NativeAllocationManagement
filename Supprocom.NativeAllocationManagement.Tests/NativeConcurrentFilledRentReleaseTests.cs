namespace Supprocom.NativeAllocationManagement.Tests;

// A filled rent on a thread without a cache for the pool takes the slow path.
// The hook runs as that rent returns its published lease. A pool-wide call
// there is refused, because the lease is out, so the block can serve no other
// rent and the fill stays whole. The hook is process-wide, so these run alone.
[Collection(ProcessCounterGroup.Name)]
public sealed class NativeConcurrentFilledRentReleaseTests
{
    [Theory]
    [InlineData(nameof(NativeConcurrentPool<int>.ReleaseLeasesToNativeMemory))]
    [InlineData(nameof(NativeConcurrentPool<int>.ReleaseLeasesToGarbageCollector))]
    [InlineData(nameof(NativeConcurrentPool<int>.ReturnMemoryToNativeMemory))]
    [InlineData(nameof(NativeConcurrentPool<int>.ReturnMemoryToGarbageCollector))]
    public void APoolWideCallBetweenPublicationAndFillIsRefusedAndTheFillStaysWhole(string call)
    {
        using NativeConcurrentPool<int> pool = new(preLease: 16);
        Exception? refusal = null;
        NativeMemoryTestHooks.SetAfterSlowFilledRent(() =>
        {
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
            refusal = Capture(() => PoolWide(pool, call));
        });
        try
        {
            using (ConcurrentPooled<int> first = pool.Rent(16, 1))
            {
                Assert.IsType<NativeAllocationInUseException>(refusal);
                Assert.Equal(0, first.Read(static view => CountOther(view.AsSpan(), 1)));
            }

            PoolWide(pool, call);
        }
        finally
        {
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
        }
    }

    private static void PoolWide(NativeConcurrentPool<int> pool, string call)
    {
        switch (call)
        {
            case nameof(NativeConcurrentPool<int>.ReleaseLeasesToNativeMemory):
                pool.ReleaseLeasesToNativeMemory();
                break;
            case nameof(NativeConcurrentPool<int>.ReleaseLeasesToGarbageCollector):
                pool.ReleaseLeasesToGarbageCollector();
                break;
            case nameof(NativeConcurrentPool<int>.ReturnMemoryToNativeMemory):
                pool.ReturnMemoryToNativeMemory();
                break;
            default:
                pool.ReturnMemoryToGarbageCollector();
                break;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The refusal is asserted on the test thread.")]
    private static Exception? Capture(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static int CountOther(ReadOnlySpan<int> values, int expected)
    {
        int count = 0;
        foreach (ref readonly int value in values)
        {
            count += value == expected ? 0 : 1;
        }

        return count;
    }
}
