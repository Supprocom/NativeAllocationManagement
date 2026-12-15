using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement;

internal static class NativeSharedPoolTls
{
    [ThreadStatic] internal static NativePool<byte>? Byte;
    [ThreadStatic] internal static NativePool<int>? Int32;
    [ThreadStatic] internal static NativePool<uint>? UInt32;
    [ThreadStatic] internal static NativePool<long>? Int64;
    [ThreadStatic] internal static NativePool<ulong>? UInt64;
    [ThreadStatic] internal static NativePool<float>? Single;
    [ThreadStatic] internal static NativePool<double>? Double;
    [ThreadStatic] internal static NativePool<char>? Char;
}

/// <summary>Owns reusable native slabs for one unmanaged element type.</summary>
/// <typeparam name="T">The unmanaged value type in each slab.</typeparam>
/// <remarks>
/// Growth and the first clear or copy may acquire managed metadata. Use
/// <see cref="NativePreparedPool{T}"/> for fully prepared, fixed-shape operations.
/// </remarks>
public sealed partial class NativePool<T> : IDisposable
    where T : unmanaged
{
    // CoreCLR 10 avoids generic dictionary TLS lookup when [ThreadStatic] sits on a
    // non-generic type with no .cctor (NativeSharedPoolTls above); t_shared handles other value types.
    // Non-null means active: Dispose and Retire clear it (ForgetShared).
    [ThreadStatic]
    private static NativePool<T>? t_shared;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref NativePool<T>? SharedSlot()
    {
        if (typeof(T) == typeof(byte)) return ref Unsafe.As<NativePool<byte>?, NativePool<T>?>(ref NativeSharedPoolTls.Byte);
        if (typeof(T) == typeof(int)) return ref Unsafe.As<NativePool<int>?, NativePool<T>?>(ref NativeSharedPoolTls.Int32);
        if (typeof(T) == typeof(uint)) return ref Unsafe.As<NativePool<uint>?, NativePool<T>?>(ref NativeSharedPoolTls.UInt32);
        if (typeof(T) == typeof(long)) return ref Unsafe.As<NativePool<long>?, NativePool<T>?>(ref NativeSharedPoolTls.Int64);
        if (typeof(T) == typeof(ulong)) return ref Unsafe.As<NativePool<ulong>?, NativePool<T>?>(ref NativeSharedPoolTls.UInt64);
        if (typeof(T) == typeof(float)) return ref Unsafe.As<NativePool<float>?, NativePool<T>?>(ref NativeSharedPoolTls.Single);
        if (typeof(T) == typeof(double)) return ref Unsafe.As<NativePool<double>?, NativePool<T>?>(ref NativeSharedPoolTls.Double);
        if (typeof(T) == typeof(char)) return ref Unsafe.As<NativePool<char>?, NativePool<T>?>(ref NativeSharedPoolTls.Char);
        return ref t_shared;
    }

    /// <summary>Gets this thread's shared pool, created on first use.</summary>
    /// <remarks>
    /// Each thread has its own instance, so rentals never synchronize, and its
    /// leases cannot leave the thread. Rent from it instead of a thread-safe
    /// pool for temporary buffers. Do not dispose it: a disposed or retired
    /// instance is replaced on the next access. Its retained slabs return to
    /// native memory when the thread ends.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Like ArrayPool<T>.Shared, the per-thread instance is selected by the element type.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The per-thread shared pool is registered with NativeThreadState and released when the thread ends.")]
    public static NativePool<T> Shared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => SharedSlot() ?? InitShared();
    }

    /// <summary>[wording: RentShared]</summary>
    /// <param name="length">[wording: length]</param>
    /// <param name="value">[wording: value]</param>
    /// <returns>[wording: rented lease]</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Like ArrayPool<T>.Shared, the per-thread instance is selected by the element type.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The per-thread shared pool is registered with NativeThreadState and released when the thread ends.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pooled<T> RentShared(int length, T value) =>
        (SharedSlot() ?? InitShared()).RentTrusted(length, value);

    /// <summary>[wording: RentSharedUninitialized]</summary>
    /// <param name="length">[wording: length]</param>
    /// <returns>[wording: rented lease]</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Like ArrayPool<T>.Shared, the per-thread instance is selected by the element type.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The per-thread shared pool is registered with NativeThreadState and released when the thread ends.")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pooled<T> RentSharedUninitialized(int length) =>
        (SharedSlot() ?? InitShared()).RentUninitializedTrusted(length);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The per-thread shared pool is registered with NativeThreadState and stored in thread-local storage.")]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NativePool<T> InitShared()
    {
        NativePool<T> pool = new() { _isShared = true };
        RegisterShared(pool);
        SharedSlot() = pool;
        return t_shared = pool;
    }

    /// <summary>Gets the stable process-local allocator identity.</summary>
    public long Id { get; }

    /// <summary>Captures actual thread-confined slab state without retaining native authority.</summary>
    public NativeOwnerDiagnosticSnapshot CaptureDiagnosticSnapshot() =>
        GetDiagnosticSnapshot();

    internal NativeOwnerLifecycle CurrentLifecycle => _lifecycle;

    internal int CurrentAllocationRecordCountForTest => CountLiveLeases();

    internal long[] CurrentSegmentOrdinalsForTest => GetSegmentOrdinals();

    /// <summary>Creates one active typed slab pool.</summary>
    /// <param name="preLease">The typed element capacity to reserve.</param>
    /// <param name="returnMemoryOnDispose">The final storage cleanup policy.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "RS0027", Justification = "Preserve the published optional signature; the budget-first overload has only required arguments and strictly greater arity, so it cannot capture any existing call.")]
    public NativePool(
        int preLease = 0,
        NativeMemoryReturn returnMemoryOnDispose =
            NativeMemoryReturn.Reuse)
        : this(
            preLease,
            preAllocateBytes: 0,
            returnMemoryOnDispose)
    {
    }

    /// <summary>Creates one active pool with typed and raw reservations.</summary>
    /// <param name="preLease">The typed element capacity to reserve.</param>
    /// <param name="preAllocateBytes">The exact raw byte capacity to reserve.</param>
    /// <param name="returnMemoryOnDispose">The final storage cleanup policy.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "RS0027", Justification = "Preserve the published optional signature; the budget-first overload has only required arguments and strictly greater arity, so it cannot capture any existing call.")]
    public NativePool(
        int preLease,
        nuint preAllocateBytes,
        NativeMemoryReturn returnMemoryOnDispose =
            NativeMemoryReturn.Reuse)
        : this(preLease, preAllocateBytes, returnMemoryOnDispose, budget: null, requireBudget: false)
    {
    }

    /// <summary>Creates a pool whose complete backing extents share one admission ceiling.</summary>
    /// <param name="budget">The backing admission domain.</param>
    /// <param name="preLease">The typed element capacity to reserve.</param>
    /// <param name="preAllocateBytes">The exact raw byte capacity to reserve.</param>
    /// <param name="returnMemoryOnDispose">The final storage cleanup policy.</param>
    public NativePool(
        NativeMemoryBudget budget,
        int preLease,
        nuint preAllocateBytes,
        NativeMemoryReturn returnMemoryOnDispose)
        : this(preLease, preAllocateBytes, returnMemoryOnDispose, budget, requireBudget: true)
    {
    }

    /// <summary>Frees idle slabs until the byte budget is met.</summary>
    public nuint TrimRetainedMemoryByBytes(nuint bytesToRelease) =>
        TrimRetainedMemory(bytesToRelease);

    /// <summary>Frees idle slabs for one typed request budget.</summary>
    public nuint TrimRetainedMemoryByLeaseSize(int leaseLength = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(leaseLength);
        nuint bytes = checked(
            (nuint)(uint)leaseLength
            * (nuint)System.Runtime.CompilerServices.Unsafe.SizeOf<T>());
        return TrimRetainedMemory(bytes);
    }
}
