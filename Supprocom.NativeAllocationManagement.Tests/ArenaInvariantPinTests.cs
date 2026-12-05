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

    // The arena bump aligns with a mask, so every alignment it receives must be
    // a power of two. No public API takes an alignment; they come from here.
    [Fact]
    public void ArenaAlignmentSourcesArePowersOfTwo()
    {
        Assert.All(
            new[]
            {
                NativeTypeLayout.Alignment<byte>(), NativeTypeLayout.Alignment<short>(),
                NativeTypeLayout.Alignment<int>(), NativeTypeLayout.Alignment<long>(),
                NativeTypeLayout.Alignment<decimal>(), NativeTypeLayout.Alignment<Guid>(),
                NativeTypeLayout.Alignment<Odd3>(), NativeTypeLayout.Alignment<Odd24>(),
                NativeTypeLayout.Alignment<Mixed>(), NativeTypeLayout.Alignment<string>(),
            },
            alignment => Assert.True(BitOperations.IsPow2(alignment)));

        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentArenaLease<Odd3> a = arena.Scratch<Odd3>(5, static w => w.Fill(default!));
        ConcurrentArenaLease<Odd24> b = arena.Scratch<Odd24>(5, static w => w.Fill(default!));
        ConcurrentArenaLease<Mixed> c = arena.Scratch<Mixed>(5, static w => w.Fill(default!));
        Assert.Equal(5, a.Length + b.Length + c.Length - 10);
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
        for (int i = 0; i < 8; i++)
        {
            _ = arena.Scratch<long>(4096, static w => w.Fill(default!));
        }

        return arena.GetStatistics().SegmentCount;
    }
}
