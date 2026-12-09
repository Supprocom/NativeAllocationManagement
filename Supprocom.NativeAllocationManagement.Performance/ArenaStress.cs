#pragma warning disable CA5394 // Stress sizes and roles need no secure randomness.
using System.Collections.Concurrent;
using System.Numerics;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Stress modes for per-thread NativeArena instances: churn and short-lived worker threads.</summary>
internal static class ArenaStress
{
    private const long ReleaseAtBytes = 8L << 20;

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

        ConcurrentDictionary<nint, byte> marks = new();
        return StressRun.Run(
            "stress-arena",
            scenario,
            threads,
            extra: 0,
            seconds,
            (run, i) =>
                scenario is "threads" && i / 2 % 2 == 1
                    ? (i % 2 == 0 ? Spawn<int>(run, marks, i) : Spawn<byte>(run, marks, i))
                    : (i % 2 == 0 ? Churn<int>(run, marks, i, long.MaxValue) : Churn<byte>(run, marks, i, long.MaxValue)),
            _ => marks.Clear());
    }

    private static long Churn<T>(StressRun run, ConcurrentDictionary<nint, byte> marks, int id, long limit)
        where T : unmanaged, INumber<T>
    {
        using NativeArena arena = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Random rng = new();
        long n = 0;
        while (n < limit && !run.Stopped)
        {
            for (int batch = 0; batch < 32 && n < limit; batch++, n++)
            {
                ChurnOnce<T>(arena, run, rng, ((long)id << 40) + (n * 131), marks);
            }

            if (arena.GetStatistics().RequestedBytes >= ReleaseAtBytes)
            {
                arena.Reset();
            }
            else
            {
                arena.RecycleScoped();
            }
        }

        arena.Reset();
        NativeOwnerStatistics stats = arena.GetStatistics();
        if (stats.RequestedBytes != 0 || stats.BorrowedBytes != 0)
        {
            run.Fail($"arena: {stats.RequestedBytes} requested and {stats.BorrowedBytes} borrowed bytes after reset");
        }

        return n;
    }

    private static void ChurnOnce<T>(NativeArena arena, StressRun run, Random rng, long tag, ConcurrentDictionary<nint, byte> marks)
        where T : unmanaged, INumber<T>
    {
        int length = 1 << rng.Next(0, 12);
        length += rng.Next(length);
        T value = T.CreateTruncating(tag);
        scoped ArenaLease<T> lease = (tag & 1) == 0
            ? arena.Scratch<T>(length, writer => writer.Fill(value))
            : arena.ScratchScoped<T>(length, writer => writer.Fill(value));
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

        if (Run<T, StressCheck<T>>(lease, (tag + 1, 1, marks, true)) != 0)
        {
            run.Fail("tag read-back is wrong");
        }
    }

    private static int Run<T, TProcessor>(scoped ArenaLease<T> lease, StressState state)
        where T : unmanaged, INumber<T>
        where TProcessor : struct, INativeSpanProcessor<T, StressState, int> =>
        lease.Read(view => TProcessor.Invoke(view.AsSpan(), in state));

    private static long Spawn<T>(StressRun run, ConcurrentDictionary<nint, byte> marks, int id)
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
                children[k] = new Thread(() => counts[slot] = Churn<T>(run, marks, (id * 1000) + slot, limit));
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
