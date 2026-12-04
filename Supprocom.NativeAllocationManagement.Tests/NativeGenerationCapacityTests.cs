using System.Reflection;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeGenerationCapacityTests
{
    [Fact]
    public void CapacityOverflowRejectsSegmentPublicationBeforeAnyConsumer()
    {
        NativeOwnerBackingHistory history = new();
        NativeGenerationOwner owner = new(1, null, 1);
        FieldInfo capacity = typeof(NativeGenerationOwner).GetField("_payloadCapacityBytes", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing capacity bound.");
        NativeSegment segment = NativeSegment.Allocate(64, "DemandOverflow", 1, "test", NativeOwnerLifecycle.Active, false, backingHistory: history);
        try
        {
            capacity.SetValue(owner, long.MaxValue - 32);
            Assert.Throws<OverflowException>(() => owner.AddSegment(segment));
            Assert.Equal(0, owner.SegmentListCapacityForTest());
            Assert.Equal(64, history.Capture().Outstanding);
        }
        finally { segment.FreeNow(); owner.ReleaseToNative(); }
        Assert.Equal(0, history.Capture().Outstanding);
        Assert.Equal(64, history.Capture().Peak);
    }
}
