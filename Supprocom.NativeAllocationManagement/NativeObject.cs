namespace Supprocom.NativeAllocationManagement;

/// <summary>Marks a partial class whose instances live in native memory; the NAM generator emits its data struct and view.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class NativeObjectAttribute : Attribute
{
}

/// <summary>Uses one native object's data in place for one bounded synchronous borrow, with explicit caller state.</summary>
/// <typeparam name="TData">The generated unmanaged data struct.</typeparam>
/// <typeparam name="TState">The callback state type.</typeparam>
public delegate void NativeObjectAction<TData, TState>(scoped ref TData data, scoped TState state)
    where TData : unmanaged
    where TState : allows ref struct;
