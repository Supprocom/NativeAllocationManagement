#pragma warning disable CA5394 // Stress sizes and roles need no secure randomness.
using System.Collections.Concurrent;
using System.Numerics;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Stress modes for NativeConcurrentPool: churn, transfer, threads and poolwide, on int and byte pools.</summary>
internal static class PoolStress
{
    internal static int Run(int threads, int seconds, string scenario)
    {
        if (scenario is "all")
        {
            int result = 0;
            foreach (string each in (string[])["churn", "transfer", "threads", "poolwide"])
            {
                result |= Run(threads, seconds, each);
            }

            return result;
        }

        if (scenario is not ("churn" or "transfer" or "threads" or "poolwide"))
        {
            throw new ArgumentException("Scenario must be churn, transfer, threads, poolwide or all.", nameof(scenario));
        }

        using NativeConcurrentPool<int> ints = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativeConcurrentPool<byte> bytes = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        // Pool-wide invalidation can free a block under a worker that still has its mark, so that scenario has none.
        ConcurrentDictionary<nint, byte>? marks = scenario is "poolwide" ? null : new();
        ConcurrentQueue<(NativeTransfer<int> Transfer, long Tag)> intQueue = new();
        ConcurrentQueue<(NativeTransfer<byte> Transfer, long Tag)> byteQueue = new();
        return StressRun.Run(
            "stress-pool",
            scenario,
            threads,
            extra: scenario is "poolwide" ? 1 : 0,
            seconds,
            (run, i) => scenario switch
            {
                "transfer" => i % 2 == 0 ? Transfer(ints, intQueue, run, i, marks) : Transfer(bytes, byteQueue, run, i, marks),
                "threads" when i / 2 % 2 == 1 => i % 2 == 0 ? Spawn(ints, run, i, marks) : Spawn(bytes, run, i, marks),
                "poolwide" when i == threads => Maintain(ints, bytes, run),
                _ => i % 2 == 0 ? Churn(ints, run, i, marks, long.MaxValue) : Churn(bytes, run, i, marks, long.MaxValue),
            },
            run =>
            {
                Drain(intQueue, run, marks);
                Drain(byteQueue, run, marks);
                Settle(ints, run);
                Settle(bytes, run);
            });
    }

    private static long Churn<T>(NativeConcurrentPool<T> pool, StressRun run, int id, ConcurrentDictionary<nint, byte>? marks, long limit)
        where T : unmanaged, INumber<T>
    {
        Random rng = new();
        long n = 0;
        while (n < limit && !run.Stopped)
        {
            try
            {
                ChurnOnce(pool, run, rng, ((long)id << 40) + (n * 131), marks, n);
                n++;
            }
            catch (NativeAllocationException) when (marks is null)
            {
                // A pool-wide release or return invalidated the lease: the documented outcome.
            }
        }

        return n;
    }

    private static void ChurnOnce<T>(NativeConcurrentPool<T> pool, StressRun run, Random rng, long tag, ConcurrentDictionary<nint, byte>? marks, long n)
        where T : unmanaged, INumber<T>
    {
        int length = 1 << rng.Next(0, 15);
        length += rng.Next(length);
        int kind = rng.Next(4);
        if (kind == 3)
        {
            Verify(run, pool.Process<StressState, int, StressCheck<T>>(length, T.CreateTruncating(tag), (tag, 0, null, false)), "Process(length, value)");
            return;
        }

        using ConcurrentPooled<T> lease = kind == 2 ? pool.RentUninitialized(length) : pool.Rent(length, T.CreateTruncating(tag));
        if (kind != 2)
        {
            Verify(run, lease.Process<StressState, int, StressCheck<T>>(length, (tag, 0, null, false)), "Rent(length, value) content");
        }

        if (lease.Process<StressState, int, StressFill<T>>(length, (tag + 1, 1, marks, false)) != 0)
        {
            run.Fail("a block was handed out while still in use");
        }

        if ((n & 15) == 0)
        {
            Thread.Yield();
        }

        Verify(run, lease.Process<StressState, int, StressCheck<T>>(length, (tag + 1, 1, marks, true)), "tag read-back");
    }

    private static void Verify(StressRun run, int bad, string what)
    {
        if (bad != 0)
        {
            run.Fail($"{bad} wrong elements in {what}");
        }
    }

    // Leases are produced and consumed by whichever thread draws the role, so most are disposed on another thread.
    private static long Transfer<T>(NativeConcurrentPool<T> pool, ConcurrentQueue<(NativeTransfer<T> Transfer, long Tag)> queue, StressRun run, int id, ConcurrentDictionary<nint, byte>? marks)
        where T : unmanaged, INumber<T>
    {
        Random rng = new();
        long n = 0;
        while (!run.Stopped)
        {
            long tag = ((long)id << 40) + (n++ * 131);
            if (queue.Count < 64 && rng.Next(2) == 0)
            {
                int length = 1 << rng.Next(0, 13);
                length += rng.Next(length);
                bool filled = rng.Next(2) == 0;
                NativeTransfer<T> transfer = filled ? pool.RentTransferable(length, T.CreateTruncating(tag)) : pool.RentTransferable(length, static writer => writer.Fill(T.Zero));
                Verify(run, transfer.Process<StressState, int, StressCheck<T>>((filled ? tag : 0, 0, null, false)), "transferable content");
                if (transfer.Process<StressState, int, StressFill<T>>((tag + 1, 1, marks, false)) != 0)
                {
                    run.Fail("a transferable block was handed out while still in use");
                }

                queue.Enqueue((transfer, tag));
            }
            else if (queue.TryDequeue(out (NativeTransfer<T> Transfer, long Tag) item))
            {
                Consume(item.Transfer, item.Tag, run, marks, rng.Next(2) == 0);
            }
        }

        return n;
    }

    private static void Consume<T>(NativeTransfer<T> transfer, long tag, StressRun run, ConcurrentDictionary<nint, byte>? marks, bool move)
        where T : unmanaged, INumber<T>
    {
        NativeTransfer<T>? source = transfer;
        using NativeTransfer<T> owned = move ? NativeTransfer<T>.Move(ref source) : transfer;
        Verify(run, owned.Process<StressState, int, StressCheck<T>>((tag + 1, 1, marks, true)), "transferred tag read-back");
    }

    private static void Drain<T>(ConcurrentQueue<(NativeTransfer<T> Transfer, long Tag)> queue, StressRun run, ConcurrentDictionary<nint, byte>? marks)
        where T : unmanaged, INumber<T>
    {
        while (queue.TryDequeue(out (NativeTransfer<T> Transfer, long Tag) item))
        {
            Consume(item.Transfer, item.Tag, run, marks, move: false);
        }
    }

    // Short-lived threads rent and return a few times, then exit with their last block in their thread cache.
    private static long Spawn<T>(NativeConcurrentPool<T> pool, StressRun run, int id, ConcurrentDictionary<nint, byte>? marks)
        where T : unmanaged, INumber<T>
    {
        Random rng = new();
        long total = 0;
        while (!run.Stopped)
        {
            long[] counts = new long[4];
            Thread[] children = new Thread[counts.Length];
            for (int k = 0; k < children.Length; k++)
            {
                int slot = k;
                long limit = 1 + rng.Next(8);
                children[k] = new Thread(() => counts[slot] = Churn(pool, run, (id * 1000) + slot, marks, limit));
                children[k].Start();
            }

            foreach (Thread child in children)
            {
                child.Join();
            }

            total += counts.Sum();
        }

        return total;
    }

    // Statistics and trim run beside the workers; pool-wide release and return invalidate leases (or refuse while one is out).
    private static long Maintain(NativeConcurrentPool<int> ints, NativeConcurrentPool<byte> bytes, StressRun run)
    {
        Random rng = new();
        long n = 0;
        while (!run.Stopped)
        {
            try
            {
                NativeOwnerStatistics stats = rng.Next(2) == 0 ? ints.GetStatistics() : bytes.GetStatistics();
                if (stats.RequestedBytes < 0 || stats.RetainedBytes < 0)
                {
                    run.Fail($"negative statistics: {stats}");
                }

                switch (rng.Next(9))
                {
                    case 0: ints.TrimRetainedMemory(); break;
                    case 1: bytes.TrimRetainedMemoryByBytes(4096); break;
                    case 2: ints.TrimRetainedMemoryByLeaseSize(64); break;
                    case 3: bytes.ReleaseLeasesToGarbageCollector(); break;
                    case 4: ints.ReleaseLeasesToNativeMemory(); break;
                    case 5:
                        bytes.ReturnMemoryToNativeMemory();
                        bytes.LeaseFromMemory();
                        break;
                    case 6:
                        ints.ReturnMemoryToGarbageCollector();
                        ints.LeaseFromMemory();
                        break;
                    default: break;
                }
            }
            catch (NativeAllocationException)
            {
                // Refused with NativeAllocationInUseException while a lease is out, or state raced a worker's own call.
            }

            n++;
            Thread.Sleep(rng.Next(3));
        }

        return n;
    }

    private static void Settle<T>(NativeConcurrentPool<T> pool, StressRun run)
    {
        try
        {
            pool.LeaseFromMemory();
        }
        catch (NativeAllocationException)
        {
            // Already active.
        }

        NativeOwnerStatistics stats = pool.GetStatistics();
        if (stats.RequestedBytes != 0 || stats.BorrowedBytes != 0)
        {
            run.Fail($"{typeof(T).Name} pool: {stats.RequestedBytes} requested and {stats.BorrowedBytes} borrowed bytes after every lease was returned");
        }

        pool.Dispose();

        // ReturnMemoryToGarbageCollector detaches storage for finalization: collect before counting it as leaked.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        stats = pool.GetStatistics();
        if (stats.OutstandingNativeBytes != 0)
        {
            run.Fail($"{typeof(T).Name} pool: {stats.OutstandingNativeBytes} outstanding native bytes after dispose");
        }
    }
}
