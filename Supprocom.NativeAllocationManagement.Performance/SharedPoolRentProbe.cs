using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

// --shared-pool-rent [iterations]: NativePool<int>.Shared.Rent and Dispose in a loop, ns per pair.
internal static class SharedPoolRentProbe
{
    // UGG override: UGG7001
    // Why: A fixed element count for this probe workload; changing it would make results incomparable with earlier runs.
    private const int Length = 16;

    // UGG override: UGG7001
    // Why: The default measured iteration count when no command-line argument overrides it.
    private const int DefaultIterations = 50_000_000;

    // UGG override: UGG7001
    // Why: One tenth of the measured iterations warms up the loop before timing starts.
    private const int WarmupDivisor = 10;

    // UGG override: UGG7001
    // Why: Unit conversion from milliseconds to nanoseconds.
    private const double NanosecondsPerMillisecond = 1_000_000d;

    internal static int RunCommand(string[] args)
    {
        int iterations = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : DefaultIterations;
        _ = Run(iterations / WarmupDivisor);
        double nanoseconds = Run(iterations);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"sharedPoolRentNs={nanoseconds:F3}"));
        return 0;
    }

    private static double Run(int iterations)
    {
        long sink = 0;
        Stopwatch clock = Stopwatch.StartNew();
        for (int index = 0; index < iterations; index++)
        {
            using Pooled<int> lease = NativePool<int>.Shared.Rent(Length, 1);
            sink += lease.Length;
        }

        clock.Stop();
        GC.KeepAlive(sink);
        return clock.Elapsed.TotalMilliseconds * NanosecondsPerMillisecond / iterations;
    }
}
