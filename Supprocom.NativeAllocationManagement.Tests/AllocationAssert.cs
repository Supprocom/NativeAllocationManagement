using System.Diagnostics.Tracing;
using System.Reflection.Emit;
using System.Text;

namespace Supprocom.NativeAllocationManagement.Tests;

/// <summary>
/// Proves a loop allocates nothing on the calling thread. The test drives the rounds itself, so the loop can use ref
/// structs: <c>using AllocationAssert.Probe probe = AllocationAssert.Start(); do { probe.BeginRound(); loop; } while
/// (probe.EndRound());</c>, with [AggressiveOptimization] on the test method so no JIT work can start inside a round.
/// The first round is an unmeasured warm-up. Every later round must read zero bytes. A non-zero round is excused only
/// when the runtime logged JIT/loader/tiering events on this same OS thread during it; a later clean round is then
/// required, so a NAM path that allocates is never excused.
/// </summary>
internal static class AllocationAssert
{
    private const int ExcusedRoundLimit = 4;
    private const string SentinelPrefix = "NamAllocationAssertSentinel_";

    public static Probe Start(int cleanRounds = 3) => new(cleanRounds);

    internal sealed class Probe : IDisposable
    {
        private readonly JitEvents _jit = new();
        private readonly int _cleanRounds;
        private readonly StringBuilder _log = new();
        private long _before;
        private int _clean;
        private int _excused;

        internal Probe(int cleanRounds) => _cleanRounds = cleanRounds;

        /// <summary>How many times the loop has run, the warm-up round included.</summary>
        public int Rounds { get; private set; }

        public void BeginRound() => _before = GC.GetAllocatedBytesForCurrentThread();

        /// <summary>Applies the rule, fails the test on a real allocation, and returns true while another round is needed.</summary>
        public bool EndRound()
        {
            long delta = GC.GetAllocatedBytesForCurrentThread() - _before;
            Rounds++;
            _jit.Barrier();
            string methods = string.Join(", ", _jit.TakeRound());
            if (Rounds == 1)
            {
                return true;
            }

            _ = _log.Append("round ").Append(Rounds).Append(": ").Append(delta).Append(" bytes; JIT on this thread: ")
                .Append(methods.Length == 0 ? "none" : methods).Append("; ");
            if (delta == 0)
            {
                _clean++;
            }
            else if (methods.Length == 0 || ++_excused > ExcusedRoundLimit)
            {
                Assert.Fail("Managed allocation with no runtime JIT work to explain it: " + _log);
            }

            return _clean < _cleanRounds;
        }

        public void Dispose() => _jit.Dispose();
    }

    // Events reach OnEventWritten on a runtime thread, later than they happen. Each round ends with a barrier: a
    // uniquely named dynamic method is JIT-compiled on this thread, and its event arrives after every earlier event
    // of this thread. The first barrier also learns this thread's OS id from that event's OSThreadId. If no event
    // ever arrives the listener is broken: nothing is excused and any non-zero round fails.
    private sealed class JitEvents : EventListener
    {
        private readonly object _gate = new();
        private readonly List<string> _methods = [];
        private string _sentinel = "";
        private bool _sentinelSeen;
        private long _threadId = -1;
        private bool _broken;

        public JitEvents()
        {
            Barrier();
            Barrier();
        }

        public void Barrier()
        {
            if (_broken)
            {
                return;
            }

            string name = SentinelPrefix + Guid.NewGuid().ToString("N");
            lock (_gate)
            {
                _sentinel = name;
                _sentinelSeen = false;
            }

            DynamicMethod method = new(name, typeof(void), Type.EmptyTypes, typeof(AllocationAssert).Module, true);
            method.GetILGenerator().Emit(OpCodes.Ret);
            ((Action)method.CreateDelegate(typeof(Action)))();
            lock (_gate)
            {
                if (!_sentinelSeen && (!Monitor.Wait(_gate, TimeSpan.FromSeconds(3)) || !_sentinelSeen))
                {
                    _broken = true;
                }
            }
        }

        public string[] TakeRound()
        {
            lock (_gate)
            {
                string[] taken = [.. _methods];
                _methods.Clear();
                return taken;
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (string.Equals(eventSource.Name, "Microsoft-Windows-DotNETRuntime", StringComparison.Ordinal))
            {
                // Loader 0x8, Jit 0x10, TieredCompilation 0x10000000000.
                EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)0x10000000018);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            string? method = null;
            if (eventData.PayloadNames is { } names && eventData.Payload is { } payload)
            {
                int at = names.IndexOf("MethodName");
                method = at >= 0 ? payload[at] as string : null;
            }

            lock (_gate)
            {
                if (method is not null && string.Equals(method, _sentinel, StringComparison.Ordinal))
                {
                    _threadId = _threadId < 0 ? eventData.OSThreadId : _threadId;
                    _sentinelSeen = true;
                    Monitor.PulseAll(_gate);
                }
                else if (eventData.OSThreadId == _threadId
                    && (method is null || !method.StartsWith(SentinelPrefix, StringComparison.Ordinal)))
                {
                    _methods.Add(method ?? eventData.EventName ?? "runtime event");
                }
            }
        }
    }
}
