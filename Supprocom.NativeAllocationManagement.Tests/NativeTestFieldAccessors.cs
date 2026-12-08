using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

internal static class NativeTestFieldAccessors
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeBuilderControl<T> BuilderControlField<T>(NativeBuilder<T> builder)
        where T : unmanaged;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spare")]
    private static extern ref NativeBlockSlot BuilderControlSpareField<T>(NativeBuilderControl<T> control)
        where T : unmanaged;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeTransferControl<T>? TransferControlField<T>(ref NativeTransfer<T> transfer)
        where T : unmanaged;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeLayoutControl? LayoutReservationControlField(ref NativeLayoutReservation reservation);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeLayoutControl? LayoutOwnerControlField(ref NativeLayoutOwner owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_slabs")]
    private static extern ref NativePool<T>.Slab[] PoolSlabsField<T>(NativePool<T> pool)
        where T : unmanaged;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_liveLeaseCount")]
    private static extern ref int PreparedPoolLiveLeaseCountField(NativePreparedPoolBase pool);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_slabs")]
    private static extern ref readonly NativePreparedPoolStorage.Slot[] PreparedPoolSlabsField(NativePreparedPoolBase pool);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pages")]
    private static extern ref readonly NativePreparedPoolStorage.Page[] PreparedPoolPagesField(NativePreparedPoolBase pool);

    internal static object ControlForTest<T>(this NativeBuilder<T> builder)
        where T : unmanaged =>
        BuilderControlField(builder);

    internal static bool HasSpareForTest<T>(this NativeBuilderControl<T> control)
        where T : unmanaged =>
        BuilderControlSpareField(control).Pointer != IntPtr.Zero;

    internal static object? ControlForTest<T>(this NativeTransfer<T> transfer)
        where T : unmanaged =>
        TransferControlField(ref transfer);

    internal static object? ControlForTest(this NativeLayoutReservation reservation) =>
        LayoutReservationControlField(ref reservation);

    internal static object? ControlForTest(this NativeLayoutOwner owner) =>
        LayoutOwnerControlField(ref owner);

    internal static object? ControlForTest<T>(this NativeMemoryReservation<T> reservation)
        where T : unmanaged =>
        reservation.Control;

    internal static NativePool<T>.Slab SlabForTest<T>(this NativePool<T> pool, int index)
        where T : unmanaged =>
        PoolSlabsField(pool)[index];

    internal static (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest<T>(this NativePool<T> pool)
        where T : unmanaged
    {
        int length = PoolSlabsField(pool).Length;
        return (length, length, 0, 0);
    }

    internal static int CurrentAllocationRecordCountForTest<T>(this NativePreparedPool<T> pool)
        where T : unmanaged =>
        PreparedPoolLiveLeaseCountField(pool);

    internal static (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest<T>(this NativePreparedPool<T> pool)
        where T : unmanaged
    {
        int slabs = PreparedPoolSlabsField(pool).Length;
        int pages = PreparedPoolPagesField(pool).Length;
        return (slabs, slabs, 0, pages);
    }
}
