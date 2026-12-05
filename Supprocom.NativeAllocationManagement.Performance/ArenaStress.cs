#pragma warning disable CA5394 // Stress sizes and roles need no secure randomness.
using System.Collections.Concurrent;
using System.Numerics;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Stress modes for NativeConcurrentArena: churn on every thread's lane, and lane owners exiting while others work.</summary>
internal static class ArenaStress
{
    private const long ReleaseAtBytes = 32L << 20;

    internal static int Run(int threads, int seconds, string scenario)
    {
        if (scenario is "all")
        {
            return Run(threads, seconds, "churn") | Run(threads, seconds, "threads");
        }

        if (scenario is not ("churn" or "threads"))
        {
            throw new ArgumentException("Scenario must be churn, threads or all.", nameof(scenario));
        }

        using NativeConcurrentArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        ConcurrentDictionary<nint, byte> marks = new();
        // Arena ranges are only freed together, so workers hold the read side per batch and the release takes the write side.
        using ReaderWriterLockSlim gate = new();
        return StressRun.Run(
            "stress-arena",
            scenario,
            threads,
            extra: 1,
            seconds,
            (run, i) =>
                i == threads ? Maintain(arena, run, gate, marks)
                : scenario is "threads" && i / 2 % 2 == 1 ? (i % 2 == 0 ? Spawn<int>(arena, run, gate, marks, i) : Spawn<byte>(arena, run, gate, marks, i))
                : i % 2 == 0 ? Churn<int>(arena, run, gate, marks, i, long.MaxValue) : Churn<byte>(arena, run, gate, marks, i, long.MaxValue),
            run =>
            {
                arena.ReleaseLeasesToNativeMemory();
                NativeOwnerStatistics stats = arena.GetStatistics();
                if (stats.RequestedBytes != 0 || stats.BorrowedBytes != 0)
                {
                    run.Fail($"arena: {stats.RequestedBytes} requested and {stats.BorrowedBytes} borrowed bytes after release");
                }

                arena.Dispose();
                stats = arena.GetStatistics();
                if (stats.OutstandingNativeBytes != 0)
                {
                    run.Fail($"arena: {stats.OutstandingNativeBytes} outstanding native bytes after dispose");
                }
            });
    }

    private static long Churn<T>(NativeConcurrentArena arena, StressRun run, ReaderWriterLockSlim gate, ConcurrentDictionary<nint, byte> marks, int id, long limit)
        where T : unmanaged, INumber<T>
    {
        Random rng = new();
        long n = 0;
        while (n < limit && !run.Stopped)
        {
            gate.EnterReadLock();
            try
            {
                for (int batch = 0; batch < 32 && n < limit; batch++, n++)
                {
                    ChurnOnce<T>(arena, run, rng, ((long)id << 40) + (n * 131), marks);
                }
            }
            finally
            {
                gate.ExitReadLock();
            }
        }

        return n;
    }

    private static void ChurnOnce<T>(NativeConcurrentArena arena, StressRun run, Random rng, long tag, ConcurrentDictionary<nint, byte> marks)
        where T : unmanaged, INumber<T>
    {
        int length = 1 << rng.Next(0, 12);
        length += rng.Next(length);
        T value = T.CreateTruncating(tag);
        ConcurrentArenaLease<T> lease = arena.Scratch<T>(length, writer => writer.Fill(value));
        if (Run<T, StressCheck<T>>(lease, (tag, 0, null, false)) != 0)
        {
            run.Fail("Scratch(length, initializer) content is wrong");
        }

        if (Run<T, StressFill<T>>(lease, (tag + 1, 1, marks, false)) != 0)
        {
            run.Fail("a range was handed out while still in use");
        }

        if ((tag & 15) == 0)
        {
            Thread.Yield();
        }

        if (Run<T, StressCheck<T>>(lease, (tag + 1, 1, marks, false)) != 0)
        {
            run.Fail("tag read-back is wrong");
        }
    }

    private static int Run<T, TProcessor>(ConcurrentArenaLease<T> lease, StressState state)
        where T : unmanaged, INumber<T>
        where TProcessor : struct, INativeSpanProcessor<T, StressState, int> =>
        lease.Read(view => TProcessor.Invoke(view.AsSpan(), in state));

    // Each child thread becomes a lane owner for a few batches, then exits.
    private static long Spawn<T>(NativeConcurrentArena arena, StressRun run, ReaderWriterLockSlim gate, ConcurrentDictionary<nint, byte> marks, int id)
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
                long limit = 1 + rng.Next(40);
                children[k] = new Thread(() => counts[slot] = Churn<T>(arena, run, gate, marks, (id * 1000) + slot, limit));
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

    private static long Maintain(NativeConcurrentArena arena, StressRun run, ReaderWriterLockSlim gate, ConcurrentDictionary<nint, byte> marks)
    {
        long releases = 0;
        while (!run.Stopped)
        {
            Thread.Sleep(1);
            if (arena.GetStatistics().RequestedBytes < ReleaseAtBytes)
            {
                continue;
            }

            gate.EnterWriteLock();
            try
            {
                marks.Clear();
                if (releases++ % 2 == 0)
                {
                    arena.ReleaseLeasesToGarbageCollector();
                }
                else
                {
                    arena.ReleaseLeasesToNativeMemory();
                }
            }
            finally
            {
                gate.ExitWriteLock();
            }
        }

        return releases;
    }
}
