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
    public void PoolRentReturnTransferTrimAndStatisticsRaceLeaveNothingOutstanding()
    {
        using NativeConcurrentPool<int> pool = new();
        TransferQueue<int> channel = new();
        long stop = 0;
        Thread trimmer = new(() =>
        {
            Random random = new(7);
            while (Volatile.Read(ref stop) == 0)
            {
                _ = random.Next(3) switch
                {
                    0 => pool.TrimRetainedMemory(),
                    1 => pool.TrimRetainedMemoryByBytes(4096),
                    _ => (nuint)pool.GetStatistics().OutstandingNativeBytes
                };
                _ = pool.CaptureDiagnosticSnapshot();
            }
        });
        trimmer.Start();
        try
        {
            RunAll(6, id =>
            {
                Random random = new(100 + id);
                for (int iteration = 0; iteration < 6000; iteration++)
                {
                    int length = 1 + random.Next(300);
                    switch (random.Next(4))
                    {
                        case 0:
                            using (ConcurrentPooled<int> lease = pool.Rent(length, id))
                            {
                                lease.Access(span => { if (span[length - 1] != id) throw new InvalidOperationException("fill"); });
                            }
                            break;
                        case 1:
                            channel.Add(pool.RentTransferable(length, id * 1000 + length));
                            break;
                        default:
                            if (channel.TryTake(out NativeTransfer<int> taken))
                            {
                                _ = taken.Read(view => view[0] % 1000 == view.Length ? 0 : throw new InvalidOperationException("payload"));
                                taken.Dispose();
                            }
                            break;
                    }
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref stop, 1);
            Assert.True(trimmer.Join(Limit));
        }

        while (channel.TryTake(out NativeTransfer<int> rest)) rest.Dispose();
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
        pool.TrimRetainedMemory();
        Assert.Equal(0, pool.GetStatistics().OutstandingNativeBytes);
    }

    [Fact]
    public void ConcurrentArenaScratchRacingTrimAndStatisticsStaysConsistent()
    {
        using NativeConcurrentArena arena = new();
        long stop = 0;
        long scratched = 0;
        Thread observer = new(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                _ = arena.GetStatistics();
                _ = arena.CaptureDiagnosticSnapshot();
                _ = arena.TrimRetainedMemory();
            }
        });
        observer.Start();
        try
        {
            RunAll(6, id =>
            {
                Random random = new(500 + id);
                for (int iteration = 0; iteration < 4000; iteration++)
                {
                    int length = 1 + random.Next(200);
                    ConcurrentArenaLease<long> lease = arena.Scratch(length, (long)id);
                    lease.Access(span => { for (int i = 0; i < span.Length; i++) if (span[i] != id) throw new InvalidOperationException("overlap"); });
                    Interlocked.Add(ref scratched, (long)length * sizeof(long));
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref stop, 1);
            Assert.True(observer.Join(Limit));
        }

        // Scratch stays counted until the arena's leases are released; trim must not lose any of it.
        Assert.Equal(scratched, arena.GetStatistics().RequestedBytes);
        arena.ReleaseLeasesToNativeMemory();
        Assert.Equal(0, arena.GetStatistics().RequestedBytes);
    }

    // Threads that start and end back to back may take stacks, and so stack
    // blocks, that ended threads used. Another thread's checks release ended
    // threads' kept storage meanwhile; a live thread's storage must stay intact.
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
                    using NativeConcurrentPool<long> pool = new();
                    ArenaLease<long> scratch = arena.Scratch(500, marker);
                    using ConcurrentPooled<long> lease = pool.Rent(300, marker);
                    NativeTransfer<long> transfer = pool.RentTransferable(200, marker);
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

    // Ownership moves between threads while the pool's leases are released and
    // its memory trimmed. A lease the release ended may refuse its holder with
    // an allocation exception; nothing else may fail, and nothing stays counted.
    [Fact]
    public void MovedTransfersRacingReleaseLeasesAndTrimEndWithNothingOutstanding()
    {
        using NativeConcurrentPool<long> pool = new();
        TransferQueue<long> channel = new();
        long stop = 0;
        long refused = 0;
        Thread releaser = new(() =>
        {
            int turn = 0;
            while (Volatile.Read(ref stop) == 0)
            {
                // D3: a pool-wide release is refused while any lease is out.
                try
                {
                    switch (turn++ % 3)
                    {
                        case 0: pool.ReleaseLeasesToNativeMemory(); break;
                        case 1: pool.TrimRetainedMemory(); break;
                        default: pool.ReleaseLeasesToGarbageCollector(); break;
                    }
                }
                catch (NativeAllocationInUseException)
                {
                    Interlocked.Increment(ref refused);
                }
            }
        });
        releaser.Start();
        try
        {
            RunAll(4, id =>
            {
                Random random = new(30 + id);
                for (int iteration = 0; iteration < 2500; iteration++)
                {
                    try
                    {
                        if (random.Next(2) == 0)
                        {
                            NativeTransfer<long>? mine = pool.RentTransferable(1 + random.Next(100), (long)id);
                            NativeTransfer<long> moved = NativeTransfer<long>.Move(ref mine);
                            channel.Add(moved);
                        }
                        else if (channel.TryTake(out NativeTransfer<long> taken))
                        {
                            try { _ = taken.Read(view => view[0]); }
                            finally { taken.Dispose(); }
                        }
                    }
                    catch (NativeAllocationException)
                    {
                        Interlocked.Increment(ref refused);
                    }
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref stop, 1);
            Assert.True(releaser.Join(Limit));
        }

        while (channel.TryTake(out NativeTransfer<long> rest))
        {
            try { rest.Dispose(); }
            catch (NativeAllocationException) { }
        }

        pool.ReleaseLeasesToNativeMemory();
        pool.TrimRetainedMemory();
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
        Assert.Equal(0, pool.GetStatistics().OutstandingNativeBytes);
    }

    // Scratch ranges are filled and read back while the arena's leases are
    // released and its memory trimmed. A range the release ended may refuse
    // its holder with an allocation exception; a range that is accepted holds
    // exactly what its thread wrote, whatever lane or segment served it.
    [Fact]
    public void ScratchRacingReleaseLeasesAndTrimKeepsEveryAcceptedRangeIntact()
    {
        using NativeConcurrentArena arena = new();
        long stop = 0;
        long corrupt = 0;
        Thread releaser = new(() =>
        {
            int turn = 0;
            while (Volatile.Read(ref stop) == 0)
            {
                try
                {
                    if (turn++ % 2 == 0) arena.ReleaseLeasesToNativeMemory();
                    else _ = arena.TrimRetainedMemory();
                }
                catch (NativeAllocationException)
                {
                    // A scratch operation was entered: the release is refused as documented.
                }
            }
        });
        releaser.Start();
        try
        {
            RunAll(4, id =>
            {
                Random random = new(70 + id);
                for (int iteration = 0; iteration < 3000; iteration++)
                {
                    try
                    {
                        int length = 1 + random.Next(300);
                        ConcurrentArenaLease<long> lease = arena.Scratch(length, (long)id + 1);
                        if (lease.Read(view => { for (int i = 0; i < view.Length; i++) { if (view[i] != id + 1) return true; } return false; }))
                        {
                            Interlocked.Increment(ref corrupt);
                        }
                    }
                    catch (NativeAllocationException)
                    {
                        // The lease was ended by a release before its read.
                    }
                }
            });
        }
        finally
        {
            Interlocked.Exchange(ref stop, 1);
            Assert.True(releaser.Join(Limit));
        }

        Assert.Equal(0, Volatile.Read(ref corrupt));
        arena.ReleaseLeasesToNativeMemory();
        Assert.Equal(0, arena.GetStatistics().RequestedBytes);
    }

    private sealed class TransferQueue<TElement>
        where TElement : unmanaged
    {
        private readonly Queue<NativeTransfer<TElement>> _items = new();

        internal void Add(NativeTransfer<TElement> item)
        {
            lock (_items) _items.Enqueue(item);
        }

        internal bool TryTake(out NativeTransfer<TElement> item)
        {
            lock (_items) return _items.TryDequeue(out item);
        }
    }
}
