namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeConcurrentPool was removed; use NativePool&lt;T&gt;.Shared or a per-thread NativePool&lt;T&gt;.]</summary>
[Obsolete("NativeConcurrentPool<T> was removed. Use NativePool<T>.Shared or a per-thread NativePool<T>.", error: true)]
public sealed class NativeConcurrentPool<T>
{
    private NativeConcurrentPool()
    {
    }
}

/// <summary>[wording: ConcurrentPooled was removed; use Pooled&lt;T&gt; from NativePool&lt;T&gt;.Shared or a per-thread NativePool&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The element type.]</typeparam>
[Obsolete("ConcurrentPooled<T> was removed. Use Pooled<T> from NativePool<T>.Shared or a per-thread NativePool<T>.", error: true)]
public readonly ref struct ConcurrentPooled<T>;

/// <summary>[wording: NativeTransferPoolExtensions was removed with NativeConcurrentPool&lt;T&gt; and NativeTransfer&lt;T&gt;.]</summary>
[Obsolete("NativeTransferPoolExtensions was removed with NativeConcurrentPool<T> and NativeTransfer<T>. Use NativePool<T>.Shared or a per-thread NativePool<T>.", error: true)]
public static class NativeTransferPoolExtensions;
