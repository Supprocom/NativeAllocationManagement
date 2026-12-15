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
            if (budget.TryReserve<int>(5, out NativeMemoryReservation<int>? denied, out _))
            {
                denied.Value.Dispose();
                throw new InvalidOperationException("Declared refusal differs.");
            }
            if (workspace.Read(static view => view[0]) != 42)
            {
                throw new InvalidOperationException("Declared refusal differs.");
            }
        }

        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<byte> field = shape.Add<byte>(8);
        NativeLayout layout = shape.Build();
        if (!layout.TryReserve(budget, out NativeLayoutReservation? permission, out _))
            throw new InvalidOperationException("Declared layout reservation was refused.");
        long layoutOwner = permission.Value.Id;
        NativeLayoutOwner? source = NativeLayoutReservation.Activate(ref permission, field, static (writer, target) => writer.Region(target).Fill(42));
        try
        {
            NativeLayoutOwner moved = NativeLayoutOwner.Move(ref source);
            try
            {
                if (moved.Read(field, static (view, target) => view.Region(target)[0]) != 42)
                    throw new InvalidOperationException("Move changed initialized output.");
            }
            finally { moved.Dispose(); }
        }
        finally { source?.Dispose(); permission?.Dispose(); }
        Expected[] expected =
        [
            Event(1, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Admitted, 8, 0, 8),
            Event(2, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Allocated, 8, 8, 0, ordinal: 1),
            Event(3, before, budget.Id, null, NativeMemoryTraceKind.Rejected, 20, 8, 0),
            Event(4, before, budget.Id, workspaceOwner, NativeMemoryTraceKind.Released, 8, 0, 0, ordinal: 1),
            Event(5, before, budget.Id, layoutOwner, NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, correlation: layoutOwner),
            Event(6, before, budget.Id, layoutOwner, NativeMemoryTraceKind.Allocated, 8, 8, 0, ordinal: 1),
            Event(7, before, budget.Id, layoutOwner, NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, ordinal: 1, correlation: layoutOwner),
            Event(8, before, budget.Id, layoutOwner, NativeMemoryTraceKind.LayoutPrepared, 8, 8, 0, ordinal: 1, correlation: layout.Id),
            Event(9, before, budget.Id, layoutOwner, NativeMemoryTraceKind.LayoutInitialized, 8, 8, 0, ordinal: 1, correlation: layout.Id),
            Event(10, before, budget.Id, layoutOwner, NativeMemoryTraceKind.ReservationActivated, 8, 8, 0, ordinal: 1, correlation: layoutOwner),
            Event(11, before, budget.Id, layoutOwner, NativeMemoryTraceKind.Moved, 8, 8, 0, ordinal: 1, correlation: layoutOwner),
            Event(12, before, budget.Id, layoutOwner, NativeMemoryTraceKind.Released, 8, 0, 0, ordinal: 1),
            Event(13, before, budget.Id, layoutOwner, NativeMemoryTraceKind.UniqueReturned, 8, 0, 0, ordinal: 1, correlation: layoutOwner)
        ];
        VerifyHistory(budget, expected, Stopwatch.GetTimestamp());
    }

    internal static void RunReservation(int traceCapacity)
    {
        NativeMemoryBudget budget = new(8, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        if (!budget.TryReserve<int>(2, out NativeMemoryReservation<int>? permission, out _))
            throw new InvalidOperationException("Declared reservation was refused.");
        long owner = permission.Value.Id;
        try { permission.Value.PrepareBacking(); }
        finally { permission.Value.Dispose(); }
        Expected[] expected =
        [
            Event(1, before, budget.Id, owner, NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, correlation: owner),
            Event(2, before, budget.Id, owner, NativeMemoryTraceKind.Allocated, 8, 8, 0, ordinal: 1),
            Event(3, before, budget.Id, owner, NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, ordinal: 1, correlation: owner),
            Event(4, before, budget.Id, owner, NativeMemoryTraceKind.Released, 8, 0, 0, ordinal: 1),
            Event(5, before, budget.Id, owner, NativeMemoryTraceKind.ReservationCancelled, 8, 0, 0, ordinal: 1, correlation: owner)
        ];
        VerifyHistory(budget, expected, Stopwatch.GetTimestamp());
    }

    internal static void RunOwnerlessRefusal()
    {
        NativeMemoryBudget budget = new(0, traceCapacity: 1);
        long before = Stopwatch.GetTimestamp();
        if (budget.TryReserve<int>(1, out NativeMemoryReservation<int>? unexpected, out NativeMemoryAdmissionExhaustionReason reason))
        {
            unexpected.Value.Dispose();
            throw new InvalidOperationException("Zero-capacity domain admitted native bytes.");
        }
        if (reason != NativeMemoryAdmissionExhaustionReason.NativeByteCapacity)
            throw new InvalidOperationException("Expected byte refusal was misclassified.");
        VerifyHistory(budget, [Event(1, before, budget.Id, null, NativeMemoryTraceKind.Rejected, 4, 0, 0)], Stopwatch.GetTimestamp());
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
