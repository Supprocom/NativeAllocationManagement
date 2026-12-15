namespace Supprocom.NativeAllocationManagement.Tests;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5394:Do not use insecure randomness", Justification = "A fixed seed reproduces the operation sequence; no security decision depends on it.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "A worker's failure is captured and asserted on the test thread.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "HLQ013", Justification = "The loops index by worker number.")]
public sealed class NativeConcurrentSmartStressTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static void RunAll(int threads, Action<int> body)
    {
        Exception? failure = null;
        using Barrier start = new(threads);
        Thread[] workers = new Thread[threads];
        for (int index = 0; index < threads; index++)
        {
            int id = index;
            workers[index] = new Thread(() =>
            {
                try { start.SignalAndWait(Limit); body(id); }
                catch (Exception exception) { Interlocked.CompareExchange(ref failure, exception, null); }
            });
            workers[index].Start();
        }

        foreach (Thread worker in workers)
        {
            Assert.True(worker.Join(Limit));
        }

        if (failure is not null) throw new InvalidOperationException("worker failed", failure);
    }

    [Fact]
    public void ShortLivedThreadsReusingStacksKeepTheirOwnStorage()
    {
        long failures = 0;
        for (int wave = 0; wave < 60; wave++)
        {
            RunAll(8, id =>
            {
                for (int round = 0; round < 6; round++)
                {
                    long marker = (id + 1) * 1000L + round;
                    using NativeArena arena = new();
                    using NativePool<long> pool = new();
                    using NativeWorkspace<long> workspace = new(200);
                    ArenaLease<long> scratch = arena.Scratch(500, marker);
                    using Pooled<long> lease = pool.Rent(300, marker);
                    workspace.Initialize(200, writer => writer.Fill(marker));
                    Thread.Yield();
                    if (scratch.Read(view => view[0] != marker || view[499] != marker)
                        || lease.Read(view => view[0] != marker || view[299] != marker)
                        || workspace.Read(view => view[0] != marker || view[199] != marker))
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            });
        }

        Assert.Equal(0, Volatile.Read(ref failures));
    }
}
