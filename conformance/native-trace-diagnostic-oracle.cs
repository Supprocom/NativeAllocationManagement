using System.Diagnostics;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Conformance;

// Declared operations determine extents, charges and ordering. Only immutable
// public identities are observed. Clock bounds are sampled outside production.
internal static class NativeTraceDiagnosticOracle
{
    internal static void RunDirect(int traceCapacity)
    {
        NativeMemoryBudget budget = new(16, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        long workspaceOwner;
        using (NativeWorkspace<int> workspace = new(budget, 2))
        {
            workspaceOwner = workspace.Id;
            workspace.Initialize(1, static writer => writer.Fill(42));
            bool refused = false;
            try
            {
                using NativeWorkspace<int> denied = new(budget, 5);
            }
            catch (NativeMemoryBudgetExceededException)
            {
                refused = true;
            }
            if (!refused || workspace.Read(static view => view[0]) != 42)
            {
                throw new InvalidOperationException("Declared refusal differs.");
            }
        }

        long? refusedOwner = RefusedOwner(budget, workspaceOwner);
        Expected[] expected =
        [
            Event(1, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Admitted, 8, 0, 8),
            Event(2, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Allocated, 8, 8, 0, ordinal: 1),
            Event(3, before, budget.Id, refusedOwner, NativeMemoryTraceKind.Rejected, 20, 8, 0),
            Event(4, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Released, 8, 0, 0, ordinal: 1)
        ];
        VerifyHistory(budget, expected, Stopwatch.GetTimestamp());
    }

    // The refused owner was never constructed, so its identity is taken from
    // the retained rejection: positive and not the live owner's.
    internal static long? RefusedOwner(NativeMemoryBudget budget, long liveOwner)
    {
        NativeMemoryTraceEvent[] retained = new NativeMemoryTraceEvent[budget.CaptureStatistics().TraceCount];
        int count = budget.CopyTraceTo(retained);
        for (int index = 0; index < count; index++)
        {
            if (retained[index].Kind != NativeMemoryTraceKind.Rejected) continue;
            Check(retained[index].OwnerId is > 0 && retained[index].OwnerId != liveOwner, "refused owner identity");
            return retained[index].OwnerId;
        }
        return null;
    }

    internal static Expected Event(long sequence, long lowerClockBound, long budget, long? owner,
        NativeMemoryTraceKind kind, nuint bytes, long committed, long reserved,
        nuint previous = 0, long? ordinal = null, long? correlation = null, long? generation = null) => new()
        {
            Sequence = sequence,
            TimestampTicks = lowerClockBound,
            BudgetId = budget,
            OwnerId = owner,
            Kind = kind,
            RequestedBytes = bytes,
            PreviousBytes = previous,
            CommittedBytes = committed,
            ReservedBytes = reserved,
            AllocationOrdinal = ordinal,
            CorrelationId = correlation,
            Generation = generation
        };

    internal static void Verify(NativeMemoryTraceEvent actual, Expected expected, long upperClockBound)
    {
        Check(actual.Sequence == expected.Sequence, nameof(actual.Sequence));
        Check(actual.TimestampTicks >= expected.TimestampTicks && actual.TimestampTicks <= upperClockBound, nameof(actual.TimestampTicks));
        Check(actual.BudgetId == expected.BudgetId, nameof(actual.BudgetId));
        Check(actual.OwnerId == expected.OwnerId, nameof(actual.OwnerId));
        Check(actual.Kind == expected.Kind, nameof(actual.Kind));
        Check(actual.RequestedBytes == expected.RequestedBytes, nameof(actual.RequestedBytes));
        Check(actual.PreviousBytes == expected.PreviousBytes, nameof(actual.PreviousBytes));
        Check(actual.CommittedBytes == expected.CommittedBytes, nameof(actual.CommittedBytes));
        Check(actual.ReservedBytes == expected.ReservedBytes, nameof(actual.ReservedBytes));
        Check(actual.AllocationOrdinal == expected.AllocationOrdinal, nameof(actual.AllocationOrdinal));
        Check(actual.CorrelationId == expected.CorrelationId, nameof(actual.CorrelationId));
        Check(actual.Generation == expected.Generation, nameof(actual.Generation));
    }

    internal static void VerifyHistory(NativeMemoryBudget budget, Expected[] expected, long upperClockBound)
    {
        NativeMemoryBudgetStatistics snapshot = budget.CaptureStatistics();
        int count = Math.Min(snapshot.TraceCapacity, expected.Length);
        Check(snapshot.CommittedBytes == 0 && snapshot.ReservedBytes == 0, "terminal charges");
        Check(snapshot.TraceCount == count, "retained count");
        Check(snapshot.DroppedTraceEventCount == (snapshot.TraceCapacity == 0 ? 0 : expected.Length - count), "dropped count");
        NativeMemoryTraceEvent[] actual = new NativeMemoryTraceEvent[count];
        Check(budget.CopyTraceTo(actual) == count, "complete copy count");
        long prior = long.MinValue;
        for (int index = 0; index < count; index++)
        {
            Verify(actual[index], expected[expected.Length - count + index], upperClockBound);
            Check(actual[index].TimestampTicks >= prior, "monotonic clock ordering");
            prior = actual[index].TimestampTicks;
        }
        NativeMemoryTraceEvent[] repeated = new NativeMemoryTraceEvent[count];
        Check(budget.CopyTraceTo(repeated) == count && actual.AsSpan().SequenceEqual(repeated), "non-consuming copy");
        Span<NativeMemoryTraceEvent> newest = stackalloc NativeMemoryTraceEvent[1];
        Check(budget.CopyTraceTo(newest) == Math.Min(1, count), "short newest suffix count");
        if (count != 0) Check(newest[0] == actual[^1], "short newest suffix value");
        Check(budget.CopyTraceTo(Span<NativeMemoryTraceEvent>.Empty) == 0, "empty copy count");
        Check(snapshot == budget.CaptureStatistics(), "copy cannot mutate domain counters");
    }

    private static void Check(bool condition, string field)
    {
        if (!condition) throw new InvalidOperationException("Independent trace contract differs: " + field);
    }

    // TimestampTicks stores an independent LOWER clock bound, not a copied
    // producer value. Verify also requires the independent upper bound.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    internal readonly record struct Expected
    {
        public long Sequence { get; init; }
        public long TimestampTicks { get; init; }
        public long BudgetId { get; init; }
        public long? OwnerId { get; init; }
        public NativeMemoryTraceKind Kind { get; init; }
        public nuint RequestedBytes { get; init; }
        public nuint PreviousBytes { get; init; }
        public long CommittedBytes { get; init; }
        public long ReservedBytes { get; init; }
        public long? AllocationOrdinal { get; init; }
        public long? CorrelationId { get; init; }
        public long? Generation { get; init; }
    }
}
