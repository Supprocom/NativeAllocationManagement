using System.Diagnostics;
using System.Globalization;

namespace Supprocom.NativeAllocationManagement.Performance;

// --shared-pool-rent [iterations]: NativePool<int>.Shared.Rent and Dispose in a loop, ns per pair.
internal static class SharedPoolRentProbe
{
    private const int Length = 16;

    internal static int RunCommand(string[] args)
    {
        int iterations = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 50_000_000;
        _ = Run(iterations / 10);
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
        return clock.Elapsed.TotalMilliseconds * 1_000_000d / iterations;
    }
}
