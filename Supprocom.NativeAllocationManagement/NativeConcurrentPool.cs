namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeConcurrentPool was removed; use NativePool&lt;T&gt;.Shared or a per-thread NativePool&lt;T&gt;.]</summary>
[Obsolete("NativeConcurrentPool<T> was removed. Use NativePool<T>.Shared or a per-thread NativePool<T>, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public sealed class NativeConcurrentPool<T>
{
    private NativeConcurrentPool()
    {
    }
}

/// <summary>[wording: ConcurrentPooled was removed; use Pooled&lt;T&gt; from a per-thread NativePool&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The element type.]</typeparam>
[Obsolete("ConcurrentPooled<T> was removed. Use Pooled<T> from a per-thread NativePool<T>, and pass results across threads with NativeTransfer<T> or NativeShared<T>.", error: true)]
public readonly ref struct ConcurrentPooled<T>;

/// <summary>[wording: NativeTransferPoolExtensions was removed; use NativeTransfer&lt;T&gt;.Create or CreateUninitialized.]</summary>
[Obsolete("NativeTransferPoolExtensions was removed. Use NativeTransfer<T>.Create or CreateUninitialized instead of RentTransferable.", error: true)]
public static class NativeTransferPoolExtensions;
