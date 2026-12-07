using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ConcurrentArenaStaleLeaseTests
{
    // A scoped record is banked and re-rented inside one generation, with the
    // same scope epoch. A stale lease must not reach the new owner's range,
    // through the single-lease path or through a composite operation.
    [Fact]
    public void StaleScopedLeaseDoesNotReachRecycledRecordInComposite()
    {
        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentPooled<int> partner = pool.Rent(2, static writer => writer.Fill(default!));

        ConcurrentArenaLease<string> stale = arena.ScratchScoped<string>(2, static writer => writer.Fill("old"));
        arena.RecycleScoped();
        ConcurrentArenaLease<string> fresh = arena.ScratchScoped<string>(2, static writer => writer.Fill("new"));

        bool single = false;
        try { stale.Access(static view => view[0] = "stale write"); single = true; }
        catch (NativeAllocationException) { }
        Assert.False(single, "single-lease path let a stale lease run");

        ConcurrentArenaLease<string> other = arena.ScratchScoped<string>(2, static writer => writer.Fill("other"));
        bool reached = false;
        try { NativeLeaseOperations.Access(partner, stale, (p, s) => { s[0] = "stale write"; reached = true; }); }
        catch (NativeAllocationException) { }
        Assert.False(reached, "composite (pooled, stale) let a stale lease run");
        try { NativeLeaseOperations.Access(stale, other, (s, o) => { s[0] = "stale write"; reached = true; }); }
        catch (NativeAllocationException) { }
        Assert.False(reached, "composite (stale, arena) let a stale lease run");
        try { NativeLeaseOperations.Access(other, stale, (o, s) => { s[0] = "stale write"; reached = true; }); }
        catch (NativeAllocationException) { }

        string seen = "";
        fresh.Access(view => seen = view[0]);
        Assert.False(reached, "composite (arena, stale) let a stale lease run");
        Assert.Equal("new", seen);
        partner.Dispose();
    }
}
