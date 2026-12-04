using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

/// <summary>Extension methods for ConcurrentPooled&lt;T&gt;.</summary>
public static class ConcurrentPooledExtensions
{
    /// <summary>Returns the logical range for direct use after one lease check.</summary>
    /// <remarks>
    /// While this lease is out, the pool's ReturnMemoryToNativeMemory, ReturnMemoryToGarbageCollector, ReleaseLeasesToNativeMemory, ReleaseLeasesToGarbageCollector and Dispose throw NativeAllocationInUseException, so the storage stays until the lease is disposed or, for a scoped lease, its scope ends.
    /// The compiler binds the span to the variable that holds this lease, so it cannot be returned, stored in an outer ref struct or assigned to an out parameter.
    /// It carries no ownership: use it only before Dispose.
    /// Declare a later-assigned span local as <c>scoped Span&lt;T&gt; s = default;</c>.
    /// The bundled analyzer reports later use.
    /// </remarks>
    // The in receiver is a non-scoped ref argument, so the span takes the lease variable's scope;
    // an instance method cannot add the unmanaged constraint, which makes reference elements a compile error.
    [NativeReceiverBorrow]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<T> AsSpan<T>(this in ConcurrentPooled<T> lease)
        where T : unmanaged =>
        lease.CheckedSpan();
}
