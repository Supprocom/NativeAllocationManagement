namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeShared&lt;T&gt; was removed with NativeTransfer&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeShared<T> was removed with NativeTransfer<T>. Allocate per thread with NativePool<T>.Shared, NativePool<T>, NativeArena, or NativeRegion.", error: true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "Obsolete migration stub.")]
public readonly struct NativeShared<T>
    where T : unmanaged;

/// <summary>[wording: NativeWeak&lt;T&gt; was removed with NativeShared&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeWeak<T> was removed with NativeShared<T>.", error: true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815", Justification = "Obsolete migration stub.")]
public readonly struct NativeWeak<T>
    where T : unmanaged;
