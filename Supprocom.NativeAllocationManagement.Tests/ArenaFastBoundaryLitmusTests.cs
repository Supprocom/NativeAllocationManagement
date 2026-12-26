using System.Diagnostics;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ArenaFastBoundaryLitmusTests
{
    // The owner thread enters the fast local state (store hazard, load closing)
    // while a foreign thread closes the boundary (store closing, load hazard).
    // Without a store-load fence on both sides each can miss the other, and the
    // release completes while an operation is entered. A generation change
    // during an operation's body is that miss.
    [Fact]
    public void ForeignReleaseCannotCompleteInsideEnteredFastOperation()
    {
        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.ToNativeMemory);
        int stop = 0;
        int violations = 0;
        Thread closer = new(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                try
                {
                    arena.ReleaseLeasesToNativeMemory();
                }
                catch (NativeAllocationException)
                {
                    // Refused: the owner thread holds the lane. Try again.
                }
            }
        });
        closer.Start();

        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 1000 && Volatile.Read(ref violations) == 0)
        {
            try
            {
                ConcurrentArenaLease<int> lease = arena.Scratch<int>(4, static w => w.Fill(default!));
                lease.Access(view =>
                {
                    long before = arena.GetStatistics().Generation;
                    Thread.SpinWait(2000);
                    if (arena.GetStatistics().Generation != before)
                    {
                        Interlocked.Increment(ref violations);
                    }
                });
            }
            catch (NativeAllocationException)
            {
                // Refused during the boundary; the next lease retries.
            }
        }

        Volatile.Write(ref stop, 1);
        closer.Join();
        Assert.Equal(0, violations);
    }
}
