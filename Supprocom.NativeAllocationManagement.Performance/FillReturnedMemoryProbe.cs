using System.Globalization;
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Performance;

// Exercises every returned-memory reuse path in a fresh process so tests can verify
// both FillReturnedMemory=true (0xDD fill) and FillReturnedMemory=false (existing contents).
internal static class FillReturnedMemoryProbe
{
    // UGG override: UGG7001
    // Why: Each row rents sixteen ints as specified by the debug-fill verification cases.
    private const int ElementCount = 16;

    // UGG override: UGG7001
    // Why: Each row initializes every int to one so the 0xDD pattern contrasts with live data.
    private const int InitialValue = 1;

    // UGG override: UGG7001
    // Why: Four 0xDD bytes form the int pattern read back from filled returned memory.
    private const int ReturnedPattern = unchecked((int)0xDDDDDDDD);

    internal static int Run(string kind)
    {
        return kind switch
        {
            "pool" => RunPool(),
            "arena-reset" => RunArenaReset(),
            "arena-recycle-scoped" => RunArenaRecycleScoped(),
            "arena-dispose" => RunArenaDispose(),
            "region" => RunRegion(),
            "prepared-pool" => RunPreparedPool(),
            "concurrent-pool" => RunConcurrentPoolCached(),
            "concurrent-pool-locked" => RunConcurrentPoolLocked(),
            "concurrent-pool-transfer" => RunConcurrentPoolTransfer(crossThread: false),
            "concurrent-pool-transfer-remote" => RunConcurrentPoolTransfer(crossThread: true),
            "concurrent-arena-scoped" => RunConcurrentArenaScoped(),
            "transfer" => RunTransfer(),
            "builder" => RunBuilder(),
            "large-block" => RunLargeBlock(),
            "concurrent-pool-string" => RunConcurrentPoolString(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown fill-returned probe kind."),
        };
    }

    private static int RunPool()
    {
        using NativePool<int> pool = new();
        Pooled<int> lease = pool.Rent(ElementCount, InitialValue);
        IntPtr pointer = pool.SlabForTest(0).Pointer;
        VerifyLive(pointer);
        lease.Dispose();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunArenaReset()
    {
        using NativeArena arena = new();
        ArenaLease<int> lease = arena.Scratch<int>(ElementCount, InitialValue);
        Span<int> span = lease.AsSpan();
        VerifyLive(span);
        arena.Reset();
#pragma warning disable NAM1051 // Probe intentionally reads returned storage after Reset.
        WriteReport(CopyInts(span));
#pragma warning restore NAM1051
        return 0;
    }

    private static int RunArenaRecycleScoped()
    {
        using NativeArena arena = new();
        ArenaLease<int> ordinary = arena.Scratch<int>(ElementCount, InitialValue);
        scoped ArenaLease<int> scopedLease = arena.ScratchScoped<int>(ElementCount, InitialValue);
        Span<int> scopedSpan = scopedLease.AsSpan();
        VerifyLive(scopedSpan);
        arena.RecycleScoped();
        Span<int> ordinarySpan = ordinary.AsSpan();
        int ordinaryFirst = ordinarySpan[0];
#pragma warning disable NAM1051 // Probe intentionally reads returned scoped storage after RecycleScoped.
        WriteReport(CopyInts(scopedSpan), ordinaryFirst);
#pragma warning restore NAM1051
        return 0;
    }

    private static int RunArenaDispose()
    {
        NativeArena arena = new();
        ArenaLease<int> lease = arena.Scratch<int>(ElementCount, InitialValue);
        Span<int> span = lease.AsSpan();
        VerifyLive(span);
        arena.Dispose();
#pragma warning disable NAM1051 // Probe intentionally reads kept storage after Dispose.
        WriteReport(CopyInts(span));
#pragma warning restore NAM1051
        return 0;
    }

    private static int RunRegion()
    {
        using NativeRegion region = new();
        Local<int> lease = region.Lease<int>(ElementCount, InitialValue);
        Span<int> span = lease.AsSpan();
        VerifyLive(span);
#pragma warning disable NAM1005 // Probe calls Dispose explicitly so the span stays in scope for inspection.
        region.Dispose();
#pragma warning restore NAM1005
#pragma warning disable NAM1051 // Probe intentionally reads kept region storage after Dispose.
        WriteReport(CopyInts(span));
#pragma warning restore NAM1051
        return 0;
    }

    private static int RunPreparedPool()
    {
        using NativePreparedPool<int> pool = new(
            new NativePoolPreparation(slotCount: 1, slotCapacity: ElementCount, slotsPerPage: 1),
            budget: null);
        PreparedPooled<int> lease = pool.Rent(ElementCount, InitialValue);
        Span<int> span = lease.AsSpan();
        VerifyLive(span);
        lease.Dispose();
#pragma warning disable NAM1051 // Probe intentionally reads returned prepared slot after Dispose.
        WriteReport(CopyInts(span));
#pragma warning restore NAM1051
        return 0;
    }

    private static int RunConcurrentPoolCached()
    {
        using NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> lease = pool.Rent(ElementCount, InitialValue);
        IntPtr pointer = GetAllocationPointer(lease.AllocationStateForComposite);
        VerifyLive(pointer);
        lease.Dispose();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunConcurrentPoolLocked()
    {
        using NativeConcurrentPool<int> pool = new();
        ConcurrentPooled<int> lease = pool.Rent(ElementCount, InitialValue);
        IntPtr pointer = GetAllocationPointer(lease.AllocationStateForComposite);
        long generation = lease.GenerationForComposite;
        long allocationId = lease.AllocationIdForComposite;
        VerifyLive(pointer);
        pool.KernelForTransfer.ReturnLease(generation, allocationId);
        lease.Dispose();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunConcurrentPoolTransfer(bool crossThread)
    {
        using NativeConcurrentPool<int> pool = new();
        NativeTransfer<int>? transfer = pool.RentTransferable(ElementCount, InitialValue);
        if (transfer?.ControlForTest is not NativeTransferControl<int> control
            || control.AllocationForTest is not NativeAllocation allocation)
        {
            transfer?.Dispose();
            throw new InvalidOperationException("The pooled transfer did not expose its allocation.");
        }

        IntPtr pointer = GetAllocationPointer(allocation);
        VerifyLive(pointer);
        if (crossThread)
        {
            Thread worker = new(static state =>
            {
                if (state is NativeTransfer<int> moved)
                {
                    moved.Dispose();
                }
            });
            worker.Start(NativeTransfer<int>.Move(ref transfer));
            worker.Join();
        }
        else
        {
            transfer?.Dispose();
        }

        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunConcurrentArenaScoped()
    {
        using NativeConcurrentArena arena = new();
        scoped ConcurrentArenaLease<int> lease = arena.ScratchScoped<int>(
            ElementCount,
            static writer => writer.Fill(InitialValue));
        IntPtr pointer = GetAllocationPointer(lease.AllocationStateForComposite);
        VerifyLive(pointer);
        arena.RecycleScoped();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunTransfer()
    {
        NativeTransfer<int> transfer = NativeTransfer<int>.Create(ElementCount, InitialValue);
        if (transfer.ControlForTest is not NativeBuilderControl<int> control)
        {
            transfer.Dispose();
            throw new InvalidOperationException("The transfer did not expose its builder control.");
        }

        IntPtr pointer = control.Block.Pointer;
        VerifyLive(pointer);
        transfer.Dispose();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunBuilder()
    {
        NativeBuilder<int> builder = new(preLease: ElementCount);
        for (int index = 0; index < ElementCount; index++)
        {
            builder.Append(InitialValue);
        }

        if (builder.ControlForTest is not NativeBuilderControl<int> control)
        {
            builder.Dispose();
            throw new InvalidOperationException("The builder did not expose its control.");
        }

        IntPtr pointer = control.Block.Pointer;
        VerifyLive(pointer);
        builder.Dispose();
        WriteReport(ReadInts(pointer));
        return 0;
    }

    private static int RunLargeBlock()
    {
        NativeBlock block = NativeBlockAllocator.AllocateReusable(
            NativeLargeBlocks.MinimumBytes,
            "Probe",
            "Probe",
            ownerId: 1);
        for (int index = 0; index < ElementCount; index++)
        {
            Marshal.WriteInt32(block.Pointer, index * sizeof(int), InitialValue);
        }

        VerifyLive(block.Pointer);
        NativeBlockAllocator.FreeOrKeep(block);
        WriteReport(ReadInts(block.Pointer));
        return 0;
    }

    private static int RunConcurrentPoolString()
    {
        using NativeConcurrentPool<string?> pool = new();
        {
            using ConcurrentPooled<string?> first = pool.Rent(ElementCount, "alpha");
            if (!string.Equals(first.Read(static view => view[0]), "alpha", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The initial string lease did not hold the expected value.");
            }
        }

        bool allNull;
        {
            using ConcurrentPooled<string?> second = pool.RentUninitialized(ElementCount);
            allNull = second.Read(static view =>
            {
                for (int index = 0; index < view.Length; index++)
                {
                    if (view[index] is not null)
                    {
                        return false;
                    }
                }

                return true;
            });
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"enabled={NativeMemoryAccounting.FillReturnedMemory} allNull={allNull}"));
        return 0;
    }

    private static IntPtr GetAllocationPointer(NativeAllocation allocation)
    {
        NativeSegment segment = allocation.Segment
            ?? throw new InvalidOperationException("The allocation has no native segment.");
        return segment.Pointer + checked((nint)allocation.OffsetBytes);
    }

    private static void VerifyLive(IntPtr pointer)
    {
        for (int index = 0; index < ElementCount; index++)
        {
            if (Marshal.ReadInt32(pointer, index * sizeof(int)) != InitialValue)
            {
                throw new InvalidOperationException("The live lease did not hold the initial value.");
            }
        }
    }

    private static void VerifyLive(ReadOnlySpan<int> span)
    {
        for (int index = 0; index < ElementCount; index++)
        {
            if (span[index] != InitialValue)
            {
                throw new InvalidOperationException("The live lease did not hold the initial value.");
            }
        }
    }

    private static int[] ReadInts(IntPtr pointer)
    {
        int[] values = new int[ElementCount];
        for (int index = 0; index < ElementCount; index++)
        {
            values[index] = Marshal.ReadInt32(pointer, index * sizeof(int));
        }

        return values;
    }

    private static int[] CopyInts(ReadOnlySpan<int> span)
    {
        int[] values = new int[ElementCount];
        for (int index = 0; index < ElementCount; index++)
        {
            values[index] = span[index];
        }

        return values;
    }

    private static void WriteReport(int[] values, int? ordinaryFirst = null)
    {
        bool allPattern = true;
        bool allInitial = true;
        foreach (int value in values)
        {
            allPattern &= value == ReturnedPattern;
            allInitial &= value == InitialValue;
        }

        string ordinarySuffix = ordinaryFirst.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" ordinaryFirst={ordinaryFirst.Value}")
            : string.Empty;
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"enabled={NativeMemoryAccounting.FillReturnedMemory} allPattern={allPattern} allInitial={allInitial} first=0x{values[0]:X8}{ordinarySuffix}"));
    }
}
