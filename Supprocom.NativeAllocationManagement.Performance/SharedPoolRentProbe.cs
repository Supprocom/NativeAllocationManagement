using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

// --shared-pool-rent [iterations]: NativePool<int>.Shared.Rent and Dispose in a loop, ns per pair.
internal static class SharedPoolRentProbe
{
    private const int Length = 16;

    // UGG override: UGG7001
    // Why: The default measured iteration count when no command-line argument overrides it.
    private const int DefaultIterations = 50_000_000;

    // UGG override: UGG7001
    // Why: One tenth of the measured iterations warms up the loop before timing starts.
    private const int WarmupDivisor = 10;

    private const double NanosecondsPerMillisecond = 1_000_000d;

    internal static int RunCommand(string[] args)
    {
        // UGG override: UGG7001
        // Why: Argument 0 is the command name; an optional second argument overrides DefaultIterations.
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
