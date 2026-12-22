using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Marks a partial class whose instances live in native memory; the NAM generator emits its data struct and view.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class NativeObjectAttribute : Attribute
{
}

/// <summary>[wording: NativeTextAttribute summary]</summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class NativeTextAttribute : Attribute
{
    /// <summary>[wording: NativeTextAttribute constructor]</summary>
    /// <param name="maxUtf8Bytes">[wording: maxUtf8Bytes]</param>
    public NativeTextAttribute(int maxUtf8Bytes)
    {
        MaxUtf8Bytes = maxUtf8Bytes;
    }

    /// <summary>[wording: MaxUtf8Bytes]</summary>
    public int MaxUtf8Bytes { get; }
}

/// <summary>[wording: NativeObjectViewAttribute summary]</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class NativeObjectViewAttribute : Attribute
{
    /// <summary>[wording: NativeObjectViewAttribute constructor]</summary>
    /// <param name="objectType">[wording: objectType]</param>
    public NativeObjectViewAttribute(Type objectType)
    {
        ObjectType = objectType;
    }

    /// <summary>[wording: ObjectType]</summary>
    public Type ObjectType { get; }
}

/// <summary>[wording: INativeObject summary]</summary>
/// <typeparam name="TSelf">[wording: TSelf]</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface INativeObject<TSelf>
    where TSelf : class, INativeObject<TSelf>
{
    /// <summary>[wording: AllocateIn arena]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Static abstract allocation dispatch for NativeArena.New<T>().")]
    static abstract NativeRef<TSelf> AllocateIn(NativeArena arena);

    /// <summary>[wording: AllocateIn region]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [SuppressMessage("Design", "CA1000:Do not declare static members on generic types", Justification = "Static abstract allocation dispatch for NativeRegion.New<T>().")]
    static abstract NativeRef<TSelf> AllocateIn(scoped in NativeRegion region);
}

/// <summary>Uses one native object's data in place for one bounded synchronous borrow, with explicit caller state.</summary>
/// <typeparam name="TData">The generated unmanaged data struct.</typeparam>
/// <typeparam name="TState">The callback state type.</typeparam>
public delegate void NativeObjectAction<TData, TState>(scoped ref TData data, scoped TState state)
    where TData : unmanaged
    where TState : allows ref struct;

/// <summary>[wording: NativeObjectRuntime summary]</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static unsafe class NativeObjectRuntime
{
    private const ulong StampKindMask = 3UL << 62;
    private const ulong StampValueMask = ~StampKindMask;
    internal const byte KindArena = 1;
    internal const byte KindPool = 2;
    internal const byte KindRegion = 3;

    /// <summary>[wording: PoolStamp]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PoolStamp<T>(NativeRef<T> handle)
        where T : class =>
        (uint)handle._b;

    /// <summary>[wording: ArenaStamp]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ArenaStamp(object owner) =>
        Unsafe.As<NativeArenaKernel>(owner)._viewStamp;

    /// <summary>[wording: RegionStamp]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint RegionStamp(object owner) =>
        (uint)Unsafe.As<NativeRegionKernel>(owner).Generation;

    /// <summary>[wording: Validate]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Validate<TData>(object? owner, ref TData data, ulong stamp, byte kind)
        where TData : unmanaged
    {
        if (kind == KindArena)
        {
            // UGG override: UGG4003
            // Why: kind != 0 only in a view built by the generated `internal ...View(object owner, ...)` constructor, which sets `_owner = owner` with `_kind`; default views carry kind 0.
            if (Unsafe.As<NativeArenaKernel>(owner!)._viewStamp == stamp)
            {
                return;
            }
        }
        else if (kind == KindPool)
        {
            // UGG override: UGG4003
            // Why: kind != 0 only in a view built by the generated `internal ...View(object owner, ...)` constructor, which sets `_owner = owner` with `_kind`; default views carry kind 0.
            if (Unsafe.As<NativePool<TData>>(owner!).TryValidateObjectViewFast((nint)Unsafe.AsPointer(ref data), (uint)stamp))
            {
                return;
            }
        }
        else if (kind == KindRegion)
        {
            // UGG override: UGG4003
            // Why: kind != 0 only in a view built by the generated `internal ...View(object owner, ...)` constructor, which sets `_owner = owner` with `_kind`; default views carry kind 0.
            if (Unsafe.As<NativeRegionKernel>(owner!).TryValidateObjectViewFast((int)(uint)stamp))
            {
                return;
            }
        }

        ValidateSlow(owner, ref data, stamp, kind);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ValidateSlow<TData>(object? owner, ref TData data, ulong stamp, byte kind)
        where TData : unmanaged
    {
        if (owner is null || kind == 0)
        {
            ThrowUninitialized("View");
        }

        if (kind == KindPool)
        {
            Unsafe.As<NativePool<TData>>(owner).ValidateLease((nint)Unsafe.AsPointer(ref data), (uint)stamp, "View");
        }
        else if (kind == KindArena)
        {
            Unsafe.As<NativeArenaKernel>(owner).ValidateHandle(stamp & StampValueMask, scopeEpoch: 0, scoped: false, "View");
        }
        else
        {
            Unsafe.As<NativeRegionKernel>(owner).ValidateLease("View", (int)(uint)stamp);
        }
    }

    /// <summary>[wording: Access]</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void Access<TData, TState>(object? owner, ref TData data, ulong stamp, byte kind, TState state, NativeObjectAction<TData, TState> action)
        where TData : unmanaged
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(action);
        if (owner is null || kind == 0)
        {
            ThrowUninitialized(nameof(Access));
        }

        nint pointer = (nint)Unsafe.AsPointer(ref data);
        if (kind == KindPool)
        {
            NativePool<TData> pool = Unsafe.As<NativePool<TData>>(owner);
            uint gen = (uint)stamp;
            nint ptr = pool.EnterBorrow(pointer, gen, nameof(Access));
            try
            {
                action(ref Unsafe.AsRef<TData>((void*)ptr), state);
            }
            finally
            {
                pool.ExitBorrow(pointer, gen);
            }

            return;
        }

        if (kind == KindArena)
        {
            NativeArenaKernel arena = Unsafe.As<NativeArenaKernel>(owner);
            arena.EnterObjectBorrow(stamp & StampValueMask, nameof(Access));
            try
            {
                action(ref Unsafe.AsRef<TData>((void*)pointer), state);
            }
            finally
            {
                arena.ExitBorrow();
            }

            return;
        }

        NativeRegionKernel region = Unsafe.As<NativeRegionKernel>(owner);
        region.EnterBorrow(nameof(Access), (int)(uint)stamp);
        try
        {
            action(ref Unsafe.AsRef<TData>((void*)pointer), state);
        }
        finally
        {
            region.ExitBorrow();
        }
    }

    [DoesNotReturn]
    private static void ThrowUninitialized(string operation) =>
        throw new NativeAllocationUninitializedException("NativeObjectView", operation);
}
