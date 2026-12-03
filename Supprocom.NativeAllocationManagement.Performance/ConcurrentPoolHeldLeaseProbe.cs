using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

// Rows for the D3 A/B on NativeConcurrentPool: rent and dispose, held Process, held Access,
// held AsSpan, and a pool-wide call refused while a lease is out on another thread.
internal static class ConcurrentPoolHeldLeaseProbe
{
    private const int Length = 16;
    private const int Iterations = 20_000_000;
    private const int RefusedIterations = 20_000;

    internal static int RunCommand()
    {
        using NativeConcurrentPool<int> pool = new();
        _ = RentDispose(pool, Iterations / 10);
        double rentDispose = RentDispose(pool, Iterations);
        double process;
        double access;
        double asSpan;
        using (ConcurrentPooled<int> held = pool.Rent(Length, 1))
        {
            _ = HeldProcess(held, Iterations / 10);
            process = HeldProcess(held, Iterations);
            access = HeldAccess(held, Iterations);
            asSpan = HeldAsSpan(held, Iterations);
        }

        double refused = RefusedRelease(pool);
        Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["rentDisposeNs"] = rentDispose,
            ["heldProcessNs"] = process,
            ["heldAccessNs"] = access,
            ["heldAsSpanNs"] = asSpan,
            ["refusedReleaseLeasesNs"] = refused,
        }));
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double RentDispose(NativeConcurrentPool<int> pool, int iterations)
    {
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < iterations; index++)
        {
            using ConcurrentPooled<int> lease = pool.Rent(Length, 1);
        }

        return NanosecondsPerOperation(start, iterations);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double HeldProcess(scoped in ConcurrentPooled<int> lease, int iterations)
    {
        long sum = 0;
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < iterations; index++)
        {
            sum += lease.Process(Length, 0, static (view, _) => view[0]);
        }

        return Finish(start, iterations, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double HeldAccess(scoped in ConcurrentPooled<int> lease, int iterations)
    {
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < iterations; index++)
        {
            lease.Access(static view => view[0] = 2);
        }

        return NanosecondsPerOperation(start, iterations);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double HeldAsSpan(scoped in ConcurrentPooled<int> lease, int iterations)
    {
        long sum = 0;
        long start = Stopwatch.GetTimestamp();
        for (int index = 0; index < iterations; index++)
        {
            Span<int> span = lease.AsSpan();
            span[0] = index;
            sum += span[Length - 1];
        }

        return Finish(start, iterations, sum);
    }

    // A lease held by another thread refuses every call; each refusal folds every cache.
    private static double RefusedRelease(NativeConcurrentPool<int> pool)
    {
        using ManualResetEventSlim rented = new(false);
        using ManualResetEventSlim exit = new(false);
        Thread holder = new(() =>
        {
            using ConcurrentPooled<int> lease = pool.Rent(Length, 1);
            rented.Set();
            exit.Wait();
        });
        holder.Start();
        rented.Wait();
        long start = Stopwatch.GetTimestamp();
        int refusals = 0;
        for (int index = 0; index < RefusedIterations; index++)
        {
            try
            {
                pool.ReleaseLeasesToNativeMemory();
            }
            catch (NativeAllocationInUseException)
            {
                refusals++;
            }
        }

        double nanoseconds = NanosecondsPerOperation(start, RefusedIterations);
        exit.Set();
        holder.Join();
        return refusals == RefusedIterations ? nanoseconds : double.NaN;
    }

    private static double Finish(long start, int iterations, long sum)
    {
        double nanoseconds = NanosecondsPerOperation(start, iterations);
        GC.KeepAlive(sum.ToString(CultureInfo.InvariantCulture));
        return nanoseconds;
    }

    private static double NanosecondsPerOperation(long start, int iterations) =>
        Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
}
