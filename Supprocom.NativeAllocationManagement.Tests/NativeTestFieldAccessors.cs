using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement;

internal static class NativeTestFieldAccessors
{
    private static class Generic<T>
        where T : unmanaged
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
        internal static extern ref readonly NativeBuilderControl<T> BuilderControl(NativeBuilder<T> builder);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_spare")]
        internal static extern ref NativeBlockSlot BuilderControlSpare(NativeBuilderControl<T> control);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
        internal static extern ref readonly NativeTransferControl<T>? TransferControl(ref NativeTransfer<T> transfer);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pointer")]
        internal static extern ref readonly nint PooledPointer(ref Pooled<T> lease);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gen")]
        internal static extern ref readonly uint PooledGen(ref Pooled<T> lease);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_genFloor")]
        internal static extern ref uint PoolGenFloor(NativePool<T> pool);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_standalone")]
        internal static extern ref NativePool<T>.StandaloneSlot[]? PoolStandalone(NativePool<T> pool);

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_standaloneCount")]
        internal static extern ref int PoolStandaloneCount(NativePool<T> pool);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeLayoutControl? LayoutReservationControlField(ref NativeLayoutReservation reservation);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_control")]
    private static extern ref readonly NativeLayoutControl? LayoutOwnerControlField(ref NativeLayoutOwner owner);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_liveLeaseCount")]
    private static extern ref int PreparedPoolLiveLeaseCountField(NativePreparedPoolBase pool);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_slabs")]
    private static extern ref readonly NativePreparedPoolStorage.Slot[] PreparedPoolSlabsField(NativePreparedPoolBase pool);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pages")]
    private static extern ref readonly NativePreparedPoolStorage.Page[] PreparedPoolPagesField(NativePreparedPoolBase pool);

    internal static object ControlForTest<T>(this NativeBuilder<T> builder)
        where T : unmanaged =>
        Generic<T>.BuilderControl(builder);

    internal static bool HasSpareForTest<T>(this NativeBuilderControl<T> control)
        where T : unmanaged =>
        Generic<T>.BuilderControlSpare(control).Pointer != IntPtr.Zero;

    internal static object? ControlForTest<T>(this NativeTransfer<T> transfer)
        where T : unmanaged =>
        Generic<T>.TransferControl(ref transfer);

    internal static object? ControlForTest(this NativeLayoutReservation reservation) =>
        LayoutReservationControlField(ref reservation);

    internal static object? ControlForTest(this NativeLayoutOwner owner) =>
        LayoutOwnerControlField(ref owner);

    internal static object? ControlForTest<T>(this NativeMemoryReservation<T> reservation)
        where T : unmanaged =>
        reservation.Control;

    internal static nint PointerForTest<T>(this scoped ref readonly Pooled<T> lease)
        where T : unmanaged =>
        Generic<T>.PooledPointer(ref Unsafe.AsRef(in lease));

    internal static uint GenForTest<T>(this scoped ref readonly Pooled<T> lease)
        where T : unmanaged =>
        Generic<T>.PooledGen(ref Unsafe.AsRef(in lease));

    internal static nint FirstSegmentPointerForTest<T>(this NativePool<T> pool)
        where T : unmanaged =>
        pool.FirstSegmentPointerForTest();

    internal static void SetGenFloorForTest<T>(this NativePool<T> pool, uint value)
        where T : unmanaged
    {
        uint floor = (value & NativePool<T>.GenMask) & ~NativePool<T>.LeasedBit;
        ref uint genFloor = ref Generic<T>.PoolGenFloor(pool);
        if (floor > genFloor)
        {
            genFloor = floor;
        }

        NativePool<T>.StandaloneSlot[]? table = Generic<T>.PoolStandalone(pool);
        if (table is not null)
        {
            int count = Generic<T>.PoolStandaloneCount(pool);
            foreach (ref NativePool<T>.StandaloneSlot s in table.AsSpan(0, count))
            {
                if (!s.Retired
                    && (s.Gen & (NativePool<T>.LeasedBit | NativePool<T>.BorrowBit)) == 0
                    && (s.Gen & NativePool<T>.GenMask) < floor)
                {
                    s.Gen = floor | NativePool<T>.StandaloneBit;
                }
            }
        }
    }

    internal static uint FirstStandaloneRawGenForTest<T>(this NativePool<T> pool)
        where T : unmanaged
    {
        NativePool<T>.StandaloneSlot[]? table = Generic<T>.PoolStandalone(pool);
        return table is not null && Generic<T>.PoolStandaloneCount(pool) > 0
            ? table[0].Gen & NativePool<T>.GenMask
            : 0u;
    }

    internal static (int Slabs, int AvailableSlabs, int Bumps, int OwnerSegments) CurrentBankCapacitiesForTest<T>(this NativePool<T> pool)
        where T : unmanaged
    {
        int slots = pool.TotalSlotCapacityForTest();
        return (slots, slots, 0, 0);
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
