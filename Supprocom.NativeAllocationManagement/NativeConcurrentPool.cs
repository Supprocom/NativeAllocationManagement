namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeConcurrentPool was removed; use NativePool&lt;T&gt;.Shared or a per-thread NativePool&lt;T&gt;.]</summary>
[Obsolete("NativeConcurrentPool<T> was removed. Use NativePool<T>.Shared or a per-thread NativePool<T>, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public sealed class NativeConcurrentPool<T>
{
    private NativeConcurrentPool()
    {
    }
}
