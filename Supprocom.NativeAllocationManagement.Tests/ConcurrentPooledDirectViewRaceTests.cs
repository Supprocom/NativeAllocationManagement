namespace Supprocom.NativeAllocationManagement.Tests;

// Verifies whether ConcurrentPooled<T> operations without admission remain safe
// when ReturnLease or pool disposal races an in-flight call with no operation hooks set.
public sealed class ConcurrentPooledDirectViewRaceTests
{
    private const int LeaseLength = 16;
    private const int InitialValue = 42;
    private const int OverwriteValue = 999;
    private const int ClearRaceIterations = 256;

    private readonly struct WaitState(ManualResetEventSlim entered, ManualResetEventSlim release)
    {
        public ManualResetEventSlim Entered { get; } = entered;
        public ManualResetEventSlim Release { get; } = release;
    }

    private readonly struct WaitProcessor : INativeSpanProcessor<int, WaitState, int>
    {
        public static int Invoke(scoped Span<int> values, scoped in WaitState state)
        {
            state.Entered.Set();
            Assert.True(state.Release.Wait(TestDeadline.Hang));
            return values[0];
        }
    }

    [Fact]
    public async Task ReturnLeaseDuringReadRefusesWhileCallbackIsActive()
    {
        using NativeConcurrentPool<int> pool = new();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        using ManualResetEventSlim finished = new();
        long generation = 0;
        long allocationId = 0;
        int observed = 0;
        NativeAllocationInUseException? returnFailure = null;
        bool reusedAndOverwritten = false;

        Task worker = Task.Run(() =>
        {
            try
            {
                ConcurrentPooled<int> lease = pool.Rent(LeaseLength, InitialValue);
                Volatile.Write(ref generation, lease.GenerationForComposite);
                Volatile.Write(ref allocationId, lease.AllocationIdForComposite);
                try
                {
                    observed = lease.Read(view =>
                    {
                        entered.Set();
                        Assert.True(release.Wait(TestDeadline.Hang));
                        return view[0];
                    });
                }
                finally
                {
                    lease.Dispose();
                }
            }
            finally
            {
                finished.Set();
            }
        });

        try
        {
            Assert.True(entered.Wait(TestDeadline.Hang));
            try
            {
                pool.KernelForTransfer.ReturnLease(
                    Volatile.Read(ref generation),
                    Volatile.Read(ref allocationId));
            }
            catch (NativeAllocationInUseException exception)
            {
                returnFailure = exception;
            }

            if (returnFailure is null)
            {
                using (ConcurrentPooled<int> replacement = pool.Rent(LeaseLength, OverwriteValue))
                {
                    reusedAndOverwritten = replacement.Length == LeaseLength;
                    release.Set();
                    Assert.True(finished.Wait(TestDeadline.Hang));
                }

                await worker.ConfigureAwait(true);
            }
            else
            {
                release.Set();
                await worker.ConfigureAwait(true);
            }
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            returnFailure is not null,
            $"ReturnLease succeeded during an active Read (reusedAndOverwritten={reusedAndOverwritten}, observed={observed}).");
        Assert.Equal(InitialValue, observed);
    }

    [Fact]
    public async Task ReturnLeaseDuringProcessRefusesWhileCallbackIsActive()
    {
        using NativeConcurrentPool<int> pool = new();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        using ManualResetEventSlim finished = new();
        WaitState state = new(entered, release);
        long generation = 0;
        long allocationId = 0;
        int observed = 0;
        NativeAllocationInUseException? returnFailure = null;
        bool reusedAndOverwritten = false;

        Task worker = Task.Run(() =>
        {
            try
            {
                ConcurrentPooled<int> lease = pool.Rent(LeaseLength, InitialValue);
                Volatile.Write(ref generation, lease.GenerationForComposite);
                Volatile.Write(ref allocationId, lease.AllocationIdForComposite);
                try
                {
                    observed = lease.Process<WaitState, int, WaitProcessor>(LeaseLength, in state);
                }
                finally
                {
                    lease.Dispose();
                }
            }
            finally
            {
                finished.Set();
            }
        });

        try
        {
            Assert.True(entered.Wait(TestDeadline.Hang));
            try
            {
                pool.KernelForTransfer.ReturnLease(
                    Volatile.Read(ref generation),
                    Volatile.Read(ref allocationId));
            }
            catch (NativeAllocationInUseException exception)
            {
                returnFailure = exception;
            }

            if (returnFailure is null)
            {
                using (ConcurrentPooled<int> replacement = pool.Rent(LeaseLength, OverwriteValue))
                {
                    reusedAndOverwritten = replacement.Length == LeaseLength;
                    release.Set();
                    Assert.True(finished.Wait(TestDeadline.Hang));
                }

                await worker.ConfigureAwait(true);
            }
            else
            {
                release.Set();
                await worker.ConfigureAwait(true);
            }
        }
        finally
        {
            release.Set();
        }

        Assert.True(
            returnFailure is not null,
            $"ReturnLease succeeded during an active Process (reusedAndOverwritten={reusedAndOverwritten}, observed={observed}).");
        Assert.Equal(InitialValue, observed);
    }

    [Fact]
    public async Task OwnerDisposalDuringReadRefusesWhileLeaseIsActive()
    {
        using NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();

        Task worker = Task.Run(() =>
        {
            ConcurrentPooled<int> lease = pool.Rent(LeaseLength, InitialValue);
            try
            {
                int value = lease.Read(view =>
                {
                    entered.Set();
                    Assert.True(release.Wait(TestDeadline.Hang));
                    return view[0];
                });
                Assert.Equal(InitialValue, value);
            }
            finally
            {
                lease.Dispose();
            }
        });

        try
        {
            Assert.True(entered.Wait(TestDeadline.Hang));
            Assert.Throws<NativeAllocationInUseException>(pool.Dispose);
        }
        finally
        {
            release.Set();
            await worker.ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task ClearAgainstReturnLeaseCompletesWithoutUnexpectedFailure()
    {
        using NativeConcurrentPool<int> pool = new();
        for (int iteration = 0; iteration < ClearRaceIterations; iteration++)
        {
            using ManualResetEventSlim ready = new();
            using ManualResetEventSlim go = new();
            long generation = 0;
            long allocationId = 0;

            Task worker = Task.Run(() =>
            {
                ConcurrentPooled<int> lease = pool.Rent(LeaseLength, InitialValue);
                Volatile.Write(ref generation, lease.GenerationForComposite);
                Volatile.Write(ref allocationId, lease.AllocationIdForComposite);
                ready.Set();
                Assert.True(go.Wait(TestDeadline.Hang));
                try
                {
                    lease.Clear();
                }
                catch (NativeAllocationReturnedException)
                {
                }
                catch (NativeAllocationInUseException)
                {
                }
                finally
                {
                    lease.Dispose();
                }
            });

            Assert.True(ready.Wait(TestDeadline.Hang));
            go.Set();
            try
            {
                pool.KernelForTransfer.ReturnLease(
                    Volatile.Read(ref generation),
                    Volatile.Read(ref allocationId));
            }
            catch (NativeAllocationInUseException)
            {
            }

            await worker.ConfigureAwait(true);
        }
    }
}
