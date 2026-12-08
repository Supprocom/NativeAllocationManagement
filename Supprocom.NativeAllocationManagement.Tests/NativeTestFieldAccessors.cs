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

    extension<T>(NativeBuilder<T> builder)
        where T : unmanaged
    {
        internal object ControlForTest => BuilderControlField(builder);
    }

    extension<T>(NativeBuilderControl<T> control)
        where T : unmanaged
    {
        internal bool HasSpareForTest => BuilderControlSpareField(control).Pointer != IntPtr.Zero;
    }

    extension<T>(NativeTransfer<T> transfer)
        where T : unmanaged
    {
        internal object? ControlForTest
        {
            get
            {
                NativeTransfer<T> copy = transfer;
                return TransferControlField(ref copy);
            }
        }
    }

    extension(NativeLayoutReservation reservation)
    {
        internal object? ControlForTest
        {
            get
            {
                NativeLayoutReservation copy = reservation;
                return LayoutReservationControlField(ref copy);
            }
        }
    }

    extension(NativeLayoutOwner owner)
    {
        internal object? ControlForTest
        {
            get
            {
                NativeLayoutOwner copy = owner;
                return LayoutOwnerControlField(ref copy);
            }
        }
    }

    extension<T>(NativeMemoryReservation<T> reservation)
        where T : unmanaged
    {
        internal object? ControlForTest => reservation.Control;
    }

    extension<T>(NativePool<T> pool)
        where T : unmanaged
    {
        internal NativePool<T>.Slab SlabForTest(int index) => PoolSlabsField(pool)[index];

        internal (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest
        {
            get
            {
                int length = PoolSlabsField(pool).Length;
                return (length, length, 0, 0);
            }
        }
    }

    extension<T>(NativePreparedPool<T> pool)
        where T : unmanaged
    {
        internal int CurrentAllocationRecordCountForTest => PreparedPoolLiveLeaseCountField(pool);

        internal (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest
        {
            get
            {
                int slabs = PreparedPoolSlabsField(pool).Length;
                int pages = PreparedPoolPagesField(pool).Length;
                return (slabs, slabs, 0, pages);
            }
        }
    }
}
