#pragma warning disable CA5394 // Stress sizes and roles need no secure randomness.
using System.Collections.Concurrent;
using System.Numerics;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Stress modes for per-thread NativePool and cross-thread NativeTransfer: churn, transfer, threads and poolwide.</summary>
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

        ConcurrentDictionary<nint, byte> marks = new();
        ConcurrentQueue<(NativeTransfer<int> Transfer, long Tag)> intQueue = new();
        ConcurrentQueue<(NativeTransfer<byte> Transfer, long Tag)> byteQueue = new();
        bool trimPeriodically = scenario is "poolwide";
        return StressRun.Run(
            "stress-pool",
            scenario,
            threads,
            extra: 0,
            seconds,
            (run, i) => scenario switch
            {
                "transfer" => i % 2 == 0 ? Transfer(intQueue, run, i, marks) : Transfer(byteQueue, run, i, marks),
                "threads" when i / 2 % 2 == 1 => i % 2 == 0 ? Spawn<int>(run, i, marks) : Spawn<byte>(run, i, marks),
                _ => i % 2 == 0 ? Churn<int>(run, i, marks, long.MaxValue, trimPeriodically) : Churn<byte>(run, i, marks, long.MaxValue, trimPeriodically),
            },
            run =>
            {
                Drain(intQueue, run, marks);
                Drain(byteQueue, run, marks);
            });
    }

    private static long Churn<T>(StressRun run, int id, ConcurrentDictionary<nint, byte> marks, long limit, bool trimPeriodically)
        where T : unmanaged, INumber<T>
    {
        using NativePool<T> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Random rng = new();
        long n = 0;
        while (n < limit && !run.Stopped)
        {
            ChurnOnce(pool, run, rng, ((long)id << 40) + (n * 131), marks, n);
            n++;
            if (trimPeriodically && (n & 63) == 0)
            {
                NativeOwnerStatistics stats = pool.GetStatistics();
                if (stats.RequestedBytes < 0 || stats.RetainedBytes < 0)
                {
                    run.Fail($"negative statistics: {stats}");
                }

                switch (rng.Next(3))
                {
                    case 0: pool.TrimRetainedMemory(); break;
                    case 1: pool.TrimRetainedMemoryByBytes(4096); break;
                    default: pool.TrimRetainedMemoryByLeaseSize(64); break;
                }
            }
        }

        NativeOwnerStatistics settled = pool.GetStatistics();
        if (settled.RequestedBytes != 0 || settled.BorrowedBytes != 0)
        {
            run.Fail($"{typeof(T).Name} pool: {settled.RequestedBytes} requested and {settled.BorrowedBytes} borrowed bytes after every lease was returned");
        }

        return n;
    }

    private static void ChurnOnce<T>(NativePool<T> pool, StressRun run, Random rng, long tag, ConcurrentDictionary<nint, byte> marks, long n)
        where T : unmanaged, INumber<T>
    {
        int length = 1 << rng.Next(0, 15);
        length += rng.Next(length);
        T value = T.CreateTruncating(tag);
        using Pooled<T> lease = (n & 1) == 0
            ? pool.Rent(length, value)
            : NativePool<T>.Shared.Rent(length, value);
        Verify(run, lease.Read(view => StressCheck<T>.Invoke(view.AsSpan(), (tag, 0, null, false))), "Rent(length, value) content");

        if (lease.Read(view => StressFill<T>.Invoke(view.AsSpan(), (tag + 1, 1, marks, false))) != 0)
        {
            run.Fail("a block was handed out while still in use");
        }

        if ((n & 15) == 0)
        {
            Thread.Yield();
        }

        Verify(run, lease.Read(view => StressCheck<T>.Invoke(view.AsSpan(), (tag + 1, 1, marks, true))), "tag read-back");
    }

    private static void Verify(StressRun run, int bad, string what)
    {
        if (bad != 0)
        {
            run.Fail($"{bad} wrong elements in {what}");
        }
    }

    private static long Transfer<T>(ConcurrentQueue<(NativeTransfer<T> Transfer, long Tag)> queue, StressRun run, int id, ConcurrentDictionary<nint, byte> marks)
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
                T value = filled ? T.CreateTruncating(tag) : T.Zero;
                NativeTransfer<T> transfer = NativeTransfer<T>.Create(length, value);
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

    private static void Consume<T>(NativeTransfer<T> transfer, long tag, StressRun run, ConcurrentDictionary<nint, byte> marks, bool move)
        where T : unmanaged, INumber<T>
    {
        NativeTransfer<T>? source = transfer;
        using NativeTransfer<T> owned = move ? NativeTransfer<T>.Move(ref source) : transfer;
        Verify(run, owned.Process<StressState, int, StressCheck<T>>((tag + 1, 1, marks, true)), "transferred tag read-back");
    }

    private static void Drain<T>(ConcurrentQueue<(NativeTransfer<T> Transfer, long Tag)> queue, StressRun run, ConcurrentDictionary<nint, byte> marks)
        where T : unmanaged, INumber<T>
    {
        while (queue.TryDequeue(out (NativeTransfer<T> Transfer, long Tag) item))
        {
            Consume(item.Transfer, item.Tag, run, marks, move: false);
        }
    }

    private static long Spawn<T>(StressRun run, int id, ConcurrentDictionary<nint, byte> marks)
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
                children[k] = new Thread(() => counts[slot] = Churn<T>(run, (id * 1000) + slot, marks, limit, trimPeriodically: false));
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
}
