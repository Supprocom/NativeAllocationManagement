using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Supprocom.NativeAllocationManagement.Tests;

internal static class TestSuiteDeadlineWatchdog
{
    private const string ExceededMessage =
        "CRITICAL: Test suite exceeded the hard 30-minute limit and was terminated immediately.";

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    [ModuleInitializer]
    internal static void Start()
    {
        long started = Stopwatch.GetTimestamp();
        Thread watchdog = new(() => Enforce(started))
        {
            IsBackground = true,
            Name = nameof(TestSuiteDeadlineWatchdog)
        };
        watchdog.Start();
    }

    private static void Enforce(long started)
    {
        while (true)
        {
            TimeSpan remaining = Limit - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            Thread.Sleep(remaining);
        }

        Console.Error.WriteLine(ExceededMessage);
        Console.Error.Flush();
        Environment.FailFast(ExceededMessage);
    }
}
