namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeTransferRetirementRaceTests
{
    // A Move that closes admission while an Access callback is exiting must
    // return storage once both finish, without leaving RequestedBytes held
    // until finalization.
    [Fact]
    public void RacingMoveAndCallbackExitReturnsStorageImmediately()
    {
        using NativeConcurrentPool<byte> pool = new();
        NativeTransfer<byte>? current = null;
        int round = 0;
        int done = 0;
        int moverGo = 0;
        int retired = 0;
        int moved = 0;

        Thread mover = new(() =>
        {
            while (Volatile.Read(ref done) == 0)
            {
                while (Volatile.Read(ref moverGo) == 0)
                {
                    if (Volatile.Read(ref done) != 0)
                    {
                        return;
                    }

                    Thread.SpinWait(1);
                }

                Volatile.Write(ref moverGo, 0);
                NativeTransfer<byte>? transfer = Volatile.Read(ref current);
                if (transfer is null)
                {
                    continue;
                }

                try
                {
                    NativeTransfer<byte> destination = NativeTransfer<byte>.Move(ref transfer);
                    destination.Dispose();
                    moved++;
                }
                catch (InvalidOperationException)
                {
                    retired++;
                }

                Interlocked.Increment(ref round);
            }
        });
        mover.Start();

        try
        {
            for (int i = 0; i < 20_000; i++)
            {
                int expectedRound = round + 1;
                NativeTransfer<byte> transfer = pool.RentTransferable(1024, static writer => writer.Fill(1));
                Volatile.Write(ref current, transfer);
                transfer.Access(view =>
                {
                    Volatile.Write(ref moverGo, 1);
                    Thread.SpinWait(i & 15);
                    _ = view[0];
                });

                while (Volatile.Read(ref round) < expectedRound)
                {
                    Thread.SpinWait(1);
                }

                Assert.Equal(0, pool.GetStatistics().RequestedBytes);
            }
        }
        finally
        {
            Volatile.Write(ref done, 1);
            mover.Join();
        }

        Assert.True(retired > 0 || moved > 0);
    }
}
