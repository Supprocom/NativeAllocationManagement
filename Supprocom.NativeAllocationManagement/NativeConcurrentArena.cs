namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeConcurrentArena was removed; use a per-thread NativeArena.]</summary>
[Obsolete("NativeConcurrentArena was removed. Use a per-thread NativeArena, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public sealed class NativeConcurrentArena
{
    private NativeConcurrentArena()
    {
    }
}
