using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeTerminalBudgetCustodyTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 128)]
    [InlineData(1, 0)]
    [InlineData(1, 128)]
    [InlineData(2, 0)]
    [InlineData(2, 128)]
    [InlineData(3, 0)]
    [InlineData(3, 128)]
    [InlineData(8, 0)]
    [InlineData(8, 128)]
    [InlineData(9, 0)]
    [InlineData(9, 128)]
    public void ClosedClassOwnersDoNotKeepReturnedDomainsOrTraceBuffers(int model, int traceCapacity)
    {
        using IDisposable owner = CreateClosedClass(model, traceCapacity,
            out WeakReference<NativeMemoryBudget> budget, out NativeMemoryBudgetStatistics terminal);
        AssertReturned(terminal);
        Assert.Equal(model switch { 8 => 8, 9 => 2, 1 or 3 => 1, _ => 0 }, terminal.AllocationCount);
        Assert.Equal(traceCapacity, terminal.TraceCapacity);
        if (traceCapacity == 0) Assert.Equal(0, terminal.TraceCount);
        Collect();
        Assert.False(IsAlive(budget));
        Assert.Equal(NativeOwnerLifecycle.Disposed, Snapshot(owner).Lifecycle);
        Assert.Equal(0, Snapshot(owner).OutstandingNativeBytes);
        GC.KeepAlive(owner);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 128)]
    [InlineData(true, 0)]
    [InlineData(true, 128)]
    public void ClosedLexicalKernelDoesNotKeepItsReturnedDomain(bool empty, int traceCapacity)
    {
        using NativeRegion owner = CreateClosedRegion(empty, traceCapacity,
            out WeakReference<NativeMemoryBudget> budget, out NativeMemoryBudgetStatistics terminal);
        AssertReturned(terminal);
        Assert.Equal(empty ? 0 : 1, terminal.AllocationCount);
        Collect();
        Assert.False(IsAlive(budget));
        Assert.Equal(NativeOwnerLifecycle.Disposed, RegionSnapshot(in owner).Lifecycle);
        Assert.Equal(0, RegionSnapshot(in owner).OutstandingNativeBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void EmptyActiveOwnersKeepTheirDomainForFutureGrowth(int model)
    {
        using IDisposable owner = CreateClassWithOnlyWeakDomain(model, NativeMemoryReturn.Free,
            out WeakReference<NativeMemoryBudget> budget);
        Collect();
        Assert.True(IsAlive(budget));
        Assert.Equal(0, Observe(budget).CommittedBytes);
        Grow(owner);
        Assert.True(Observe(budget).CommittedBytes > 0);
        AssertReturned(DisposeAndObserve(owner, budget));
        Collect();
        Assert.False(IsAlive(budget));
        GC.KeepAlive(owner);
    }

    [Fact]
    public void FailedPoolClosureDoesNotLoseItsLiveDomain()
    {
        using NativePool<int> owner = (NativePool<int>)CreateClassWithOnlyWeakDomain(0,
            NativeMemoryReturn.Free, out WeakReference<NativeMemoryBudget> budget);
        using (Pooled<int> lease = owner.Rent(1, static writer => writer.Write(42)))
        {
            Assert.Throws<InvalidOperationException>(owner.Dispose);
            Collect();
            Assert.True(IsAlive(budget));
            Assert.True(Observe(budget).CommittedBytes > 0);
            Assert.Equal(42, lease.Read(static view => view[0]));
        }
        AssertReturned(DisposeAndObserve(owner, budget));
        Collect();
        Assert.False(IsAlive(budget));
        GC.KeepAlive(owner);
    }

    // A budgeted pool or plain arena disposed with the garbage-collector policy
    // no longer detaches: a budget that traces keeps nothing for reuse, so the
    // owner frees its storage and the domain is returned at disposal.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TracedFastStorageReturnsItsDomainAtDisposal(int model)
    {
        DisposeTracedOwner(model, out WeakReference<NativeMemoryBudget> budget, out WeakReference<IDisposable> owner);
        Collect();
        Assert.False(IsAlive(budget));
        Assert.False(owner.TryGetTarget(out _));
    }

    // Disposal no longer detaches storage for finalization: a disposed owner
    // keeps it for reuse or frees it. Only an owner that is never disposed
    // leaves its storage, still charged, to its guard's finalizer, which
    // keeps the domain until it returns the storage.
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void AbandonedFastStorageKeepsTheDomainUntilActualFinalizerReturn(int model)
    {
        AbandonHeldOwner(model, out WeakReference<NativeMemoryBudget> budget, out WeakReference<IDisposable> owner);
        Collect();
        Assert.False(IsAlive(budget));
        Assert.False(owner.TryGetTarget(out _));
    }

    [Fact]
    public void PendingUniqueReturnKeepsItsTraceDomainUntilUniqueDispose()
    {
        NativeLayoutOwner owner = CreatePendingLateReturn(out WeakReference<NativeMemoryBudget> budget);
        NativeLayoutOwner stale = owner;
        try
        {
            Collect();
            Assert.True(IsAlive(budget));
            Assert.True(Observe(budget).CommittedBytes > 0);
        }
        finally
        {
            _ = ReturnUniqueAndObserve(owner, budget);
            AssertReturned(Observe(budget));
        }
        Collect();
        Assert.False(IsAlive(budget));
        Assert.Equal(0, stale.CaptureSnapshot().Reservation.OwnedBackingBytes);
        Assert.False(stale.CaptureSnapshot().Reservation.HasReservationReturnObligation);
        GC.KeepAlive(stale);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDisposable CreateClosedClass(int model, int traceCapacity,
        out WeakReference<NativeMemoryBudget> observed, out NativeMemoryBudgetStatistics terminal)
    {
        NativeMemoryBudget budget = new(1_048_576, traceCapacity);
        observed = new(budget);
        IDisposable owner = CreateClass(model, budget, NativeMemoryReturn.Free);
        using (owner) { }
        terminal = budget.CaptureStatistics();
        GC.KeepAlive(budget);
        return owner;
    }

    private static IDisposable CreateClass(int model, NativeMemoryBudget budget, NativeMemoryReturn policy) => model switch
    {
        0 or 1 => new NativePool<int>(budget, model == 0 ? 0 : 4, 0, policy),
        2 or 3 => new NativeArena(budget, model == 2 ? 0U : 64U, policy),
        8 => new NativePreparedPool<int>(new NativePoolPreparation(16, 4, 2), budget),
        9 => new NativeArena(new NativeArenaPreparation(64, 64), budget),
        _ => throw new ArgumentOutOfRangeException(nameof(model))
    };

    private static NativeOwnerDiagnosticSnapshot Snapshot(IDisposable owner) => owner switch
    {
        NativePool<int> pool => pool.CaptureDiagnosticSnapshot(),
        NativePreparedPool<int> pool => pool.CaptureDiagnosticSnapshot(),
        NativeArena arena => arena.CaptureDiagnosticSnapshot(),
        _ => throw new ArgumentException("Unknown owner model.", nameof(owner))
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeRegion CreateClosedRegion(bool empty, int traceCapacity,
        out WeakReference<NativeMemoryBudget> observed, out NativeMemoryBudgetStatistics terminal)
    {
        NativeMemoryBudget budget = new(1_048_576, traceCapacity);
        observed = new(budget);
        using NativeRegion owner = new(budget, empty ? 0U : 64U, NativeMemoryReturn.Free);
        owner.Dispose();
        terminal = budget.CaptureStatistics();
        GC.KeepAlive(budget);
        return owner;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDisposable CreateClassWithOnlyWeakDomain(int model, NativeMemoryReturn policy,
        out WeakReference<NativeMemoryBudget> observed)
    {
        NativeMemoryBudget budget = new(1_048_576, 128);
        observed = new(budget);
        return CreateClass(model, budget, policy);
    }

    private static void Grow(IDisposable owner)
    {
        switch (owner)
        {
            case NativePreparedPool<int> pool:
                using (PreparedPooled<int> lease = pool.Rent(1, static writer => writer.Write(42)))
                    Assert.Equal(42, lease.Read(static view => view[0]));
                break;
            case NativePool<int> pool:
                using (Pooled<int> lease = pool.Rent(1, static writer => writer.Write(42)))
                    Assert.Equal(42, lease.Read(static view => view[0]));
                break;
            case NativeArena arena:
                Assert.Equal(42, arena.Scratch<int>(1, static writer => writer.Write(42)).Read(static view => view[0]));
                break;
            default:
                throw new ArgumentException("Unknown owner model.", nameof(owner));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DisposeTracedOwner(int model, out WeakReference<NativeMemoryBudget> budget,
        out WeakReference<IDisposable> observedOwner)
    {
        using IDisposable owner = CreateClassWithOnlyWeakDomain(model, NativeMemoryReturn.Reuse, out budget);
        owner.Dispose();
        observedOwner = new(owner);
        AssertReturned(Observe(budget));
        Assert.Equal(1, Observe(budget).FreeCount);
        Assert.Equal(NativeOwnerLifecycle.Disposed, Snapshot(owner).Lifecycle);
        Assert.Equal(0, Snapshot(owner).DetachedNativeBytes);
        GC.KeepAlive(owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The owner is abandoned on purpose: its guard must return the storage and the domain.")]
    private static void AbandonHeldOwner(int model, out WeakReference<NativeMemoryBudget> budget,
        out WeakReference<IDisposable> observedOwner)
    {
        IDisposable owner = CreateClassWithOnlyWeakDomain(model, NativeMemoryReturn.Reuse, out budget);
        observedOwner = new(owner);
        Collect();
        Assert.True(IsAlive(budget));
        Assert.True(Observe(budget).CommittedBytes > 0);
        Assert.Equal(0, Observe(budget).FreeCount);
        Assert.Equal(NativeOwnerLifecycle.Active, Snapshot(owner).Lifecycle);
        GC.KeepAlive(owner);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeLayoutOwner CreatePendingLateReturn(out WeakReference<NativeMemoryBudget> observed)
    {
        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<int> field = shape.Add<int>(4);
        NativeLayout layout = shape.Build();
        NativeMemoryBudget budget = new(64, 128);
        observed = new(budget);
        Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _));
        NativeLayoutOwner owner = NativeLayoutReservation.Activate(ref permission, field, static (w, f) => w.Region(f).Fill(42));
        Assert.Equal(42, owner.Read(field, static (view, f) => view.Region(f)[0]));
        return owner;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeMemoryBudgetStatistics ReturnUniqueAndObserve(NativeLayoutOwner owner,
        WeakReference<NativeMemoryBudget> observed)
    {
        Assert.True(observed.TryGetTarget(out NativeMemoryBudget? budget));
        owner.Dispose();
        Assert.Equal(1, CountTrace(budget, NativeMemoryTraceKind.UniqueReturned));
        return budget.CaptureStatistics();
    }

    private static int CountTrace(NativeMemoryBudget budget, NativeMemoryTraceKind kind)
    {
        Span<NativeMemoryTraceEvent> entries = stackalloc NativeMemoryTraceEvent[128];
        int count = budget.CopyTraceTo(entries);
        int matching = 0;
        foreach (ref readonly NativeMemoryTraceEvent entry in entries[..count])
            if (entry.Kind == kind) matching++;
        return matching;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeMemoryBudgetStatistics DisposeAndObserve(IDisposable owner, WeakReference<NativeMemoryBudget> observed)
    {
        Assert.True(observed.TryGetTarget(out NativeMemoryBudget? budget));
        owner.Dispose();
        return budget.CaptureStatistics();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeMemoryBudgetStatistics Observe(WeakReference<NativeMemoryBudget> observed)
    {
        Assert.True(observed.TryGetTarget(out NativeMemoryBudget? budget));
        return budget.CaptureStatistics();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsAlive(WeakReference<NativeMemoryBudget> observed) => observed.TryGetTarget(out _);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativeOwnerDiagnosticSnapshot RegionSnapshot(in NativeRegion owner) => owner.CaptureDiagnosticSnapshot();

    private static void AssertReturned(NativeMemoryBudgetStatistics terminal)
    {
        Assert.Equal(0, terminal.CommittedBytes);
        Assert.Equal(0, terminal.ReservedBytes);
        Assert.Equal(0, terminal.ActiveAllocationCount);
        Assert.Equal(terminal.AllocationCount, terminal.FreeCount);
        Assert.Equal(0, terminal.RejectedAllocationCount);
        Assert.Equal(0, terminal.FailedAllocationCount);
        Assert.False(terminal.TraceOverflowed);
    }

    private static void Collect()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }
}
