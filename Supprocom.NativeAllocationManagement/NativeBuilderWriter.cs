namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeBuilderWriter&lt;T&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilderWriter<T> was removed with NativeBuilder<T>.", error: true)]
public readonly ref struct NativeBuilderWriter<T>
    where T : unmanaged;

/// <summary>[wording: NativeBuilderWriteAction&lt;T&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilderWriteAction<T> was removed with NativeBuilder<T>.", error: true)]
public delegate void NativeBuilderWriteAction<T>(
    scoped NativeBuilderWriter<T> writer)
    where T : unmanaged;

/// <summary>[wording: NativeBuilderWriteStateAction&lt;T, TState&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
/// <typeparam name="TState">[wording: The callback state type.]</typeparam>
[Obsolete("NativeBuilderWriteStateAction<T, TState> was removed with NativeBuilder<T>.", error: true)]
public delegate void NativeBuilderWriteStateAction<T, TState>(
    scoped NativeBuilderWriter<T> writer,
    scoped in TState state)
    where T : unmanaged
    where TState : allows ref struct;

/// <summary>[wording: INativeBuilderWriteAction&lt;T, TState&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
/// <typeparam name="TState">[wording: The callback state type.]</typeparam>
[Obsolete("INativeBuilderWriteAction<T, TState> was removed with NativeBuilder<T>.", error: true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1040", Justification = "Obsolete migration stub.")]
public interface INativeBuilderWriteAction<T, TState>
    where T : unmanaged
    where TState : allows ref struct;
