using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ArenaInvariantPinTests
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Odd3(byte A, byte B, byte C);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Odd24(long A, long B, long C);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Mixed(byte A, long B, short C);

    [Fact]
    public unsafe void ArenaAlignmentSourcesArePowersOfTwo()
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ArenaLease<Odd3> a = arena.Scratch<Odd3>(5, static w => w.Fill(default));
        ArenaLease<Odd24> b = arena.Scratch<Odd24>(5, static w => w.Fill(default));
        ArenaLease<Mixed> c = arena.Scratch<Mixed>(5, static w => w.Fill(default));
        Assert.Equal(5, a.Length + b.Length + c.Length - 10);
        Assert.True(((nuint)Unsafe.AsPointer(ref b.AsSpan()[0]) & ((nuint)IntPtr.Size - 1)) == 0);
        Assert.True(((nuint)Unsafe.AsPointer(ref c.AsSpan()[0]) & ((nuint)IntPtr.Size - 1)) == 0);
        Assert.True(BitOperations.IsPow2(IntPtr.Size));
    }

    // The owner is unreachable once GetStatistics starts; its guard finalizer
    // frees the segments. The walk must finish before that can matter.
    [Fact]
    public void ArenaStatisticsSurviveOwnerBecomingUnreachable()
    {
        for (int round = 0; round < 20; round++)
        {
            long segments = StatisticsOfUnreferencedArena();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.True(segments > 0);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The arena is left undisposed on purpose: the test reads statistics while the owner becomes unreachable.")]
    private static long StatisticsOfUnreferencedArena()
    {
        NativeArena arena = new(preAllocateBytes: 4096, NativeMemoryReturn.Free);
        _ = arena.Scratch<int>(16, static w => w.Fill(1));
        return arena.GetStatistics().SegmentCount;
    }
}
