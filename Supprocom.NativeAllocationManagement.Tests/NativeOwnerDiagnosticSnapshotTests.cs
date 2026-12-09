using System.Reflection;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeOwnerDiagnosticSnapshotTests
{
    [Fact]
    public void ArenaSnapshotDistinguishesTraversalAndGroupedScopedRecords()
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        _ = arena.Scratch<byte>(65_536, static writer => writer.Fill(1));
        _ = arena.Scratch<byte>(65_536, static writer => writer.Fill(2));
        NativeOwnerDiagnosticSnapshot ordinary = arena.CaptureDiagnosticSnapshot();
        Assert.True(ordinary.OrdinaryTraversalIndex >= 0);
        Assert.True(ordinary.RetainedSegmentCount >= 1);
        Assert.Equal(0, ordinary.ActiveRecords);
        Assert.Equal(0, ordinary.ScopedRecords);
        Assert.Equal(0, ordinary.ReferenceRoots);

        {
            scoped ArenaLease<byte> scopedLease = arena.ScratchScoped<byte>(1, static writer => writer.Fill(3));
            Assert.Equal((byte)3, scopedLease.Read(static view => view[0]));
            NativeOwnerDiagnosticSnapshot scoped = arena.CaptureDiagnosticSnapshot();
            Assert.True(scoped.ScopedTraversalIndex >= 0);
            Assert.Equal(ordinary.ScopeEpoch, scoped.ScopeEpoch);
            Assert.Equal(0, scoped.ActiveRecords);
            Assert.Equal(0, scoped.ScopedRecords);
        }

        arena.RecycleScoped();
        NativeOwnerDiagnosticSnapshot recycled = arena.CaptureDiagnosticSnapshot();
        Assert.True(recycled.ScopeEpoch > ordinary.ScopeEpoch);
        Assert.Equal(0, recycled.ActiveRecords);
        Assert.Equal(0, recycled.ScopedRecords);
    }

    [Fact]
    public void SnapshotContainsOnlyValuesAndAllocatesNothingOnRepeatedCapture()
    {
        Assert.All(
            typeof(NativeOwnerDiagnosticSnapshot).GetProperties(BindingFlags.Public | BindingFlags.Instance),
            property => Assert.True(property.PropertyType.IsValueType));
        using NativePool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        _ = pool.CaptureDiagnosticSnapshot();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iteration = 0; iteration < 1_024; iteration++)
        {
            _ = pool.CaptureDiagnosticSnapshot();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }
}
