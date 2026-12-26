using System.Reflection;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

// A handle that has ended stays refused: after its storage is allocated again,
// as the number that tells handles apart reaches its limit, and after the next
// owner on the thread takes the storage over. Length and Capacity are values
// the handle carries, so they are not among the members tried.
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "Owners and handles are ended at the points the test is about.")]
public sealed class NativeStaleLeaseTests
{
    private delegate void Use<TLease>(TLease lease)
        where TLease : allows ref struct;

    private readonly struct Count : INativeSpanProcessor<int, int, int>
    {
        public static int Invoke(scoped Span<int> values, scoped in int state) => values.Length;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void PoolLeasesEndedByDisposeAndMoveStayRefused(int length)
    {
        using NativePool<int> pool = new(0, NativeMemoryReturn.Free);
        Pooled<int> first = pool.Rent(length, 1);
        Pooled<int> disposed = first;
        first.Dispose();
        Pooled<int> source = pool.Rent(length, 2);
        Pooled<int> movedFrom = source;
        Pooled<int> moved = Pooled<int>.Move(ref source);
        moved.Dispose();
        _ = pool.TrimRetainedMemory();

        using Pooled<int> current = pool.Rent(length, 7);
        for (int i = 0; i < 100; i++)
        {
            RefusedPooled(disposed);
            RefusedPooled(movedFrom);
            using Pooled<int> other = pool.Rent(length, 3);
        }

        Assert.Equal(-1, current.AsSpan().IndexOfAnyExcept(7));
    }

    [Fact]
    public void PoolTokensNeverRepeatAtTheirLimit()
    {
        using NativePool<int> pool = new(0, NativeMemoryReturn.Free);
        SetField(pool, "_leaseTokenCounter", long.MaxValue - 3);
        Pooled<int> first = pool.Rent(4, 1);
        Pooled<int> firstOld = first;
        first.Dispose();
        Pooled<int> second = pool.Rent(4, 2);
        Pooled<int> secondOld = second;
        second.Dispose();
        Pooled<int> last = pool.Rent(4, 3);
        Pooled<int> lastOld = last;
        RefusedPooled(firstOld);
        RefusedPooled(secondOld);
        last.Dispose();

        Assert.Throws<InvalidOperationException>(() => { using Pooled<int> refused = pool.Rent(4, 4); });
        RefusedPooled(firstOld);
        RefusedPooled(secondOld);
        RefusedPooled(lastOld);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void PoolLeasesStayRefusedAfterTheNextPoolTakesTheStorage(int length) =>
        TestThread.Run(() =>
        {
            NativePool<int> first = new();
            Pooled<int> lease = first.Rent(length, 1);
            Pooled<int> old = lease;
            lease.Dispose();
            first.Dispose();

            using NativePool<int> second = new();
            using Pooled<int> current = second.Rent(length, 7);
            for (int i = 0; i < 100; i++)
            {
                RefusedPooled(old);
                using Pooled<int> other = second.Rent(length, 3);
            }

            Assert.Equal(-1, current.AsSpan().IndexOfAnyExcept(7));
        });

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void ConcurrentPoolLeasesStayRefusedHereAndForTheNextPool(int length) =>
        TestThread.Run(() =>
        {
            NativeConcurrentPool<int> first = new();
            ConcurrentPooled<int> lease = first.Rent(length, 1);
            ConcurrentPooled<int> old = lease;
            lease.Dispose();
            _ = first.TrimRetainedMemory();
            using (ConcurrentPooled<int> current = first.Rent(length, 7))
            {
                for (int i = 0; i < 100; i++)
                {
                    RefusedConcurrent(old);
                    using ConcurrentPooled<int> other = first.Rent(length, 3);
                }

                Assert.True(current.Read(static view => view.AsSpan().IndexOfAnyExcept(7) < 0));
                AssertDisposeOfEndedLeaseSparesCurrent(first, old, current, length);
            }

            first.Dispose();
            using NativeConcurrentPool<int> second = new();
            using ConcurrentPooled<int> next = second.Rent(length, 9);
            RefusedConcurrent(old);
            Assert.True(next.Read(static view => view.AsSpan().IndexOfAnyExcept(9) < 0));
            AssertDisposeOfEndedLeaseSparesCurrent(second, old, next, length);
        });

    // The thread's cache served the rent; the lease ends on another thread.
    [Fact]
    public void ATransferReturnedOnAnotherThreadStaysRefused()
    {
        using NativeConcurrentPool<int> pool = new();
        for (int i = 0; i < 4; i++)
        {
            using ConcurrentPooled<int> warm = pool.Rent(4, 0);
        }

        NativeTransfer<int> transfer = pool.RentTransferable(4, 1);
        NativeTransfer<int> old = transfer;
        TestThread.Run(() => transfer.Dispose());
        _ = pool.TrimRetainedMemory();

        using NativeTransfer<int> current = pool.RentTransferable(4, 7);
        RefusedTransfer(old);
        TestThread.Run(() => RefusedTransfer(old));
        Assert.True(current.Read(static view => view.AsSpan().IndexOfAnyExcept(7) < 0));
    }

    [Fact]
    public void ConcurrentPoolIdentitiesNeverRepeatAtTheirLimit() =>
        TestThread.Run(static () =>
        {
            using NativeConcurrentPool<int> pool = new(0, NativeMemoryReturn.Free);
            object kernel = Field(pool, "_kernel").GetValue(pool)!;
            SetField(kernel, "_nextAllocationId", long.MaxValue - 4096);
            ConcurrentPooled<int> first = pool.Rent(4, 1);
            ConcurrentPooled<int> old = first;
            HashSet<long> identities = [first.AllocationIdForComposite];
            first.Dispose();

            Exception? refusal = null;
            for (int i = 0; i < 10_000 && refusal is null; i++)
            {
                try
                {
                    using ConcurrentPooled<int> lease = pool.Rent(4, 2);
                    Assert.True(identities.Add(lease.AllocationIdForComposite));
                    RefusedConcurrent(old);
                    if (i == 0)
                    {
                        AssertDisposeOfEndedLeaseSparesCurrent(pool, old, lease, 4);
                    }
                }
                catch (Exception exception) when (exception is OverflowException or NativeAllocationException)
                {
                    refusal = exception;
                }
            }

            Assert.NotNull(refusal);
            RefusedConcurrent(old);
        });

    [Theory]
    [InlineData(4)]
    [InlineData(5_000)]
    public void PreparedPoolLeasesStayRefused(int length)
    {
        using NativePreparedPool<int> pool = new(new NativePoolPreparation(4, 5_000, 2), null);
        PreparedPooled<int> first = pool.Rent(length, 1);
        PreparedPooled<int> disposed = first;
        first.Dispose();
        PreparedPooled<int> source = pool.Rent(length, 2);
        PreparedPooled<int> movedFrom = source;
        PreparedPooled<int> moved = PreparedPooled<int>.Move(ref source);
        moved.Dispose();
        _ = pool.TrimRetainedMemory();

        using NativePreparedPool<int> next = new(new NativePoolPreparation(4, 5_000, 2), null);
        using PreparedPooled<int> current = next.Rent(length, 7);
        for (int i = 0; i < 100; i++)
        {
            RefusedPrepared(disposed);
            RefusedPrepared(movedFrom);
        }

        pool.Dispose();
        RefusedPrepared(disposed);
        RefusedPrepared(movedFrom);
        Assert.Equal(-1, current.AsSpan().IndexOfAnyExcept(7));
    }

    [Fact]
    public void PreparedPoolTokensNeverRepeatAtTheirLimit()
    {
        using NativePreparedPool<int> pool = new(new NativePoolPreparation(1, 4, 1), null);
        SetField(pool, "_leaseTokenCounter", long.MaxValue - 2);
        PreparedPooled<int> first = pool.Rent(4, 1);
        PreparedPooled<int> firstOld = first;
        first.Dispose();
        PreparedPooled<int> last = pool.Rent(4, 2);
        PreparedPooled<int> lastOld = last;
        RefusedPrepared(firstOld);
        last.Dispose();

        Assert.Throws<InvalidOperationException>(() => { using PreparedPooled<int> refused = pool.Rent(4, 3); });
        RefusedPrepared(firstOld);
        RefusedPrepared(lastOld);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void ArenaLeasesStayRefusedAcrossResetAndTheNextArena(int length) =>
        TestThread.Run(() =>
        {
            NativeArena first = new();
            ArenaLease<int> beforeReset = first.Scratch<int>(length, 1);
            ArenaLease<int> beforeRecycle = first.ScratchScoped<int>(length, 2);
            first.RecycleScoped();
            RefusedArena(beforeRecycle);
            first.Reset();
            _ = first.TrimRetainedMemory();
            RefusedArena(beforeReset);
            ArenaLease<int> beforeDispose = first.Scratch<int>(length, 3);
            first.Dispose();

            using NativeArena second = new();
            ArenaLease<int> current = second.Scratch<int>(length, 7);
            ArenaLease<int> scoped = second.ScratchScoped<int>(length, 8);
            for (int i = 0; i < 100; i++)
            {
                RefusedArena(beforeReset);
                RefusedArena(beforeRecycle);
                RefusedArena(beforeDispose);
                _ = second.Scratch<int>(length, 4);
            }

            Assert.Equal(-1, current.AsSpan().IndexOfAnyExcept(7));
            Assert.Equal(-1, scoped.AsSpan().IndexOfAnyExcept(8));
        });

    [Fact]
    public void ArenaEpochsNeverRepeatAtTheirLimit()
    {
        using NativeArena arena = new(0, NativeMemoryReturn.Free);
        object kernel = Field(arena, "_kernel").GetValue(arena)!;
        SetField(kernel, "_generation", ulong.MaxValue - 2);
        SetField(kernel, "_scopeEpoch", ulong.MaxValue - 2);
        ArenaLease<int> first = arena.Scratch<int>(4, 1);
        arena.Reset();
        ArenaLease<int> second = arena.Scratch<int>(4, 2);
        RefusedArena(first);
        arena.Reset();
        ArenaLease<int> last = arena.Scratch<int>(4, 3);
        RefusedArena(first);
        RefusedArena(second);
        Assert.Equal(3, last.AsSpan()[3]);

        Assert.ThrowsAny<InvalidOperationException>(arena.Reset);
        RefusedArena(first);
        RefusedArena(second);
        RefusedArena(last);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    public void ConcurrentArenaLeasesStayRefusedAcrossRecycleAndTheNextArena(int length) =>
        TestThread.Run(() =>
        {
            NativeConcurrentArena first = new();
            ConcurrentArenaLease<int> ordinary = first.Scratch<int>(length, 1);
            ConcurrentArenaLease<int> scoped = first.ScratchScoped<int>(length, static writer => writer.Fill(2));
            first.RecycleScoped();
            _ = first.TrimRetainedMemory();
            using (NativeConcurrentArena other = new())
            {
                _ = other.Scratch<int>(length, 3);
                RefusedConcurrentArena(scoped);
            }

            ConcurrentArenaLease<int> current = first.ScratchScoped<int>(length, static writer => writer.Fill(7));
            for (int i = 0; i < 100; i++)
            {
                RefusedConcurrentArena(scoped);
                _ = first.Scratch<int>(length, 4);
            }

            Assert.True(current.Read(static view => view.AsSpan().IndexOfAnyExcept(7) < 0));
            first.Dispose();
            using NativeConcurrentArena second = new();
            ConcurrentArenaLease<int> next = second.Scratch<int>(length, 9);
            RefusedConcurrentArena(ordinary);
            RefusedConcurrentArena(scoped);
            Assert.True(next.Read(static view => view.AsSpan().IndexOfAnyExcept(9) < 0));
        });

    // Leases of managed elements are records told apart by the owner's identity counter.
    [Fact]
    public void ConcurrentArenaIdentitiesNeverRepeatAtTheirLimit() =>
        TestThread.Run(static () =>
        {
            using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            object kernel = Field(arena, "_kernel").GetValue(arena)!;
            SetField(kernel, "_nextAllocationId", long.MaxValue - 4096);
            ConcurrentArenaLease<string> old = arena.ScratchScoped<string>(1, static writer => writer.Fill("old"));
            arena.RecycleScoped();

            Exception? refusal = null;
            for (int i = 0; i < 10_000 && refusal is null; i++)
            {
                try
                {
                    _ = arena.ScratchScoped<string>(1, static writer => writer.Fill("new"));
                    bool reached = false;
                    try { old.Access(static view => view[0] = "stale"); reached = true; }
                    catch (NativeAllocationException) { }
                    Assert.False(reached);
                    arena.RecycleScoped();
                }
                catch (Exception exception) when (exception is OverflowException or NativeAllocationException)
                {
                    refusal = exception;
                }
            }

            Assert.NotNull(refusal);
        });

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void RegionLocalsStayRefusedForTheNextRegion(int length) =>
        TestThread.Run(() =>
        {
            NativeRegion first = new();
            Local<int> lease = first.Lease<int>(length, 1);
            Local<int> old = lease;
            first.Dispose();

            using NativeRegion second = new();
            Local<int> current = second.Lease<int>(length, 7);
            for (int i = 0; i < 100; i++)
            {
                RefusedLocal(old);
                _ = second.Lease<int>(length, 3);
            }

            Assert.Equal(-1, current.AsSpan().IndexOfAnyExcept(7));
        });

    // The region generation is an int: a kernel that reaches its limit is not used again.
    [Fact]
    public void ARegionKernelAtItsLastGenerationIsReplaced() =>
        TestThread.Run(static () =>
        {
            NativeRegion warm = new(preAllocateBytes: 256);
            NativeRegionKernel kernel = RegionKernel(ref warm);
            warm.Dispose();
            SetField(kernel, "_generation", int.MaxValue - 2);

            NativeRegion first = new(preAllocateBytes: 256);
            Assert.Same(kernel, RegionKernel(ref first));
            Local<int> firstOld = first.Lease<int>(4, 1);
            first.Dispose();

            NativeRegion last = new(preAllocateBytes: 256);
            Assert.Same(kernel, RegionKernel(ref last));
            Assert.Equal(int.MaxValue, kernel.Generation);
            Local<int> lastOld = last.Lease<int>(4, 2);
            RefusedLocal(firstOld);
            last.Dispose();

            using NativeRegion replacement = new(preAllocateBytes: 256);
            Local<int> current = replacement.Lease<int>(4, 7);
            RefusedLocal(firstOld);
            RefusedLocal(lastOld);
            Assert.Equal(7, current.AsSpan()[3]);
            NativeRegion probe = replacement;
            Assert.NotSame(kernel, RegionKernel(ref probe));
        });

    [Theory]
    [InlineData(4)]
    [InlineData(100_000)]
    [InlineData(0)]
    public void TransfersEndedByDisposeAndMoveStayRefused(int length) =>
        TestThread.Run(() =>
        {
            NativeTransfer<int> first = NativeTransfer<int>.Create(length, 1);
            NativeTransfer<int> disposed = first;
            first.Dispose();
            NativeTransfer<int>? source = NativeTransfer<int>.Create(length, 2);
            NativeTransfer<int> movedFrom = source.Value;
            NativeTransfer<int> moved = NativeTransfer<int>.Move(ref source);
            moved.Dispose();

            using NativeTransfer<int> current = NativeTransfer<int>.Create(length, 7);
            for (int i = 0; i < 100; i++)
            {
                RefusedTransfer(disposed);
                RefusedTransfer(movedFrom);
                using NativeTransfer<int> other = NativeTransfer<int>.Create(length, 3);
            }

            Assert.True(current.Read(static view => view.AsSpan().IndexOfAnyExcept(7) < 0));
        });

    [Fact]
    public void ATransferAtItsLastVersionRefusesToMove()
    {
        NativeTransfer<int> transfer = NativeTransfer<int>.Create(4, 1);
        object control = transfer.ControlForTest!;
        ((NativeTransferControl<int>)control).AuthorityVersionForTest = NativeTransferControl<int>.MaxAuthorityVersion - 1;
        object boxed = transfer;
        SetField(boxed, "_authorityVersion", NativeTransferControl<int>.MaxAuthorityVersion - 1);
        NativeTransfer<int>? source = (NativeTransfer<int>)boxed;
        NativeTransfer<int> old = source.Value;
        NativeTransfer<int>? last = NativeTransfer<int>.Move(ref source);
        RefusedTransfer(old);
        NativeTransfer<int> lastOld = last.Value;

        // The refused move ends the last value and returns its storage.
        Assert.Throws<OverflowException>(() => NativeTransfer<int>.Move(ref last));
        RefusedTransfer(old);
        RefusedTransfer(lastOld);
    }

    [Fact]
    public void SharedAndWeakBindingsStayRefused() =>
        TestThread.Run(static () =>
        {
            NativeTransfer<int>? source = NativeTransfer<int>.Create(4, 1);
            NativeShared<int> first = NativeShared<int>.Create(ref source, new(2, 1));
            Assert.True(first.TryShare(out NativeShared<int> alias, out _));
            Assert.True(first.TryDowngrade(out NativeWeak<int> weak, out _));
            weak.Dispose();
            alias.Dispose();
            Assert.True(first.TryShare(out NativeShared<int> reshared, out _));
            RefusedShared(alias);
            RefusedWeak(weak);
            reshared.Dispose();
            first.Dispose();

            NativeTransfer<int>? nextSource = NativeTransfer<int>.Create(4, 7);
            NativeShared<int> second = NativeShared<int>.Create(ref nextSource, new(2, 1));
            Assert.True(second.TryShare(out NativeShared<int> current, out _));
            Assert.True(second.TryDowngrade(out NativeWeak<int> currentWeak, out _));
            RefusedShared(first);
            RefusedShared(alias);
            RefusedShared(reshared);
            RefusedWeak(weak);
            Assert.True(current.Read(static view => view.AsSpan().IndexOfAnyExcept(7) < 0));
            currentWeak.Dispose();
            current.Dispose();
            second.Dispose();
        });

    [Fact]
    public void ASharedBindingSlotAtItsLastVersionIsNotIssuedAgain()
    {
        NativeTransfer<int>? source = NativeTransfer<int>.Create(4, 7);
        NativeShared<int> first = NativeShared<int>.Create(ref source, new(2, 0));
        object control = Field(first, "_control").GetValue(first)!;
        object bank = Field(control, "_strongBank").GetValue(control)!;
        Array slots = (Array)Field(bank, "_slots").GetValue(bank)!;
        object free = slots.GetValue(1)!;
        SetField(free, "Version", long.MaxValue - 1);
        slots.SetValue(free, 1);

        Assert.True(first.TryShare(out NativeShared<int> last, out _));
        NativeShared<int> old = last;
        last.Dispose();
        Assert.Throws<OverflowException>(() => first.TryShare(out _, out _));
        RefusedShared(old);
        Assert.Equal(7, first.Read(static view => view[3]));
        first.Dispose();
    }

    [Fact]
    public void BuildersEndedByDisposeAndCompleteStayRefused() =>
        TestThread.Run(static () =>
        {
            NativeBuilder<int> disposed = new(4);
            disposed.Append(1);
            disposed.Dispose();
            NativeBuilder<int> completed = new(4);
            completed.Append(2);
            NativeTransfer<int> result = completed.Complete();
            NativeTransfer<int> old = result;
            result.Dispose();

            using NativeBuilder<int> current = new(4);
            current.Append(7);
            Assert.ThrowsAny<InvalidOperationException>(() => disposed.Append(3));
            Assert.ThrowsAny<InvalidOperationException>(() => disposed.Count);
            Assert.ThrowsAny<InvalidOperationException>(() => completed.Append(3));
            Assert.ThrowsAny<InvalidOperationException>(() => completed.Count);
            disposed.Dispose();
            completed.Dispose();
            RefusedTransfer(old);
            Assert.Equal(1, current.Count);
            using NativeTransfer<int> kept = current.Complete();
            Assert.Equal(7, kept.Read(static view => view[0]));
        });

    [Fact]
    public void LayoutHandlesEndedByActivateMoveAndDisposeStayRefused()
    {
        NativeLayoutBuilder builder = new(1);
        NativeLayoutField<int> field = builder.Add<int>(4);
        NativeLayout layout = builder.Build();
        NativeMemoryBudget budget = new(4 * layout.BackingBytes);
        Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _));
        NativeLayoutReservation spent = permission!.Value;
        NativeLayoutOwner? owner = NativeLayoutReservation.Activate(ref permission, field,
            static (writer, value) => writer.Region(value).Fill(1));
        NativeLayoutOwner movedFrom = owner.Value;
        NativeLayoutOwner moved = NativeLayoutOwner.Move(ref owner);
        NativeLayoutOwner disposed = moved;
        moved.Dispose();

        Assert.True(layout.TryReserve(budget, out NativeLayoutReservation? nextPermission, out _));
        using NativeLayoutOwner current = NativeLayoutReservation.Activate(ref nextPermission, field,
            static (writer, value) => writer.Region(value).Fill(7));
        Assert.ThrowsAny<InvalidOperationException>(() => spent.PrepareBacking());
        Assert.ThrowsAny<InvalidOperationException>(() => movedFrom.Read(field, static (view, value) => view.Region(value)[0]));
        Assert.ThrowsAny<InvalidOperationException>(() => movedFrom.Dispose());
        Assert.ThrowsAny<InvalidOperationException>(() => disposed.Read(field, static (view, value) => view.Region(value)[0]));
        Assert.Equal(7, current.Read(field, static (view, value) => view.Region(value)[3]));
    }

    [Fact]
    public void ALayoutOwnerAtItsLastVersionRefusesToMove()
    {
        NativeLayoutBuilder builder = new(1);
        NativeLayoutField<int> field = builder.Add<int>(4);
        NativeLayout layout = builder.Build();
        Assert.True(layout.TryReserve(new(layout.BackingBytes), out NativeLayoutReservation? permission, out _));
        NativeLayoutOwner created = NativeLayoutReservation.Activate(ref permission, field,
            static (writer, value) => writer.Region(value).Fill(1));
        object control = created.ControlForTest!;
        ((NativeTransferControl<byte>)control).AuthorityVersionForTest = NativeTransferControl<byte>.MaxAuthorityVersion - 1;
        object boxed = created;
        SetField(boxed, "_authorityVersion", NativeTransferControl<int>.MaxAuthorityVersion - 1);
        NativeLayoutOwner? source = (NativeLayoutOwner)boxed;
        NativeLayoutOwner old = source.Value;
        NativeLayoutOwner? last = NativeLayoutOwner.Move(ref source);
        NativeLayoutOwner lastOld = last.Value;

        Assert.Throws<OverflowException>(() => NativeLayoutOwner.Move(ref last));
        Assert.ThrowsAny<InvalidOperationException>(() => old.Read(field, static (view, value) => view.Region(value)[0]));
        Assert.ThrowsAny<InvalidOperationException>(() => lastOld.Read(field, static (view, value) => view.Region(value)[0]));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_kernel")]
    private static extern ref readonly NativeRegionKernel RegionKernel(ref NativeRegion region);

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? target.GetType().BaseType!.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void SetField(object target, string name, object value) => Field(target, name).SetValue(target, value);

    private static void SetField(Type declaring, object target, string name, object value) =>
        declaring.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void Refused<TLease>(TLease lease, Use<TLease> use)
        where TLease : allows ref struct
    {
        try
        {
            use(lease);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Assert.Fail("An ended handle was accepted.");
    }

    private static void RefusedPooled(Pooled<int> old)
    {
        Refused(old, static o => o.AsSpan());
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[o.Length]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process(0, 0, static (values, _) => values.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0, 0));
        Refused(old, static o => { _ = Pooled<int>.Move(ref o); });
        Refused(old, static o => o.Dispose());
    }

    private static void RefusedPrepared(PreparedPooled<int> old)
    {
        Refused(old, static o => o.AsSpan());
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[o.Length]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process(0, 0, static (values, _) => values.Length));
        Refused(old, static o => { _ = PreparedPooled<int>.Move(ref o); });
        Refused(old, static o => o.Dispose());
    }

    private static void RefusedConcurrent(ConcurrentPooled<int> old)
    {
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[100_000]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0, 0));

        // A second Dispose of a pooled lease is ignored; AssertDisposeOfEndedLeaseSparesCurrent shows it ends nothing.
        try { old.Dispose(); }
        catch (InvalidOperationException) { }
    }

    // The current lease must be the only one of its pool. The ignored Dispose and
    // the next rent come first: reading the pool's counts revokes thread caches.
    private static void AssertDisposeOfEndedLeaseSparesCurrent(
        NativeConcurrentPool<int> pool, ConcurrentPooled<int> old, ConcurrentPooled<int> current, int length)
    {
        int[] before = new int[length];
        current.CopyTo(before);
        try { old.Dispose(); }
        catch (InvalidOperationException) { }

        int[] written = [.. Enumerable.Range(1, length)];
        int[] values = new int[length];
        using (ConcurrentPooled<int> next = pool.Rent(length, -1))
        {
            if (length != 0)
            {
                Assert.NotEqual(Address(current), Address(next));
            }

            current.CopyFrom(written);
            current.CopyTo(values);
            Assert.Equal(written, values);
            Assert.Equal(2, pool.CurrentAllocationRecordCountForTest);
        }

        Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal((long)length * sizeof(int), pool.GetStatistics().InitializedPayloadBytes);
        current.CopyTo(values);
        Assert.Equal(written, values);
        current.CopyFrom(before);
    }

    private static unsafe nint Address(ConcurrentPooled<int> lease) =>
        lease.Read(static view =>
        {
            fixed (int* start = view.AsSpan())
            {
                return (nint)start;
            }
        });

    private static void RefusedArena(ArenaLease<int> old)
    {
        Refused(old, static o => o.AsSpan());
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[o.Length]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0));
    }

    private static void RefusedConcurrentArena(ConcurrentArenaLease<int> old)
    {
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[100_000]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0));
    }

    private static void RefusedLocal(Local<int> old)
    {
        Refused(old, static o => o.AsSpan());
        Refused(old, static o => o.Clear());
        Refused(old, static o => o.CopyFrom(new int[o.Length]));
        Refused(old, static o => o.CopyTo(new int[o.Length]));
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process(0, static (values, _) => values.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0));
    }

    private static void RefusedTransfer(NativeTransfer<int> old)
    {
        Refused(old, static o => o.Access(static view => view.AsSpan().Clear()));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.Process<int, int, Count>(0));
        Refused(old, static o =>
        {
            NativeTransfer<int>? source = o;
            _ = NativeTransfer<int>.Move(ref source);
        });

        // A second Dispose may do nothing or be refused; the callers check that the current lease survives it.
        try { old.Dispose(); }
        catch (InvalidOperationException) { }
    }

    private static void RefusedShared(NativeShared<int> old)
    {
        Refused(old, static o => o.Access(static view => _ = view.Length));
        Refused(old, static o => _ = o.Read(static view => view.Length));
        Refused(old, static o => _ = o.TryShare(out _, out _));
        Refused(old, static o => _ = o.TrySlice(0, 1, out _, out _));
        Refused(old, static o => _ = o.TryDowngrade(out _, out _));
        Refused(old, static o => o.Dispose());
    }

    private static void RefusedWeak(NativeWeak<int> old)
    {
        try
        {
            Assert.False(old.TryUpgrade(out _, out _));
        }
        catch (InvalidOperationException)
        {
        }
    }
}
