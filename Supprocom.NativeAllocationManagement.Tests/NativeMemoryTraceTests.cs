using System.Reflection;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeMemoryTraceTests
{
    [Fact]
    public void DirectOwnerTraceRecordsActualAdmissionRefusalAndRelease()
    {
        NativeMemoryBudget budget = new(16, traceCapacity: 4);
        long ownerId;
        using (NativeWorkspace<int> workspace = new(budget, 2))
        {
            ownerId = workspace.Id;
            Assert.False(budget.TryReserve(12, out _, ownerId));
        }
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[4];
        Assert.Equal(4, budget.CopyTraceTo(events));
        Assert.Equal(NativeMemoryTraceKind.Admitted, events[0].Kind);
        Assert.Equal(NativeMemoryTraceKind.Allocated, events[1].Kind);
        Assert.Equal(NativeMemoryTraceKind.Rejected, events[2].Kind);
        Assert.Equal(NativeMemoryTraceKind.Released, events[3].Kind);
        Assert.Equal((nuint)12, events[2].RequestedBytes);
        Assert.Equal(8, events[1].CommittedBytes);
        Assert.Equal(0, events[3].CommittedBytes);
        long sequence = 0;
        long timestamp = 0;
        foreach (ref readonly NativeMemoryTraceEvent entry in events)
        {
            Assert.Equal(++sequence, entry.Sequence);
            Assert.True(entry.TimestampTicks >= timestamp);
            timestamp = entry.TimestampTicks;
            Assert.Equal(budget.Id, entry.BudgetId);
            Assert.Equal(ownerId, entry.OwnerId);
        }
    }

    [Fact]
    public void BoundedRingOverwritesOldestAndShortCopiesReturnNewestSuffix()
    {
        NativeMemoryBudget budget = new(1, traceCapacity: 4);
        for (int cycle = 0; cycle < 3; cycle++)
        {
            using NativeWorkspace<byte> workspace = new(budget, 1);
        }
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        Assert.Equal(4, snapshot.TraceCapacity);
        Assert.Equal(4, snapshot.TraceCount);
        Assert.Equal(5, snapshot.DroppedTraceEventCount);
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[4];
        Assert.Equal(4, budget.CopyTraceTo(events));
        Assert.Equal(6, events[0].Sequence);
        Assert.Equal(9, events[3].Sequence);
        Span<NativeMemoryTraceEvent> newest = stackalloc NativeMemoryTraceEvent[2];
        Assert.Equal(2, budget.CopyTraceTo(newest));
        Assert.Equal(8, newest[0].Sequence);
        Assert.Equal(9, newest[1].Sequence);
        Assert.Equal(snapshot, budget.CaptureStatistics());
    }

    [Fact]
    public void DisabledTracingConstructsNoEventsOrManagedExpectedExhaustionState()
    {
        NativeMemoryBudget budget = new(16);
        using NativeWorkspace<int> workspace = new(budget, 4);
        Assert.False(budget.TryReserve(4, out _));
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool admitted = false;
        for (int attempt = 0; attempt < 1024; attempt++)
        {
            admitted |= budget.TryReserve(4, out _);
        }
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.False(admitted);
        Assert.Equal(0, allocatedBytes);
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        Assert.Equal(0, snapshot.TraceCapacity);
        Assert.Equal(0, snapshot.TraceCount);
        Assert.Equal(0, snapshot.DroppedTraceEventCount);
        Assert.Equal(0, budget.CopyTraceTo(Span<NativeMemoryTraceEvent>.Empty));
    }

    [Fact]
    public void LayoutActivationAndMoveKeepTheSameBackingLineage()
    {
        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<int> field = shape.Add<int>(4);
        NativeLayout layout = shape.Build();
        NativeMemoryBudget budget = new(64, traceCapacity: 16);
        Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _));
        long id = permission.Value.Id;
        NativeLayoutOwner? source = NativeLayoutReservation.Activate(ref permission, field, static (w, f) => w.Region(f).Fill(42));
        NativeLayoutOwner moved = NativeLayoutOwner.Move(ref source);
        try
        {
            Assert.Null(source);
            Assert.Equal(id, moved.Id);
            Assert.Equal(42, moved.Read(field, static (view, f) => view.Region(f)[0]));
        }
        finally
        {
            moved.Dispose();
        }
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[16];
        int count = budget.CopyTraceTo(events);
        Assert.Contains(events[..count].ToArray(), static entry => entry.Kind == NativeMemoryTraceKind.Moved);
        Assert.Equal(NativeMemoryTraceKind.UniqueReturned, events[count - 1].Kind);
        foreach (ref readonly NativeMemoryTraceEvent entry in events[..count])
        {
            Assert.Equal(id, entry.OwnerId);
        }
    }

    [Fact]
    public void EmptyLayoutActivationAndMoveKeepIdentityWithoutFabricatingBackingEvents()
    {
        NativeLayout layout = new NativeLayoutBuilder(0).Build();
        NativeMemoryBudget budget = new(0, traceCapacity: 1);
        Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _));
        long id = permission.Value.Id;
        NativeLayoutOwner? source = NativeLayoutReservation.Activate(ref permission, 0, static (_, _) => { });
        Assert.Equal(id, source.Value.Id);
        NativeLayoutOwner moved = NativeLayoutOwner.Move(ref source);
        try
        {
            Assert.Null(source);
            Assert.Equal(id, moved.Id);
        }
        finally
        {
            moved.Dispose();
        }
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        Assert.Equal(0, snapshot.CommittedBytes);
        Assert.Equal(0, snapshot.ReservedBytes);
        Assert.Equal(0, snapshot.AllocationCount);
        Assert.Equal(0, snapshot.FreeCount);
        Assert.Equal(1, snapshot.TraceCount);
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[1];
        Assert.Equal(1, budget.CopyTraceTo(events));
        Assert.Equal(NativeMemoryTraceKind.UniqueReturned, events[0].Kind);
        Assert.Equal((nuint)0, events[0].RequestedBytes);
    }

    [Fact]
    public void FastPoolInitializationProbeReportsTheActualActiveState()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        int observed = 0;
        using Pooled<int> lease = pool.Rent(1, writer =>
        {
            observed = pool.CurrentInitializationCountForTest;
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
            writer.Write(42);
        });
        Assert.Equal(1, observed);
        Assert.Equal(0, pool.CurrentInitializationCountForTest);
        lease.Access(_ =>
        {
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
            using Pooled<int> nested = pool.Rent(1, writer =>
            {
                Assert.Equal(2, pool.CurrentGenerationActiveOperationsForTest);
                writer.Write(7);
            });
            nested.Access(_ => Assert.Equal(2, pool.CurrentGenerationActiveOperationsForTest));
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
        });
        Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
    }

    [Fact]
    public void OwnerSnapshotsKeepIdentityAcrossGenerationChangesAndDisposal()
    {
        using NativeArena first = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeArena second = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        long id = first.Id;
        Assert.True(id > 0);
        Assert.NotEqual(id, second.Id);
        Assert.Equal(id, first.GetStatistics().OwnerId);
        Assert.Equal(id, first.CaptureDiagnosticSnapshot().OwnerId);
        first.Reset();
        Assert.Equal(id, first.Id);
        Assert.Equal(id, first.CaptureDiagnosticSnapshot().OwnerId);
        first.Dispose();
        Assert.Equal(id, first.CaptureDiagnosticSnapshot().OwnerId);
    }

    [Fact]
    public void EnabledTraceCopyAndRepeatedSnapshotDoNotAllocate()
    {
        NativeMemoryBudget budget = new(1, traceCapacity: 4);
        using NativeWorkspace<byte> workspace = new(budget, 1);
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[4];
        _ = budget.CopyTraceTo(events);
        _ = budget.CaptureStatistics();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iteration = 0; iteration < 1024; iteration++)
        {
            _ = budget.CopyTraceTo(events);
            _ = budget.CaptureStatistics();
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void NativeAcquisitionFailureIsTracedSeparatelyFromCeilingRefusal()
    {
        NativeMemoryTestHooks.Reset();
        try
        {
            NativeMemoryBudget budget = new(128, traceCapacity: 8);
            const long ownerId = 51;
            NativeBlock block = NativeBlockAllocator.Allocate(16, "TestOwner", "Allocate", budget, ownerId);
            try
            {
                NativeMemoryTestHooks.FailNextAllocation();
                Assert.Throws<NativeAllocationFailedException>(() =>
                    NativeBlockAllocator.TryResize<byte>(block, 32, 32, "TestOwner", "Reallocate", budget, throwOnBudgetFailure: true, out _, out _, ownerId));
            }
            finally
            {
                NativeBlockAllocator.Free(block);
            }
            Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[8];
            Assert.Equal(5, budget.CopyTraceTo(events));
            Assert.Equal(NativeMemoryTraceKind.Admitted, events[2].Kind);
            Assert.Equal(NativeMemoryTraceKind.AcquisitionFailed, events[3].Kind);
            Assert.Equal(16, events[3].CommittedBytes);
            Assert.Equal(0, events[3].ReservedBytes);
            Assert.Equal(NativeMemoryTraceKind.Released, events[4].Kind);
            Assert.Equal(0, events[4].CommittedBytes);
            foreach (ref readonly NativeMemoryTraceEvent entry in events[..5])
            {
                Assert.Equal(ownerId, entry.OwnerId);
            }
            Assert.Equal(1, budget.CaptureStatistics().FailedAllocationCount);
            Assert.Equal(0, budget.CaptureStatistics().RejectedAllocationCount);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
        }
    }

    [Fact]
    public void TraceSequenceExhaustionCannotBreakAllocationOrRelease()
    {
        NativeMemoryBudget budget = new(1, traceCapacity: 1);
        SetTraceCounter(budget, "_traceSequence", long.MaxValue);
        using (NativeWorkspace<byte> workspace = new(budget, 1))
        {
            Assert.Equal(1, budget.CaptureStatistics().CommittedBytes);
        }
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        Assert.True(snapshot.TraceOverflowed);
        Assert.Equal(3, snapshot.DroppedTraceEventCount);
        Assert.Equal(0, snapshot.TraceCount);
        Assert.Equal(0, snapshot.CommittedBytes);
        Assert.Equal(1, snapshot.FreeCount);
    }

    [Fact]
    public void DroppedEventCounterSaturatesAndDisclosesLostExactness()
    {
        NativeMemoryBudget budget = new(1, traceCapacity: 1);
        SetTraceCounter(budget, "_droppedTraceEventCount", long.MaxValue);
        using (NativeWorkspace<byte> workspace = new(budget, 1))
        {
            Assert.True(budget.CaptureStatistics().TraceOverflowed);
        }
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        Assert.True(snapshot.TraceOverflowed);
        Assert.Equal(long.MaxValue, snapshot.DroppedTraceEventCount);
        Assert.Equal(0, snapshot.CommittedBytes);
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[1];
        Assert.Equal(1, budget.CopyTraceTo(events));
        Assert.Equal(3, events[0].Sequence);
        Assert.Equal(NativeMemoryTraceKind.Released, events[0].Kind);
    }

    [Fact]
    public void FastPoolMetadataCapacitiesDoNotPretendToBeUsageCounts()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        var before = pool.CurrentBankCapacitiesForTest();
        Assert.Equal((0, 0, 0, 0), before);
        Assert.Equal(0, pool.GetStatistics().SegmentCount);
        using Pooled<int> lease = pool.Rent(1, static writer => writer.Write(42));
        var after = pool.CurrentBankCapacitiesForTest();
        Assert.True(after.Slabs > 1);
        Assert.Equal(after.Slabs, after.AvailableSlabs);
        Assert.Equal(1, pool.GetStatistics().SegmentCount);
    }

    [Fact]
    public void FastOwnerIdentitiesAreDistinctAndCarriedIntoStorageSnapshots()
    {
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeRegion region = new();
        using NativeWorkspace<int> workspace = new(1);
        Assert.True(pool.Id > 0);
        Assert.True(arena.Id > pool.Id);
        Assert.True(region.Id > arena.Id);
        Assert.True(workspace.Id > region.Id);
        Assert.Equal(pool.Id, pool.GetStatistics().OwnerId);
        Assert.Equal(arena.Id, arena.GetStatistics().OwnerId);
        Assert.Equal(region.Id, region.GetStatistics().OwnerId);
    }

    [Fact]
    public void TraceEventLayoutRemainsCompactAndBlittable()
    {
        Assert.Equal(112, Unsafe.SizeOf<NativeMemoryTraceEvent>());
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<NativeMemoryTraceEvent>());
    }

    [Fact]
    public void SuccessiveGenerationsKeepOwnerLineageAndDoNotReuseGenerationZero()
    {
        NativeMemoryBudget budget = new(128, traceCapacity: 8);
        const long ownerId = 42;
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationReleased, ownerId, generation: 0, bytes: 64);
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationReleased, ownerId, generation: 1, bytes: 64);
        NativeMemoryTraceEvent[] events = CaptureTrace(budget);
        NativeMemoryTraceEvent first = AssertOne(events, static entry =>
            entry.Kind == NativeMemoryTraceKind.GenerationReleased && entry.Generation == 0);
        NativeMemoryTraceEvent second = AssertOne(events, static entry =>
            entry.Kind == NativeMemoryTraceKind.GenerationReleased && entry.Generation == 1);
        Assert.Equal(ownerId, first.OwnerId);
        Assert.Equal(ownerId, second.OwnerId);
        Assert.True(first.Sequence < second.Sequence);
    }

    [Fact]
    public void DisabledGenerationTracingAddsNeitherPayloadsNorManagedAllocations()
    {
        NativeMemoryBudget budget = new(0);
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationRetired, 1, 0, 0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iteration = 0; iteration < 1_024; iteration++)
        {
            budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationRetired, 1, 0, 0);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, budget.CaptureStatistics().TraceCount);
        Assert.Equal(0, budget.CaptureStatistics().DroppedTraceEventCount);
    }

    private static NativeMemoryTraceEvent[] CaptureTrace(NativeMemoryBudget budget)
    {
        NativeMemoryTraceEvent[] events = new NativeMemoryTraceEvent[64];
        return events[..budget.CopyTraceTo(events)];
    }

    private static NativeMemoryTraceEvent AssertOne(NativeMemoryTraceEvent[] events, Func<NativeMemoryTraceEvent, bool>? predicate = null)
    {
        int matches = 0;
        NativeMemoryTraceEvent result = default;
        foreach (ref readonly NativeMemoryTraceEvent entry in events.AsSpan())
        {
            if (predicate is null || predicate(entry))
            {
                matches++;
                result = entry;
            }
        }
        Assert.Equal(1, matches);
        return result;
    }

    private static void SetTraceCounter(NativeMemoryBudget budget, string name, long value)
    {
        FieldInfo field = typeof(NativeMemoryBudget).GetField(
            name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(budget, value);
    }
}
