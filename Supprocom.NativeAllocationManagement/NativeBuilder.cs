namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeBuilder&lt;T&gt; was removed with NativeTransfer&lt;T&gt;; use NativeList&lt;T&gt;, NativeArena, NativeRegion, or NativePool&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilder<T> was removed with NativeTransfer<T>. Use NativeList<T>, NativeArena, NativeRegion, or NativePool<T>.", error: true)]
public sealed class NativeBuilder<T>
    where T : unmanaged
{
    private NativeBuilder()
    {
    }
}
