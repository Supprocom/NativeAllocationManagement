namespace Supprocom.NativeAllocationManagement.Tests;

// Seeded multi-thread stress over the concurrent pool, transfers, shared and
// weak bindings and the concurrent arena. Each test ends by checking that no
// storage is outstanding and no payload came back twice or never.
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
    public void UpgradeRacingTheLastReleaseNeverReadsReturnedStorage()
    {
        const int Iterations = 4000;
        long upgraded = 0;
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            NativeTransfer<int>? source = NativeTransfer<int>.Create(64, iteration);
            NativeShared<int> strong = NativeShared<int>.Create(ref source, new NativeSharingPreparation(4, 4));
            Assert.True(strong.TryDowngrade(out NativeWeak<int> weak, out _));
            int marker = iteration;
            Exception? failure = null;
            using Barrier gate = new(2);
            Thread upgrader = new(() =>
            {
                try
                {
                    gate.SignalAndWait();
                    if (weak.TryUpgrade(out NativeShared<int> again, out _))
                    {
                        Interlocked.Increment(ref upgraded);
                        again.Access(view => { for (int i = 0; i < view.Length; i++) Assert.Equal(marker, view[i]); });
                        again.Dispose();
                    }
                    _ = weak.TryRead(view => view[0], out _);
                }
                catch (Exception exception) { failure = exception; }
            });
            upgrader.Start();
            gate.SignalAndWait();
            strong.Dispose();
            Assert.True(upgrader.Join(Limit));
            Assert.Null(failure);
            Assert.True(weak.IsExpired);
            NativeSharingStatistics after = weak.CaptureSnapshot();
            Assert.Equal(1, after.PayloadReturnCount);
            Assert.Equal(0, after.ActiveReadCount);
            weak.Dispose();
        }
    }

    [Fact]
    public void ManyStrongBindingsReleasedFromManyThreadsReturnThePayloadOnce()
    {
        for (int iteration = 0; iteration < 300; iteration++)
        {
            NativeTransfer<long>? source = NativeTransfer<long>.Create(32, iteration);
            NativeShared<long> root = NativeShared<long>.Create(ref source, new NativeSharingPreparation(8, 2));
            NativeShared<long>[] shares = new NativeShared<long>[7];
            for (int index = 0; index < shares.Length; index++)
            {
                Assert.True(root.TryShare(out shares[index], out _));
            }

            Assert.True(root.TryDowngrade(out NativeWeak<long> weak, out _));
            NativeShared<long>[] all = [root, .. shares];
            long expected = iteration;
            RunAll(8, id =>
            {
                for (int k = 0; k < 20; k++)
                {
                    if (all[id].Read(view => view[31]) != expected) throw new InvalidOperationException("bad read");
                    _ = weak.TryRead(view => view[0], out _);
                }

                all[id].Dispose();
            });
            Assert.True(weak.IsExpired);
            NativeSharingStatistics statistics = weak.CaptureSnapshot();
            Assert.Equal(1, statistics.PayloadReturnCount);
            Assert.Equal(0, statistics.ActiveReadCount);
            weak.Dispose();
        }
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
                    ArenaLease<long> scratch = arena.Scratch(500, marker);
                    using Pooled<long> lease = pool.Rent(300, marker);
                    NativeTransfer<long> transfer = NativeTransfer<long>.Create(200, marker);
                    Thread.Yield();
                    if (scratch.Read(view => view[0] != marker || view[499] != marker)
                        || lease.Read(view => view[0] != marker || view[299] != marker)
                        || transfer.Read(view => view[0] != marker || view[199] != marker))
                    {
                        Interlocked.Increment(ref failures);
                    }

                    transfer.Dispose();
                }
            });
        }

        Assert.Equal(0, Volatile.Read(ref failures));
    }

    // Producers share payloads and hand a strong binding and a weak observer to
    // consumers on other threads, so sharing controls park on the consuming
    // thread and are reused by the producers. A reused control must never show
    // one payload's contents through another lifetime's bindings.
    [Fact]
    public void ControlsReusedAcrossThreadsNeverMixPayloads()
    {
        const int PerProducer = 3000;
        using System.Collections.Concurrent.BlockingCollection<(NativeShared<int> Strong, NativeWeak<int> Weak, int Marker)> queue = new(64);
        long bad = 0;
        long disposed = 0;
        Thread[] consumers = new Thread[2];
        for (int index = 0; index < consumers.Length; index++)
        {
            consumers[index] = new Thread(() =>
            {
                foreach ((NativeShared<int> strong, NativeWeak<int> weak, int marker) in queue.GetConsumingEnumerable())
                {
                    if (!weak.TryRead(view => view[0], out int seen) || seen != marker) Interlocked.Increment(ref bad);
                    if (strong.Read(view => view[view.Length - 1]) != marker) Interlocked.Increment(ref bad);
                    strong.Dispose();
                    if (weak.TryUpgrade(out NativeShared<int> again, out _))
                    {
                        // Only possible if nothing else released it: it cannot be, after the last strong.
                        Interlocked.Increment(ref bad);
                        again.Dispose();
                    }

                    if (!weak.IsExpired) Interlocked.Increment(ref bad);
                    NativeSharingStatistics statistics = weak.CaptureSnapshot();
                    if (statistics.PayloadReturnCount != 1 || statistics.ActiveReadCount != 0) Interlocked.Increment(ref bad);
                    weak.Dispose();
                    Interlocked.Increment(ref disposed);
                }
            });
            consumers[index].Start();
        }

        RunAll(2, id =>
        {
            Random random = new(900 + id);
            for (int iteration = 0; iteration < PerProducer; iteration++)
            {
                int marker = id * 1_000_000 + iteration;
                NativeTransfer<int>? source = NativeTransfer<int>.Create(1 + random.Next(40), marker);
                NativeShared<int> strong = NativeShared<int>.Create(ref source, new NativeSharingPreparation(2, 2));
                Assert.True(strong.TryDowngrade(out NativeWeak<int> weak, out _));
                queue.Add((strong, weak, marker));
            }
        });
        queue.CompleteAdding();
        foreach (Thread consumer in consumers)
        {
            Assert.True(consumer.Join(Limit));
        }

        Assert.Equal(0, Volatile.Read(ref bad));
        Assert.Equal(2 * PerProducer, Volatile.Read(ref disposed));
    }
}
