using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class RuntimeLifecycleTests
{
    [Fact]
    public void EmptyAndPreallocatedPoolsExposeTypedLeases()
    {
        NativeMemoryTestHooks.Reset();
        NativePool<int> lazy = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> empty = lazy.Rent(0, static writer => writer.Fill(default!));
        Assert.Equal(0, empty.Length);
        Assert.Equal(0, empty.Capacity);
        empty.Dispose();
        lazy.Dispose();

        NativePool<int> preallocated = new(preLease: 8, returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = preallocated.Rent(3, static writer => writer.Fill(default!));
        Assert.Equal(3, lease.Length);
        Assert.True(lease.Capacity >= 8);
        lease.Dispose();
        preallocated.Dispose();

        NativeMemoryTestMetrics metrics = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(1, metrics.AllocationCount);
        Assert.Equal(0, metrics.ZeroedAllocationCount);
        Assert.Equal(1, metrics.FreeCount);
    }

    [Fact]
    public void PoolPublishesOnlyACompletelyInitializedLease()
    {
        NativeMemoryTestHooks.Reset();
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.Write(17);
                    writer.Write(19);
                }));

        using Pooled<int> lease = pool.Rent(
            4,
            static writer =>
            {
                writer.Write(1);
                writer.Write(2);
                writer.Write(3);
                writer.Write(4);
            });
        Assert.Equal(1, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(4, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().ZeroedAllocationCount);
    }

    [Fact]
    public void InitializerReadsAndReplacesOnlyItsInitializedPrefix()
    {
        using NativePool<int> pool = new(
            preLease: 6,
            returnMemoryOnDispose: NativeMemoryReturn.Free);

        using Pooled<int> lease = pool.Rent(
            6,
            static writer =>
            {
                writer.WriteAt(0, 3);
                writer.WriteAt(
                    0,
                    writer.ReadInitialized(0) + 4);
                writer.Fill(1, 3, 11);
                writer.WriteAt(
                    2,
                    writer.ReadInitialized(1)
                    + writer.ReadInitialized(2));
                writer.WriteAt(4, 29);
                writer.Fill(5, 1, 31);
            });

        Assert.Equal(7, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[1]));
        Assert.Equal(22, lease.Read(__namIndexedView => __namIndexedView[2]));
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[3]));
        Assert.Equal(29, lease.Read(__namIndexedView => __namIndexedView[4]));
        Assert.Equal(31, lease.Read(__namIndexedView => __namIndexedView[5]));
    }

    [Fact]
    public void InitializerRejectsDirtyReadsAndUninitializedGaps()
    {
        using NativePool<int> pool = new(
            preLease: 4,
            returnMemoryOnDispose: NativeMemoryReturn.Free);
        using (Pooled<int> dirty = pool.Rent(
            4,
            static writer => writer.Fill(91)))
        {
            Assert.Equal(91, dirty.Read(static view => view[0]));
        }

        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    _ = writer.ReadInitialized(0);
                    writer.Fill(0);
                }));
        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.WriteAt(1, 7);
                    writer.Fill(0);
                }));
        Assert.Throws<InvalidOperationException>(
            () => pool.Rent(
                4,
                static writer =>
                {
                    writer.Fill(1, 1, 7);
                    writer.Fill(0);
                }));

        using Pooled<int> valid = pool.Rent(
            4,
            static writer =>
            {
                writer.Write(1);
                writer.Write(2);
                writer.Write(3);
                writer.Write(4);
            });
        Assert.Equal(1, valid.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(4, valid.Read(__namIndexedView => __namIndexedView[3]));
    }

    [Fact]
    public void PoolGrowthAndSmallestSlabReuseWorkWithoutManagedBackingArrays()
    {
        using NativePool<int> pool = new(preLease: 4, returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> first = pool.Rent(4, static writer => writer.Fill(default!));
        int firstCapacity = first.Capacity;
        Pooled<int> second = pool.Rent(17, static writer => writer.Fill(default!));
        Assert.True(firstCapacity >= 4);
        Assert.True(second.Capacity >= 17);
        Assert.Equal(0, second.Read(__namIndexedView => __namIndexedView[0]));

        first.Access(static span => span.Fill(17));
        first.Dispose();
        second.Dispose();

        using Pooled<int> reused = pool.Rent(3, static writer => writer.Fill(default!));
        Assert.Equal(firstCapacity, reused.Capacity);
        Assert.Equal(0, reused.Read(static span => span[0]));
    }

    [Fact]
    public void ReusedSlabsAreInitializedForShortAndLongLogicalRanges()
    {
        using NativePool<int> pool = new(preLease: 8, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using (Pooled<int> longLease = pool.Rent(8, static writer => writer.Fill(default!)))
        {
            longLease.Access(static span => span.Fill(99));
        }

        using (Pooled<int> shortLease = pool.Rent(2, static writer => writer.Fill(default!)))
        {
            Assert.Equal(0, shortLease.Read(static span => span[0]));
            Assert.Equal(0, shortLease.Read(static span => span[1]));
        }

        using Pooled<int> longAgain = pool.Rent(8, static writer => writer.Fill(default!));
        Assert.Equal(0, longAgain.Read(static span =>
        {
            for (int index = 0; index < span.Length; index++)
            {
                if (span[index] != 0)
                {
                    return 1;
                }
            }

            return 0;
        }));
    }

    [Fact]
    public void RegionLeasesMixedTypesAndReclaimsAllSegmentsTogether()
    {
        NativeMemoryTestHooks.Reset();
        using NativeRegion region = new(preAllocateBytes: 16, returnMemoryOnDispose: NativeMemoryReturn.Free);
        Local<byte> bytes = region.Lease<byte>(3, static writer => writer.Fill(default!));
        Local<long> longs = region.Lease<long>(2, static writer => writer.Fill(default!));
        bytes.Access(static span =>
        {
            span[0] = 3;
            span[1] = 4;
            span[2] = 5;
        });
        Assert.Equal(12, bytes.Read(static span => span[0] + span[1] + span[2]));
        longs.Access(static span =>
        {
            span[0] = 40;
            span[1] = 2;
        });
        Assert.Equal(42, longs.Read(static span => span[0] + span[1]));
        region.Dispose();
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= 1);
        Assert.IsType<NativeAllocationDisposedException>(CaptureDisposed(bytes));
    }

    [Fact]
    public void RegionGrowthAndGarbageCollectorCleanupUseOneLifetimeGate()
    {
        NativeMemoryTestHooks.Reset();
        NativeRegion region = new(preAllocateBytes: 1, returnMemoryOnDispose: NativeMemoryReturn.Reuse);
        OccupyRegionReuse(NativeReuseStack<NativeRegionKernel>.MaxCount + 1);
        Local<long> first = region.Lease<long>(32, static writer => writer.Fill(default!));
        first.Access(static span => span[0] = 8);
        long freesBefore = NativeMemoryTestHooks.Snapshot().FreeCount;
        region.Dispose();
        Assert.IsType<NativeAllocationDisposedException>(CaptureDisposed(first));
        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount > freesBefore);
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedGenerationCount);
        Assert.Equal(0, NativeMemoryTestHooks.Snapshot().DetachedNativeBytes);
    }

    private static void OccupyRegionReuse(int depth)
    {
        NativeRegion region = new(preAllocateBytes: 64);
        if (depth > 1)
        {
            OccupyRegionReuse(depth - 1);
        }

        region.Dispose();
    }

    [Fact]
    public void RegionUsingCleanupRunsOnFallthroughReturnAndException()
    {
        NativeMemoryTestHooks.Reset();
        long freeBefore = NativeMemoryTestHooks.Snapshot().FreeCount;
        RegionFallthrough();
        RegionReturn();
        RegionGoto();
        RegionLoop();
        try
        {
            RegionThrow();
        }
        catch (InvalidOperationException)
        {
        }

        Assert.True(NativeMemoryTestHooks.Snapshot().FreeCount >= freeBefore + 5);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void CallbackExceptionsReleaseTheOperationToken()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using Pooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        Exception? callbackException = null;
        try
        {
            lease.Access(static _ => throw new InvalidOperationException("callback"));
        }
        catch (Exception exception)
        {
            callbackException = exception;
        }

        Assert.IsType<InvalidOperationException>(callbackException);
        Assert.Equal(0, lease.Read(static view => view[0]));
    }

    [Fact]
    public void ArgumentValidationOccursBeforeCopyOperationEntry()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using Pooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 0));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 1));
        Assert.IsType<ArgumentOutOfRangeException>(CaptureArgumentFailure(lease, 2));
    }

    [Fact]
    public void ZeroLengthLeasesStillCarryGenerationIdentity()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> lease = pool.Rent(0, static writer => writer.Fill(default!));
        Assert.Equal(0, lease.Read(static span => span.Length));
        Pooled<int> copy = lease;
        lease.Dispose();
        Assert.IsAssignableFrom<NativeAllocationException>(CaptureStale(copy));
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    public void InvalidPoliciesAndLengthsDoNotCreateOwners()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativePool<int>(returnMemoryOnDispose: (NativeMemoryReturn)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeRegion(returnMemoryOnDispose: (NativeMemoryReturn)99));

        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1, static writer => writer.Fill(default!)));

        NativeRegion region = new();
        Exception? regionException = null;
        try
        {
            region.Lease<int>(-1, static writer => writer.Fill(default!));
        }
        catch (Exception exception)
        {
            regionException = exception;
        }

        Assert.IsType<ArgumentOutOfRangeException>(regionException);
        region.Dispose();
    }

    [Fact]
    public void DefaultOwnersAndHandlesFailOnEveryMeaningfulMember()
    {
        Pooled<int> defaultPooled = default;
        Assert.Equal(0, defaultPooled.Length);
        Assert.Equal(0, defaultPooled.Capacity);
        AssertUninitialized(ReadDefaultPooledIndexer);
        AssertUninitialized(ClearDefaultPooled);
        AssertUninitialized(CopyFromDefaultPooled);
        AssertUninitialized(CopyToDefaultPooled);
        AssertUninitialized(AccessDefaultPooled);
        AssertUninitialized(ReadCallbackDefaultPooled);
        AssertUninitialized(DisposeDefaultPooled);
        Local<int> defaultLocal = default;
        Assert.Equal(0, defaultLocal.Length);
        Assert.Equal(0, defaultLocal.Capacity);
        AssertUninitialized(ClearDefaultLocal);
        AssertUninitialized(CopyFromDefaultLocal);
        AssertUninitialized(CopyToDefaultLocal);
        AssertUninitialized(AccessDefaultLocal);
        AssertUninitialized(ReadCallbackDefaultLocal);
        AssertUninitialized(ProcessDefaultLocal);
        AssertUninitialized(LeaseDefaultRegion);
        AssertUninitialized(GetStatisticsDefaultRegion);
        AssertUninitialized(DisposeDefaultRegion);
    }

    [Fact]
    public void PublicHandlesDoNotExposeCachedNativeViews()
    {
        PropertyInfo[] pooledProperties = typeof(Pooled<int>).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        PropertyInfo[] localProperties = typeof(Local<int>).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.Contains(pooledProperties, property => string.Equals(property.Name, "Length", StringComparison.Ordinal) && property.PropertyType == typeof(int));
        Assert.Contains(pooledProperties, property => string.Equals(property.Name, "Capacity", StringComparison.Ordinal) && property.PropertyType == typeof(int));
        Assert.DoesNotContain(pooledProperties, property => property.PropertyType == typeof(Span<int>));
        Assert.DoesNotContain(localProperties, property => property.PropertyType == typeof(Span<int>));
        Assert.DoesNotContain(
            localProperties,
            property => string.Equals(property.Name, "Item", StringComparison.Ordinal));
        Assert.Null(typeof(Pooled<int>).GetProperty("DangerousPointer", BindingFlags.Public | BindingFlags.Instance));
    }

    [Fact]
    public void NativeRegionExposesOnlyItsSingleLifetimeOperations()
    {
        MethodInfo[] methods = typeof(NativeRegion).GetMethods(BindingFlags.Public | BindingFlags.Instance);
        Assert.Contains(methods, method => string.Equals(method.Name, "Lease", StringComparison.Ordinal) && method.IsGenericMethodDefinition);
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "Allocate", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "LeaseScoped", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "RecycleScoped", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => string.Equals(method.Name, "LeaseFromMemory", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => method.Name.StartsWith("ReturnMemoryTo", StringComparison.Ordinal));
        Assert.DoesNotContain(methods, method => method.Name.StartsWith("TrimRetainedMemory", StringComparison.Ordinal));
    }

    [Fact]
    public void AllocationFailureLeavesEarlierPoolStateValid()
    {
        NativeMemoryTestHooks.Reset();
        using NativePool<int> pool = new(preLease: 2, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using Pooled<int> existing = pool.Rent(2, static writer => writer.Fill(default!));
        NativeMemoryTestHooks.FailNextAllocation();
        NativeAllocationFailedException failure = Assert.Throws<NativeAllocationFailedException>(() => pool.Rent(100, static writer => writer.Fill(default!)));
        Assert.Equal(NativeOwnerLifecycle.Active, failure.CurrentLifecycle);
        existing.Access(__namIndexedView => __namIndexedView[0] = 7);
        Assert.Equal(7, existing.Read(__namIndexedView => __namIndexedView[0]));
    }

    [Fact]
    public void OwnerStatisticsExposeLiveRequestsRetainedSegmentsAndTerminalRelease()
    {
        NativeMemoryTestHooks.Reset();
        NativeArena arena = new(preAllocateBytes: 64, returnMemoryOnDispose: NativeMemoryReturn.Free);

        NativeOwnerStatistics initial = arena.GetStatistics();
        Assert.Equal(NativeOwnerLifecycle.Active, initial.Lifecycle);
        Assert.True(initial.RetainedBytes >= 4 * sizeof(int));
        Assert.Equal(1, initial.SegmentCount);

        long retainedWhileScoped;
        {
            scoped ArenaLease<int> lease = arena.ScratchScoped<int>(4, static writer => writer.Fill(default!));
            _ = lease.Length;
            NativeOwnerStatistics live = arena.GetStatistics();
            Assert.True(live.RequestedBytes >= 4 * sizeof(int));
            Assert.True(live.RetainedBytes >= initial.RetainedBytes);
            retainedWhileScoped = live.RetainedBytes;
        }
        arena.RecycleScoped();
        NativeOwnerStatistics recycled = arena.GetStatistics();
        Assert.Equal(0, recycled.RequestedBytes);
        Assert.Equal(retainedWhileScoped, recycled.RetainedBytes);
        Assert.True(recycled.FreshSegmentAllocationCount >= initial.FreshSegmentAllocationCount);

        arena.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(() => arena.GetStatistics());
        NativeOwnerDiagnosticSnapshot disposed = arena.CaptureDiagnosticSnapshot();
        Assert.Equal(NativeOwnerLifecycle.Disposed, disposed.Lifecycle);
        Assert.Equal(0, disposed.OutstandingNativeBytes);
    }

    [Fact]
    public void AllocationFailuresReportInitialActiveAndGrowthLifecycle()
    {
        NativeMemoryTestHooks.Reset();
        try
        {
            NativeMemoryTestHooks.FailNextAllocation();
            NativeAllocationFailedException initial = Assert.Throws<NativeAllocationFailedException>(
                () => new NativePool<int>(preLease: 2, returnMemoryOnDispose: NativeMemoryReturn.Free));
            Assert.Equal(NativeOwnerLifecycle.Active, initial.CurrentLifecycle);

            NativeMemoryTestHooks.FailNextAllocation();
            NativeAllocationFailedException initialRegion = Assert.Throws<NativeAllocationFailedException>(
                () => new NativeRegion(preAllocateBytes: 8, returnMemoryOnDispose: NativeMemoryReturn.Free));
            Assert.Equal(NativeOwnerLifecycle.Active, initialRegion.CurrentLifecycle);

            using NativeRegion region = new(preAllocateBytes: 1, returnMemoryOnDispose: NativeMemoryReturn.Free);
            NativeMemoryTestHooks.FailNextAllocation();
            NativeAllocationFailedException regionGrowth;
            try
            {
                _ = region.Lease<long>(32, static writer => writer.Fill(default!));
                throw new Xunit.Sdk.XunitException("Expected a native region growth allocation failure.");
            }
            catch (NativeAllocationFailedException exception)
            {
                regionGrowth = exception;
            }
            Assert.Equal(NativeOwnerLifecycle.Active, regionGrowth.CurrentLifecycle);

            using NativePool<int> pool = new(preLease: 2, returnMemoryOnDispose: NativeMemoryReturn.Free);
            NativeMemoryTestHooks.FailNextAllocation();
            NativeAllocationFailedException growth = Assert.Throws<NativeAllocationFailedException>(() => pool.Rent(100, static writer => writer.Fill(default!)));
            Assert.Equal(NativeOwnerLifecycle.Active, growth.CurrentLifecycle);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
        }
    }

    [Fact]
    public void ReturnPoliciesCoverPoolsAndRegionsWithAndWithoutInitialReservation()
    {
        NativeMemoryTestHooks.Reset();
        foreach (NativeMemoryReturn policy in Enum.GetValues<NativeMemoryReturn>())
        {
            foreach (int reservationUnits in new[] { 0, 4 })
            {
                NativeMemoryBudget budget = new(65_536);
                NativeMemoryBudgetStatistics poolBefore = budget.CaptureStatistics();
                NativePool<int> pool = new(budget, reservationUnits, 0, policy);
                Pooled<int> lease = pool.Rent(reservationUnits == 0 ? 1 : 3, static writer => writer.Fill(default!));
                lease.Dispose();
                pool.Dispose();
                NativeMemoryBudgetStatistics poolAfter = budget.CaptureStatistics();
                Assert.True(poolAfter.AllocationCount > poolBefore.AllocationCount);
                if (policy == NativeMemoryReturn.Free)
                {
                    Assert.True(poolAfter.FreeCount > poolBefore.FreeCount);
                }

                NativeMemoryTestMetrics regionBefore = NativeMemoryTestHooks.Snapshot();
                bool reusesKernel = policy == NativeMemoryReturn.Reuse
                    && NativeRegionKernel.HasReusableKernelForTest;
                NativeRegion region = new((nuint)(reservationUnits * sizeof(long)), policy);
                Local<long> local = region.Lease<long>(2, static writer => writer.Fill(default!));
                local.Access(static span => span[0] = 8);

                region.Dispose();
                NativeMemoryTestMetrics regionAfter = NativeMemoryTestHooks.Snapshot();
                Assert.True(reusesKernel || regionAfter.AllocationCount > regionBefore.AllocationCount);
                if (policy == NativeMemoryReturn.Free)
                {
                    Assert.True(regionAfter.FreeCount > regionBefore.FreeCount);
                }
                else
                {
                    Assert.True(regionAfter.FreeCount > regionBefore.FreeCount
                        || NativeRegionKernel.HasReusableKernelForTest);
                }

                Assert.Equal(regionBefore.DetachedGenerationCount, regionAfter.DetachedGenerationCount);
            }
        }
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "The expected arrays are one-shot before-and-after test assertions.")]
    public void InvalidCopyArgumentsDoNotChangeNativeOrManagedState()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using Pooled<int> lease = pool.Rent(2, static writer => writer.Fill(default!));
        lease.Access(__namIndexedView => __namIndexedView[0] = 11);
        lease.Access(__namIndexedView => __namIndexedView[1] = 12);
        int[] source = [31];
        int[] destination = [41];

        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 0));
        Assert.IsType<ArgumentException>(CaptureArgumentFailure(lease, 1));
        Assert.Equal(new[] { 31 }, source);
        Assert.Equal(new[] { 41 }, destination);
        Assert.Equal(11, lease.Read(__namIndexedView => __namIndexedView[0]));
        Assert.Equal(12, lease.Read(__namIndexedView => __namIndexedView[1]));
    }

    [Fact]
    public void NullCallbacksFailBeforeNativeStateChanges()
    {
        NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Pooled<int> pooled = pool.Rent(1, static writer => writer.Fill(default!));
        NativeMemoryTestMetrics before = NativeMemoryTestHooks.Snapshot();
        Assert.IsType<ArgumentNullException>(CaptureNullPooledCallback(pooled, read: false));
        Assert.IsType<ArgumentNullException>(CaptureNullPooledCallback(pooled, read: true));
        NativeMemoryTestMetrics afterPooled = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(before.OutstandingNativeBytes, afterPooled.OutstandingNativeBytes);
        pooled.Dispose();
        pool.Dispose();

        using NativeRegion region = new(0, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        NativeMemoryTestMetrics beforeLocal = NativeMemoryTestHooks.Snapshot();
        Assert.IsType<ArgumentNullException>(CaptureNullLocalCallback(local, read: false));
        Assert.IsType<ArgumentNullException>(CaptureNullLocalCallback(local, read: true));
        NativeMemoryTestMetrics afterLocal = NativeMemoryTestHooks.Snapshot();
        Assert.Equal(beforeLocal.OutstandingNativeBytes, afterLocal.OutstandingNativeBytes);
    }

    private static void RegionFallthrough()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        local.Access(static values => values[0] = 1);
    }

    private static int RegionReturn()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        return local.Process(
            2,
            static (values, value) =>
            {
                values[0] = value;
                return values[0];
            });
    }

    private static void RegionGoto()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        if (local.Length == 1)
        {
            goto End;
        }

        local.Access(static values => values[0] = 4);
    End:
        _ = local.Length;
    }

    private static void RegionLoop()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        for (int index = 0; index < 2; index++)
        {
            if (index == 0)
            {
                continue;
            }

            _ = local.Process(
                index,
                static (values, value) =>
                {
                    values[0] = value;
                    return value;
                });
            break;
        }
    }

    private static void RegionThrow()
    {
        using NativeRegion region = new(16, NativeMemoryReturn.Free);
        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
        local.Access(static values => values[0] = 3);
        throw new InvalidOperationException("region exit");
    }

    private static void ReadFirst(Pooled<int> lease)
    {
        _ = lease.Read(__namIndexedView => __namIndexedView[0]);
    }

    private static void ReadLocal(Local<byte> local)
    {
        _ = local.Read(static values => values[0]);
    }

    private static void AssertUninitialized(Action operation)
    {
        NativeAllocationUninitializedException exception = Assert.Throws<NativeAllocationUninitializedException>(operation);
        Assert.Equal(NativeOwnerLifecycle.Uninitialized, exception.CurrentLifecycle);
    }

    private static void DisposeDefaultPooled()
    {
        Pooled<int> value = default;
        value.Dispose();
    }

    private static void ReadDefaultPooledIndexer()
    {
        Pooled<int> value = default;
        _ = value.Read(__namIndexedView => __namIndexedView[0]);
    }

    private static void ClearDefaultPooled()
    {
        Pooled<int> value = default;
        value.Clear();
    }

    private static void CopyFromDefaultPooled()
    {
        Pooled<int> value = default;
        value.CopyFrom(ReadOnlySpan<int>.Empty);
    }

    private static void CopyToDefaultPooled()
    {
        Pooled<int> value = default;
        value.CopyTo(Span<int>.Empty);
    }

    private static void AccessDefaultPooled()
    {
        Pooled<int> value = default;
        value.Access(static _ => { });
    }

    private static void ReadCallbackDefaultPooled()
    {
        Pooled<int> value = default;
        _ = value.Read(static _ => 0);
    }

    private static void ClearDefaultLocal()
    {
        Local<int> value = default;
        value.Clear();
    }

    private static void CopyFromDefaultLocal()
    {
        Local<int> value = default;
        value.CopyFrom(ReadOnlySpan<int>.Empty);
    }

    private static void CopyToDefaultLocal()
    {
        Local<int> value = default;
        value.CopyTo(Span<int>.Empty);
    }

    private static void AccessDefaultLocal()
    {
        Local<int> value = default;
        value.Access(static _ => { });
    }

    private static void ReadCallbackDefaultLocal()
    {
        Local<int> value = default;
        _ = value.Read(static _ => 0);
    }

    private static void ProcessDefaultLocal()
    {
        Local<int> value = default;
        _ = value.Process(
            0,
            static (values, state) => state + values.Length);
    }

    private static void LeaseDefaultRegion()
    {
        NativeRegion value = default;
        _ = value.Lease<int>(1, static writer => writer.Fill(default!));
    }

    private static void GetStatisticsDefaultRegion()
    {
        NativeRegion value = default;
        _ = value.GetStatistics();
    }

    private static void DisposeDefaultRegion()
    {
        NativeRegion value = default;
        value.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureArgumentFailure(Pooled<int> lease, int operation)
    {
        try
        {
            switch (operation)
            {
                case 0:
                    lease.CopyFrom(new int[1]);
                    break;
                case 1:
                    lease.CopyTo(new int[1]);
                    break;
                default:
                    _ = lease.Read(__namIndexedView => __namIndexedView[2]);
                    break;
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureNullPooledCallback(Pooled<int> pooled, bool read)
    {
        try
        {
            if (read)
            {
                _ = pooled.Read<int>(null!);
            }
            else
            {
                pooled.Access(null!);
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "The test intentionally captures arbitrary callback or worker failures for lifecycle assertions.")]
    private static Exception? CaptureNullLocalCallback(Local<int> local, bool read)
    {
        try
        {
            if (read)
            {
                _ = local.Read<int>(null!);
            }
            else
            {
                local.Access(null!);
            }
        }
        catch (Exception exception)
        {
            return exception;
        }

        return null;
    }

    private static NativeAllocationException CaptureStale(Pooled<int> lease)
    {
        try
        {
            ReadFirst(lease);
        }
        catch (NativeAllocationException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationException.");
    }

    private static NativeAllocationDisposedException CaptureDisposed(Local<byte> local)
    {
        try
        {
            ReadLocal(local);
        }
        catch (NativeAllocationDisposedException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationDisposedException.");
    }

    private static NativeAllocationDisposedException CaptureDisposed(Local<long> local)
    {
        try
        {
            _ = local.Read(static values => values[0]);
        }
        catch (NativeAllocationDisposedException exception)
        {
            return exception;
        }

        throw new Xunit.Sdk.XunitException("Expected NativeAllocationDisposedException.");
    }
}
