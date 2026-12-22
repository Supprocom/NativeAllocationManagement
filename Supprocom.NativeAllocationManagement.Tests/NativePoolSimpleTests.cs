using System.Reflection;
using System.Collections.Concurrent;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativePoolSimpleTests
{
    [Fact]
    public void RentPublishesOnlyCompleteInitialization()
    {
        using NativePool<int> pool = new(
            preLease: 8,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Pooled<int> lease = pool.Rent(
            8,
            static writer => writer.Fill(17));
        try
        {
            Assert.Equal(8, lease.Length);
            Assert.Equal(8, lease.Capacity);
            Assert.Equal(
                136,
                lease.Read(static view =>
                {
                    int sum = 0;
                    foreach (ref int value in view.AsSpan())
                    {
                        sum += value;
                    }

                    return sum;
                }));
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public void FailedInitializerReturnsTheSlabOnce()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<MarkerException>(() => pool.Rent(
            4,
            static writer =>
            {
                writer.Write(1);
                throw new MarkerException();
            }));

        NativeOwnerStatistics afterFailure = pool.GetStatistics();
        Assert.Equal(0, afterFailure.RequestedBytes);
        Assert.Equal(1, afterFailure.AvailableSegmentCount);

        Pooled<int> lease = pool.Rent(
            4,
            static writer => writer.Fill(9));
        lease.Dispose();
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
    }

    [Fact]
    public void IncompleteInitializerReportsProgressAndReturnsTheSlab()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        InvalidOperationException exception =
            Assert.Throws<InvalidOperationException>(() => pool.Rent(
                4,
                static writer => writer.Write(1)));
        Assert.Equal(
            "The native lease initializer wrote 1 of 4 required elements.",
            exception.Message);

        NativeOwnerStatistics afterFailure = pool.GetStatistics();
        Assert.Equal(0, afterFailure.RequestedBytes);
        Assert.Equal(1, afterFailure.AvailableSegmentCount);

        Pooled<int> lease = pool.Rent(
            4,
            static writer => writer.Fill(9));
        lease.Dispose();
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
    }

    [Fact]
    public void StaleCopyCannotAccessOrReturnAReusedSlab()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> first = pool.Rent(
            4,
            static writer => writer.Fill(1));
        Pooled<int> stale = first;
        first.Dispose();

        Pooled<int> second = pool.Rent(
            4,
            static writer => writer.Fill(2));
        try
        {
            AssertAccessIsReturned(stale);
            AssertDisposeIsReturned(stale);
            Assert.Equal(
                8,
                second.Read(static view =>
                {
                    int sum = 0;
                    foreach (ref int value in view.AsSpan())
                    {
                        sum += value;
                    }

                    return sum;
                }));
        }
        finally
        {
            second.Dispose();
        }
    }

    [Fact]
    public void LeaseTokenExhaustionFailsBeforeSlabStateChanges()
    {
        using NativePool<int> pool = new(
            preLease: 1,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.SetGenFloorForTest(NativePool<int>.RetireGen - 2);

        Pooled<int> finalLease = pool.Rent(
            1,
            static writer => writer.Write(1));
        bool moveRefused = false;
        try
        {
            _ = Pooled<int>.Move(ref finalLease);
        }
        catch (InvalidOperationException)
        {
            moveRefused = true;
        }

        Assert.True(moveRefused);
        finalLease.Dispose();

        NativeOwnerStatistics statistics = pool.GetStatistics();
        Assert.Equal(0, statistics.RequestedBytes);
        Assert.Equal(0, statistics.AvailableSegmentCount);
        using Pooled<int> fresh = pool.Rent(1, static writer => writer.Write(2));
        Assert.Equal(2, fresh.Read(static view => view[0]));
    }

    [Fact]
    public void ActiveBorrowRejectsOwnerDisposal()
    {
        using NativePool<int> pool = new(
            preLease: 1,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(
            1,
            static writer => writer.Write(3));

        lease.Access(view =>
        {
            Assert.Equal(3, view[0]);
            Assert.Throws<InvalidOperationException>(
                () => pool.Dispose());
        });

        lease.Dispose();
    }

    [Fact]
    public void PersistentLeaseProcessesOnlyTheSelectedPrefix()
    {
        using NativePool<int> pool = new(
            preLease: 8,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(
            8,
            static writer => writer.Fill(0));
        try
        {
            int first = lease.Process(
                6,
                4,
                static (values, value) =>
                {
                    values.Fill(value);
                    int sum = 0;
                    foreach (ref int item in values)
                    {
                        sum += item;
                    }

                    return sum;
                });
            int second = lease.Process(
                2,
                7,
                static (values, value) =>
                {
                    values.Fill(value);
                    return values.Length;
                });

            Assert.Equal(24, first);
            Assert.Equal(2, second);
            Assert.Equal(
                [7, 7, 4, 4, 4, 4, 0, 0],
                lease.Read(static view => view.AsSpan().ToArray()));
        }
        finally
        {
            lease.Dispose();
        }
    }

    [Fact]
    public void FailedPersistentProcessReleasesTheBorrow()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(
            4,
            static writer => writer.Fill(0));

        try
        {
            lease.Process<int, int>(
                4,
                1,
                static (values, value) =>
                {
                    values.Fill(value);
                    throw new MarkerException();
                });
            Assert.Fail("The processor failure was not returned.");
        }
        catch (MarkerException)
        {
        }

        Assert.Equal(
            12,
            lease.Process(
                4,
                3,
                static (values, value) =>
                {
                    values.Fill(value);
                    return values.ToArray().Sum();
                }));
        lease.Dispose();
    }

    [Fact]
    public void PersistentProcessRejectsAnInvalidLogicalLength()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(
            4,
            static writer => writer.Fill(0));

        try
        {
            lease.Process(
                -1,
                0,
                static (values, state) => state);
            Assert.Fail("The negative logical length was accepted.");
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        try
        {
            lease.Process(
                5,
                0,
                static (values, state) => state);
            Assert.Fail("The excessive logical length was accepted.");
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        lease.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void CrossThreadUseFailsClosed()
    {
        using NativePool<int> pool = new(
            preLease: 2,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                pool.Dispose();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.IsType<NativeAllocationStateException>(failure);
    }

    [Fact]
    public void TrimFreesOnlyIdleSlabs()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            preAllocateBytes: 24,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        using (Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(1)))
        {
            nuint released = pool.TrimRetainedMemory();
            Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(24), released);
            Assert.Equal((long)NativeAlignedAllocation.GetBackingByteLength(16), pool.GetStatistics().RetainedBytes);
            Assert.Equal(4 * sizeof(int), pool.GetStatistics().UsableCapacityBytes);
        }
        Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(16), pool.TrimRetainedMemory());
        Assert.Equal(0, pool.GetStatistics().RetainedBytes);
    }

    [Fact]
    public void ReturnedSlabCacheDoesNotHideALargerFreeSlab()
    {
        using NativePool<int> pool = new(
            preLease: 8,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> large = pool.Rent(
            8,
            static writer => writer.Fill(1));
        Pooled<int> small = pool.Rent(
            4,
            static writer => writer.Fill(2));
        large.Dispose();
        small.Dispose();
        long freshSegments =
            pool.GetStatistics().FreshSegmentAllocationCount;

        Pooled<int> selected = pool.Rent(
            7,
            static writer => writer.Fill(3));
        try
        {
            Assert.Equal(8, selected.Capacity);
            Assert.Equal(
                freshSegments,
                pool.GetStatistics().FreshSegmentAllocationCount);
        }
        finally
        {
            selected.Dispose();
        }
    }

    [Fact]
    public void ReturnedSlabCacheRejoinsClassesForAnotherLength()
    {
        using NativePool<int> pool = new(
            preLease: 8,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> first = pool.Rent(
            8,
            static writer => writer.Fill(1));
        first.Dispose();
        long freshSegments =
            pool.GetStatistics().FreshSegmentAllocationCount;

        Pooled<int> selected = pool.Rent(
            7,
            static writer => writer.Fill(2));
        try
        {
            Assert.Equal(8, selected.Capacity);
            Assert.Equal(
                freshSegments,
                pool.GetStatistics().FreshSegmentAllocationCount);
        }
        finally
        {
            selected.Dispose();
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "Ordinary Dispose fails on a retired pool; ReleaseRetiredStorage owns cleanup.")]
    public unsafe void ADiagnosticSnapshotOfARetiredPoolReadsNoChunkMemory()
    {
        NativePool<byte> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.Rent(16, 1).Dispose();
        pool.Retire();

        // The first block's generation word, marked as leased. A coordinator may
        // free the chunk at any time now, so the snapshot must not look at it.
        uint* generation = (uint*)(pool.FirstSegmentPointerForTest() + (NativePool<byte>.FirstBlockOffset >> 4));
        uint original = *generation;
        *generation = original | NativePool<byte>.LeasedBit;
        NativeOwnerDiagnosticSnapshot snapshot = pool.CaptureDiagnosticSnapshot();
        *generation = original;

        Assert.Equal(0, snapshot.ActiveRecords);
        Assert.Equal(1, snapshot.RetainedSegmentCount);
        pool.ReleaseRetiredStorage();
    }

    // Rents cycling through sizes take their own class's slab while the slab
    // returned last stays cached: one slab per size, none acquired again.
    [Fact]
    public unsafe void RentsCyclingThroughSizesReuseOneSlabPerSize()
    {
        using NativePool<int> pool = new(
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        int[] lengths = [16, 100, 1000, 5000];
        nint[] addresses = new nint[lengths.Length];
        for (int cycle = 0; cycle < 4; cycle++)
        {
            for (int index = 0; index < lengths.Length; index++)
            {
                using Pooled<int> lease = pool.RentUninitialized(lengths[index]);
                nint address = (nint)System.Runtime.CompilerServices.Unsafe.AsPointer(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetReference(lease.AsSpan()));
                if (cycle == 0)
                {
                    addresses[index] = address;
                }
                else
                {
                    Assert.Equal(addresses[index], address);
                }
            }
        }

        NativeOwnerStatistics statistics = pool.GetStatistics();
        Assert.Equal(lengths.Length, statistics.SegmentCount);
        Assert.Equal(lengths.Length, statistics.FreshSegmentAllocationCount);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "Retire transfers cleanup to ReleaseRetiredStorage on the coordinator thread.")]
    public void RetiredPoolReleasesStorageOnTheCoordinatorThreadOnce()
    {
        NativeMemoryTestHooks.Reset();
        NativePool<int> pool = new(
            preLease: 16,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(
            16,
            static writer => writer.Fill(7));
        lease.Dispose();
        pool.Retire();

        Exception? failure = null;
        Thread coordinator = new(() =>
        {
            try
            {
                pool.ReleaseRetiredStorage();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        coordinator.Start();
        Assert.True(coordinator.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(failure);

        NativeMemoryTestMetrics released =
            NativeMemoryTestHooks.Snapshot();
        Assert.Equal(1, released.AllocationCount);
        Assert.Equal(1, released.FreeCount);
        Assert.Equal(0, released.OutstandingNativeBytes);
        Assert.Throws<InvalidOperationException>(
            pool.ReleaseRetiredStorage);
        Assert.Equal(
            released.FreeCount,
            NativeMemoryTestHooks.Snapshot().FreeCount);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The retired pool is released through ReleaseRetiredStorage, not ordinary Dispose.")]
    public void RetirementRejectsEachActiveWorkerState()
    {
        NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        InvalidOperationException? initializerFailure = null;
        Pooled<int> lease = pool.Rent(
            4,
            writer =>
            {
                initializerFailure = Assert.Throws<InvalidOperationException>(
                    pool.Retire);
                writer.Fill(1);
            });
        Assert.NotNull(initializerFailure);

        Assert.Throws<InvalidOperationException>(pool.Retire);
        lease.Access(values =>
        {
            Assert.Equal(1, values[0]);
            Assert.Throws<InvalidOperationException>(pool.Retire);
        });

        lease.Dispose();
        pool.Retire();
        pool.ReleaseRetiredStorage();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The test requires ordinary Dispose to fail on a retired pool; ReleaseRetiredStorage owns cleanup.")]
    public void RetiredPoolRejectsWorkerOperationsAndOrdinaryDisposal()
    {
        NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.Retire();

        Assert.Throws<NativeAllocationDisposedException>(() => pool.Rent(
            1,
            static writer => writer.Write(1)));
        Assert.Throws<NativeAllocationDisposedException>(
            () => _ = pool.GetStatistics());
        Assert.Throws<NativeAllocationDisposedException>(
            () => _ = pool.TrimRetainedMemory());
        Assert.Throws<NativeAllocationDisposedException>(pool.Retire);
        Assert.Throws<InvalidOperationException>(pool.Dispose);

        pool.ReleaseRetiredStorage();
    }

    [Fact]
    public void RetiredCleanupRejectsMissingRetirement()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<InvalidOperationException>(
            pool.ReleaseRetiredStorage);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "Retired pool storage is released on the owning coordinator thread.")]
    public void OwnerBoundariesRejectTheWrongThread()
    {
        NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentQueue<Exception> failures = new();
        Thread thread = new(() =>
        {
            Capture(() => _ = pool.GetStatistics());
            Capture(() => _ = pool.TrimRetainedMemory());
            Capture(pool.Retire);
            Capture(pool.Dispose);

            void Capture(Action action)
            {
                try
                {
                    action();
                }
                catch (Exception exception)
                {
                    failures.Enqueue(exception);
                }
            }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));

        Assert.Equal(4, failures.Count);
        Assert.All(
            failures,
            static failure => Assert.IsType<
                NativeAllocationStateException>(failure));
        pool.Retire();
        pool.ReleaseRetiredStorage();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "ReleaseRetiredStorage is the required concurrent cleanup path for a retired pool.")]
    public void ConcurrentCoordinatorCleanupFreesStorageOnce()
    {
        NativeMemoryTestHooks.Reset();
        NativePool<int> pool = new(
            preLease: 16,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.Retire();
        ConcurrentQueue<Exception> failures = new();
        Thread[] coordinators = Enumerable.Range(0, 2)
            .Select(_ => new Thread(() =>
            {
                try
                {
                    pool.ReleaseRetiredStorage();
                }
                catch (Exception exception)
                {
                    failures.Enqueue(exception);
                }
            }))
            .ToArray();
        foreach (Thread coordinator in coordinators)
        {
            coordinator.Start();
        }

        foreach (Thread coordinator in coordinators)
        {
            Assert.True(coordinator.Join(TimeSpan.FromSeconds(5)));
        }

        SingleExpected(failures);
        Assert.IsType<InvalidOperationException>(SingleExpected(failures));
        NativeMemoryTestMetrics released =
            NativeMemoryTestHooks.Snapshot();
        Assert.Equal(1, released.FreeCount);
        Assert.Equal(0, released.OutstandingNativeBytes);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void ThreadLocalWorkersRetireBeforeCoordinatorCleanup()
    {
        const int workerCount = 24;
        const int buildCount = 1_179;
        NativeMemoryTestHooks.Reset();
        using ThreadLocal<RetiredPoolWorker> workers = new(
            static () => new RetiredPoolWorker(),
            trackAllValues: true);
        ConcurrentQueue<Exception> failures = new();
        long checksum = 0;
        Thread[] threads = new Thread[workerCount];
        for (int workerIndex = 0; workerIndex < workerCount; workerIndex++)
        {
            int capturedIndex = workerIndex;
            threads[workerIndex] = new Thread(() =>
            {
                try
                {
                    RetiredPoolWorker worker = workers.Value!;
                    for (int build = capturedIndex;
                        build < buildCount;
                        build += workerCount)
                    {
                        Interlocked.Add(
                            ref checksum,
                            worker.Build());
                    }

                    worker.Retire();
                }
                catch (Exception exception)
                {
                    failures.Enqueue(exception);
                }
            });
            threads[workerIndex].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        }

        Assert.Empty(failures);
        Assert.Equal(buildCount * 2L, checksum);
        Assert.Equal(workerCount, workers.Values.Count);
        foreach (RetiredPoolWorker worker in workers.Values)
        {
            worker.Dispose();
        }

        NativeMemoryTestMetrics released =
            NativeMemoryTestHooks.Snapshot();
        Assert.Equal(workerCount, released.AllocationCount);
        Assert.Equal(workerCount, released.FreeCount);
        Assert.Equal(0, released.OutstandingNativeBytes);
    }

    [Fact]
    public void AbandonedRetiredPoolUsesFinalizationForEmergencyCleanup()
    {
        NativeMemoryTestHooks.Reset();
        WeakReference abandoned = AbandonRetiredPool();

        for (int attempt = 0;
            attempt < 4 && abandoned.IsAlive;
            attempt++)
        {
            GC.Collect(
                2,
                GCCollectionMode.Forced,
                blocking: true,
                compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(abandoned.IsAlive);
        NativeMemoryTestMetrics released =
            NativeMemoryTestHooks.Snapshot();
        Assert.Equal(1, released.AllocationCount);
        Assert.Equal(1, released.FreeCount);
        Assert.Equal(0, released.OutstandingNativeBytes);
    }

    [Fact]
    public void PoolWorkerHotPathHasNoSynchronizationOrGeneralRecords()
    {
        string source = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "Supprocom.NativeAllocationManagement",
            "NativePoolKernel.cs"));
        string rent = GetSourceRange(
            source,
            "public Pooled<T> Rent(",
            "internal nint EnterBorrow(");
        string access = GetSourceRange(
            source,
            "internal nint EnterBorrow(",
            "internal void ExitBorrow(");
        string returned = GetSourceRange(
            source,
            "internal void Return(",
            "public NativeOwnerStatistics GetStatistics()");

        foreach (string path in new[] { rent, access, returned })
        {
            Assert.DoesNotContain(
                "lock (",
                path,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "Interlocked.",
                path,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "Dictionary<",
                path,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "NativeOperationAdmission",
                path,
                StringComparison.Ordinal);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The test intentionally abandons a retired pool to exercise emergency finalization.")]
    private static WeakReference AbandonRetiredPool()
    {
        NativePool<int> pool = new(
            preLease: 16,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.Retire();
        return new WeakReference(pool);
    }

    private static string GetSourceRange(
        string source,
        string startMarker,
        string endMarker)
    {
        int start = source.IndexOf(
            startMarker,
            StringComparison.Ordinal);
        int end = source.IndexOf(
            endMarker,
            start,
            StringComparison.Ordinal);
        Assert.True(start >= 0);
        Assert.True(end > start);
        return source[start..end];
    }

    private static string FindRepositoryRoot()
        => RepositoryTestPaths.Root;

    private sealed class RetiredPoolWorker : IDisposable
    {
        private const int Capacity = 153_600;
        // Retirement transfers cleanup to ReleaseRetiredStorage in Dispose().
#pragma warning disable CA2213
        private readonly NativePool<short> _pool = new(
            preLease: Capacity,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
#pragma warning restore CA2213

        internal int Build()
        {
            Pooled<short> lease = _pool.Rent(
                Capacity,
                static writer => writer.Fill(1));
            try
            {
                return lease.Read(static values =>
                    values[0] + values[values.Length - 1]);
            }
            finally
            {
                lease.Dispose();
            }
        }

        internal void Retire() => _pool.Retire();

        public void Dispose() => _pool.ReleaseRetiredStorage();
    }

    private sealed class MarkerException : Exception
    {
        public MarkerException()
        {
        }

        public MarkerException(string message)
            : base(message)
        {
        }

        public MarkerException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private static void AssertAccessIsReturned(Pooled<int> lease)
    {
        try
        {
            lease.Access(static view => view.Clear());
            Assert.Fail("The stale lease accessed returned storage.");
        }
        catch (NativeAllocationReturnedException)
        {
        }
    }

    private static void AssertDisposeIsReturned(Pooled<int> lease)
    {
        try
        {
            lease.Dispose();
            Assert.Fail("The stale lease returned storage twice.");
        }
        catch (NativeAllocationReturnedException)
        {
        }
    }
}
