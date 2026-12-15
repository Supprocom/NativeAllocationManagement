namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeTransfer&lt;T&gt; was removed; allocate per thread with NativePool&lt;T&gt;.Shared, NativePool&lt;T&gt;, NativeArena, or NativeRegion.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeTransfer<T> was removed. Allocate per thread with NativePool<T>.Shared, NativePool<T>, NativeArena, or NativeRegion.", error: true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "Obsolete migration stub.")]
public readonly struct NativeTransfer<T>
    where T : unmanaged;
