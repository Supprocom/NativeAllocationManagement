global using StressState = (long Base, long Step, System.Collections.Concurrent.ConcurrentDictionary<nint, byte>? Marks, bool Release);
#pragma warning disable RCS1242 // The processor contract passes the state by in; a tuple is not a readonly struct.
#pragma warning disable CA1031 // A stress harness must report every worker failure, whatever its type.
#pragma warning disable CS0649 // The static origin byte is only an address reference.
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Supprocom.NativeAllocationManagement.Performance;

/// <summary>Runs one stress scenario on dedicated threads and prints one summary line; any failure makes the exit code nonzero.</summary>
internal sealed class StressRun
{
    private static byte _origin;
    private int _failures;
    private bool _stop;

    internal bool Stopped => Volatile.Read(ref _stop);

    internal void Fail(string message)
    {
        if (Interlocked.Increment(ref _failures) <= 20)
        {
            Console.Error.WriteLine(message);
        }
    }

    // Unique per live block: the offset of the first element from a static byte.
    internal static nint Address<T>(Span<T> values) =>
        Unsafe.ByteOffset(ref _origin, ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)));

    /// <summary>Runs <paramref name="threads"/> + <paramref name="extra"/> workers for <paramref name="seconds"/>, then <paramref name="finish"/> once they have all ended.</summary>
    internal static int Run(string mode, string scenario, int threads, int extra, int seconds, Func<StressRun, int, long> worker, Action<StressRun> finish)
    {
        StressRun run = new();
        long ops = 0;
        Thread[] all = new Thread[threads + extra];
        for (int i = 0; i < all.Length; i++)
        {
            int index = i;
            all[i] = new Thread(() =>
            {
                try
                {
                    Interlocked.Add(ref ops, worker(run, index));
                }
                catch (Exception e)
                {
                    run.Fail($"{mode}/{scenario} worker {index}: {e}");
                }
            })
            { IsBackground = true };
            all[i].Start();
        }

        Stopwatch clock = Stopwatch.StartNew();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        Volatile.Write(ref run._stop, true);
        TimeSpan end = clock.Elapsed + TimeSpan.FromSeconds(30);
        bool hung = false;
        foreach (Thread t in all)
        {
            if (!t.Join(TimeSpan.FromTicks(Math.Max(0, (end - clock.Elapsed).Ticks))))
            {
                hung = true;
                run.Fail($"{mode}/{scenario}: a worker did not end within 30 s of the stop");
            }
        }

        if (!hung)
        {
            try
            {
                finish(run);
            }
            catch (Exception e)
            {
                run.Fail($"{mode}/{scenario} final check: {e}");
            }
        }

        Console.WriteLine(FormattableString.Invariant($"{mode} scenario={scenario} threads={threads} seconds={seconds} ops/s={ops / (double)seconds:F0} failures={run._failures}"));
        return run._failures == 0 ? 0 : 1;
    }
}

/// <summary>Writes element i = Base + Step * i; with Marks, fails (returns 1) when the block is already marked in use.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct StressFill<T> : INativeSpanProcessor<T, StressState, int>
    where T : INumber<T>
{
    public static int Invoke(scoped Span<T> values, scoped in StressState state)
    {
        int twice = state.Marks is not null && !state.Marks.TryAdd(StressRun.Address(values), 0) ? 1 : 0;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = T.CreateTruncating(state.Base + (state.Step * i));
        }

        return twice;
    }
}

/// <summary>Counts elements that differ from Base + Step * i; Release clears the block's in-use mark.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct StressCheck<T> : INativeSpanProcessor<T, StressState, int>
    where T : INumber<T>
{
    public static int Invoke(scoped Span<T> values, scoped in StressState state)
    {
        int bad = 0;
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i] != T.CreateTruncating(state.Base + (state.Step * i)))
            {
                bad++;
            }
        }

        if (bad != 0)
        {
            Report(values, state);
        }

        if (state.Release && state.Marks is not null)
        {
            state.Marks.TryRemove(StressRun.Address(values), out _);
        }

        return bad;
    }

    // A failed check prints its pattern: the block's address and length, then each run of wrong elements with the
    // expected and found values at its ends, so a foreign writer (another lease's base and step) can be told apart.
    private static void Report(scoped Span<T> values, scoped in StressState state)
    {
        StringBuilder line = new();
        line.Append(CultureInfo.InvariantCulture, $"mismatch {typeof(T).Name} address={StressRun.Address(values)} length={values.Length} base={state.Base} step={state.Step}:");
        int i = 0;
        int runs = 0;
        while (i < values.Length && runs < 16)
        {
            if (values[i] == T.CreateTruncating(state.Base + (state.Step * i)))
            {
                i++;
                continue;
            }

            int end = i;
            while (end + 1 < values.Length && values[end + 1] != T.CreateTruncating(state.Base + (state.Step * (end + 1))))
            {
                end++;
            }

            line.Append(CultureInfo.InvariantCulture, $" [{i}..{end}] want {T.CreateTruncating(state.Base + (state.Step * i))}..{T.CreateTruncating(state.Base + (state.Step * end))} found {values[i]}..{values[end]}");
            i = end + 1;
            runs++;
        }

        Console.Error.WriteLine(line.ToString());
    }
}
