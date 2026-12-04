namespace Supprocom.NativeAllocationManagement.Tests;

// A filled rent on a thread without a cache for the pool takes the slow path.
// The hook runs as that rent returns its published lease. A pool-wide release
// there ends the lease; its block may serve another thread's rent, which the
// first rent must not write afterwards. The hook is process-wide, so these run alone.
[Collection(ProcessCounterGroup.Name)]
public sealed class NativeConcurrentFilledRentReleaseTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(NativeMemoryReturn.Free)]
    [InlineData(NativeMemoryReturn.Reuse)]
    public void ASlowFilledRentWritesNothingAfterAPoolWideRelease(NativeMemoryReturn policy)
    {
        using NativeConcurrentPool<int> pool = new(preLease: 16);
        using ManualResetEventSlim rented = new(false);
        using ManualResetEventSlim firstReturned = new(false);
        int wrong = -1;
        Exception? failure = null;
        Thread other = new(() => failure = Capture(() =>
        {
            // The only slab, released to the next generation, serves this rent.
            using ConcurrentPooled<int> second = pool.Rent(16, 2);
            rented.Set();
            Assert.True(firstReturned.Wait(Timeout));
            wrong = second.Read(static view => CountOther(view.AsSpan(), 2));
        }));
        NativeMemoryTestHooks.SetAfterSlowFilledRent(() =>
        {
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
            if (policy == NativeMemoryReturn.Free)
            {
                pool.ReleaseLeasesToNativeMemory();
            }
            else
            {
                pool.ReleaseLeasesToGarbageCollector();
            }

            other.Start();
            Assert.True(rented.Wait(Timeout));
        });
        try
        {
            ConcurrentPooled<int> first = pool.Rent(16, 1);
            firstReturned.Set();
            Assert.True(other.Join(Timeout));
            Assert.Null(failure);
            Assert.Equal(0, wrong);
            Assert.IsType<NativeAllocationReturnedException>(ReadFailure(first));
        }
        finally
        {
            firstReturned.Set();
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
        }
    }

    // Returning the memory instead ends the generation: Free releases the
    // block's segment, Reuse detaches it. The lease the rent returns is ended.
    [Theory]
    [InlineData(NativeMemoryReturn.Free)]
    [InlineData(NativeMemoryReturn.Reuse)]
    public void ASlowFilledRentReturnsAnEndedLeaseAfterTheMemoryReturns(NativeMemoryReturn policy)
    {
        using NativeConcurrentPool<int> pool = new(preLease: 16);
        NativeMemoryTestHooks.SetAfterSlowFilledRent(() =>
        {
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
            if (policy == NativeMemoryReturn.Free)
            {
                pool.ReturnMemoryToNativeMemory();
            }
            else
            {
                pool.ReturnMemoryToGarbageCollector();
            }
        });
        try
        {
            ConcurrentPooled<int> first = pool.Rent(16, 1);
            Assert.IsType<NativeAllocationReturnedException>(ReadFailure(first));
        }
        finally
        {
            NativeMemoryTestHooks.SetAfterSlowFilledRent(null);
        }
    }

    private static NativeAllocationException? ReadFailure(scoped ConcurrentPooled<int> lease)
    {
        try
        {
            _ = lease.Read(static view => view[0]);
            return null;
        }
        catch (NativeAllocationException exception)
        {
            return exception;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A worker's failure is asserted on the test thread.")]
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
