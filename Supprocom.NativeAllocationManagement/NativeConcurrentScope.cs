using System.Diagnostics.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement;

/// <summary>A lexical lifetime for the scoped leases of one NativeConcurrentPool.</summary>
public readonly ref struct NativeConcurrentScope<T>
{
    // A default scope has no kernel; using one is a null reference, as for a default NativeRegion.
    private readonly NativeOwnerKernel _kernel;

    internal NativeConcurrentScope(NativeOwnerKernel kernel) =>
        _kernel = kernel;

    /// <summary>Initializes one synchronized lease that ends with this scope.</summary>
    /// <param name="length">The element count.</param>
    /// <param name="initializer">The bounded complete initializer.</param>
    /// <remarks>The compiler binds the lease to the variable that holds this scope, so it cannot be returned, stored in an outer ref struct or assigned to an out parameter. Disposing the lease early is allowed; the scope's end then skips it.</remarks>
    // [UnscopedRef] makes this scope a non-scoped ref argument, so the returned lease takes the
    // scope variable's lifetime, as NativeRegion.Lease does for Local.
    [UnscopedRef]
    public ConcurrentPooled<T> Lease(int length, NativeLeaseInitializer<T> initializer) =>
        new(_kernel.RentInitialized(length, scoped: true, initializer), length);

    /// <summary>Ends every lease made by this scope and reopens the pool's pool-wide calls.</summary>
    /// <remarks>Spans of the scope's leases are invalid after it. Call it through using, not directly: the analyzer reports an explicit call.</remarks>
    public void Dispose() => _kernel.RecycleScoped();
}
