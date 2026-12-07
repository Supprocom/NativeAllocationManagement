namespace Supprocom.NativeAllocationManagement.Tests;

// Filled rents of the synchronized family through the shipped initializer overloads, so tests written
// against value fills keep their call shape while the family has no value overloads.
internal static class ConcurrentFilledRentExtensions
{
    internal static ConcurrentPooled<T> Rent<T>(this NativeConcurrentPool<T> pool, int length, T value) =>
        pool.Rent(length, writer => writer.Fill(value));

    internal static ConcurrentArenaLease<T> Scratch<T>(this NativeConcurrentArena arena, int length, T value) =>
        arena.Scratch<T>(length, writer => writer.Fill(value));

    [NativeReceiverBorrow]
    [NativeTransferFactory]
    internal static NativeTransfer<T> RentTransferable<T>(this NativeConcurrentPool<T> pool, int length, T value)
        where T : unmanaged =>
        pool.RentTransferable(length, writer => writer.Fill(value));
}
