namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeConcurrentArena was removed; use a per-thread NativeArena.]</summary>
[Obsolete("NativeConcurrentArena was removed. Use a per-thread NativeArena, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public sealed class NativeConcurrentArena
{
    private NativeConcurrentArena()
    {
    }
}

/// <summary>[wording: ConcurrentArenaLease was removed; use ArenaLease&lt;T&gt; from a per-thread NativeArena.]</summary>
/// <typeparam name="T">[wording: The element type.]</typeparam>
[Obsolete("ConcurrentArenaLease<T> was removed. Use ArenaLease<T> from a per-thread NativeArena, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public readonly ref struct ConcurrentArenaLease<T>;
