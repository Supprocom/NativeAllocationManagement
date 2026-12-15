namespace Supprocom.NativeAllocationManagement;

/// <summary>[wording: NativeBuilderBorrow&lt;T&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilderBorrow<T> was removed with NativeBuilder<T>.", error: true)]
public ref struct NativeBuilderBorrow<T>
    where T : unmanaged;

/// <summary>[wording: NativeBuilderBorrowAction&lt;T&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilderBorrowAction<T> was removed with NativeBuilder<T>.", error: true)]
public delegate void NativeBuilderBorrowAction<T>(
    scoped ref NativeBuilderBorrow<T> builder)
    where T : unmanaged;

/// <summary>[wording: NativeBuilderPairBorrowAction&lt;T&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
[Obsolete("NativeBuilderPairBorrowAction<T> was removed with NativeBuilder<T>.", error: true)]
public delegate void NativeBuilderPairBorrowAction<T>(
    scoped ref NativeBuilderBorrow<T> first,
    scoped ref NativeBuilderBorrow<T> second)
    where T : unmanaged;

/// <summary>[wording: NativeBuilderBorrowStateAction&lt;T, TState&gt; was removed with NativeBuilder&lt;T&gt;.]</summary>
/// <typeparam name="T">[wording: The unmanaged element type.]</typeparam>
/// <typeparam name="TState">[wording: The callback state type.]</typeparam>
[Obsolete("NativeBuilderBorrowStateAction<T, TState> was removed with NativeBuilder<T>.", error: true)]
public delegate void NativeBuilderBorrowStateAction<T, TState>(
    scoped ref NativeBuilderBorrow<T> builder,
    scoped in TState state)
    where T : unmanaged
    where TState : allows ref struct;
