using System.Diagnostics;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Conformance;

// Full ordered histories from declared operations, not copied event values.
internal static class NativeEventDiagnosticOracle
{
    internal static NativeMemoryTraceKind[] RunOrdinary(int traceCapacity)
    {
        NativeMemoryBudget budget = new(16, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        long owner;
        using (NativeWorkspace<int> workspace = new(budget, 2))
        {
            owner = workspace.Id;
            workspace.Initialize(1, static writer => writer.Fill(42));
            if (budget.TryReserve<int>(5, out NativeMemoryReservation<int>? denied, out _))
            {
                denied.Value.Dispose();
                throw new InvalidOperationException("Declared refusal differs.");
            }
        }
        return Verify(budget, before,
        [
            Item(NativeMemoryTraceKind.Admitted, 8, 0, 8, owner),
            Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.Rejected, 20, 8, 0, null),
            Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1)
        ]);
    }

    internal static NativeMemoryTraceKind[] RunPermission(int traceCapacity)
    {
        NativeLayoutBuilder shape = new(1);
        NativeLayoutField<byte> field = shape.Add<byte>(8);
        NativeLayout layout = shape.Build();
        NativeMemoryBudget budget = new(8, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        if (!layout.TryReserve(budget, out NativeLayoutReservation? source, out _))
            throw new InvalidOperationException("Declared permission was refused.");
        long owner = source.Value.Id;
        NativeLayoutReservation? moved = NativeLayoutReservation.Move(ref source);
        try
        {
            moved.Value.PrepareBacking();
            NativeLayoutOwner unique = NativeLayoutReservation.Activate(ref moved, field, static (writer, target) => writer.Region(target).Fill(42));
            try
            {
                if (unique.Read(field, static (view, target) => view.Region(target)[0] + view.Region(target)[7]) != 84)
                    throw new InvalidOperationException("Declared output differs.");
            }
            finally { unique.Dispose(); }
        }
        finally { moved?.Dispose(); source?.Dispose(); }
        return Verify(budget, before,
        [
            Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            Item(NativeMemoryTraceKind.ReservationMoved, 8, 0, 8, owner, correlation: owner),
            Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.LayoutPrepared, 8, 8, 0, owner, ordinal: 1, correlation: layout.Id),
            Item(NativeMemoryTraceKind.LayoutInitialized, 8, 8, 0, owner, ordinal: 1, correlation: layout.Id),
            Item(NativeMemoryTraceKind.ReservationActivated, 8, 8, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.UniqueReturned, 8, 0, 0, owner, ordinal: 1, correlation: owner)
        ]);
    }

    internal static NativeMemoryTraceKind[] RunCancelled(int traceCapacity, bool prepared)
    {
        NativeMemoryBudget budget = new(8, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        if (!budget.TryReserve<int>(2, out NativeMemoryReservation<int>? permission, out _))
            throw new InvalidOperationException("Declared permission was refused.");
        long owner = permission.Value.Id;
        try { if (prepared) permission.Value.PrepareBacking(); }
        finally { permission.Value.Dispose(); }
        return Verify(budget, before, prepared ?
        [
            Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.ReservationCancelled, 8, 0, 0, owner, ordinal: 1, correlation: owner)
        ] :
        [
            Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            Item(NativeMemoryTraceKind.ReservationCancelled, 8, 0, 0, owner, correlation: owner)
        ]);
    }

    internal static NativeMemoryTraceKind[] RunLayout(int traceCapacity)
    {
        NativeLayoutBuilder shape = new(2);
        NativeLayoutField<byte> first = shape.Add<byte>(3);
        NativeLayoutField<byte> second = shape.Add<byte>(2);
        NativeLayout layout = shape.Build();
        NativeMemoryBudget budget = new(8, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        if (!layout.TryReserve(budget, out NativeLayoutReservation? permission, out _))
            throw new InvalidOperationException("Declared layout was refused.");
        long owner = permission.Value.Id;
        NativeLayoutOwner? unique = NativeLayoutReservation.Activate(ref permission, (first, second), static (writer, fields) =>
        { writer.Region(fields.first).Fill(17); writer.Region(fields.second).Fill(19); });
        try
        {
            NativeLayoutOwner moved = NativeLayoutOwner.Move(ref unique);
            try
            {
                if (moved.Read((first, second), static (view, fields) => view.Region(fields.first)[0] + view.Region(fields.second)[1]) != 36)
                    throw new InvalidOperationException("Declared layout output differs.");
            }
            finally { moved.Dispose(); }
        }
        finally { unique?.Dispose(); permission?.Dispose(); }
        return Verify(budget, before,
        [
            Item(NativeMemoryTraceKind.ReservationAdmitted, 5, 0, 5, owner, correlation: owner),
            Item(NativeMemoryTraceKind.Allocated, 5, 5, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.ReservationBackingPrepared, 5, 5, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.LayoutPrepared, 5, 5, 0, owner, ordinal: 1, correlation: layout.Id),
            Item(NativeMemoryTraceKind.LayoutInitialized, 5, 5, 0, owner, ordinal: 1, correlation: layout.Id),
            Item(NativeMemoryTraceKind.ReservationActivated, 5, 5, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.Moved, 5, 5, 0, owner, ordinal: 1, correlation: owner),
            Item(NativeMemoryTraceKind.Released, 5, 0, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.UniqueReturned, 5, 0, 0, owner, ordinal: 1, correlation: owner)
        ]);
    }

    internal static NativeMemoryTraceKind[] RunPreparedPages(int traceCapacity)
    {
        NativeMemoryBudget budget = new(128, traceCapacity);
        long before = Stopwatch.GetTimestamp();
        NativePreparedPool<int> pool = new(new NativePoolPreparation(2, 4, 2), budget);
        long owner = pool.Id;
        try
        {
            using (PreparedPooled<int> value = pool.Rent(4, static writer => writer.Fill(42)))
            {
                if (value.Read(static view => view[3]) != 42 || pool.TrimRetainedMemory() != 0)
                    throw new InvalidOperationException("A live page was altered or freed.");
            }
            if (pool.TrimRetainedMemory() != 32) throw new InvalidOperationException("Idle page extent differs.");
        }
        finally { pool.Dispose(); }
        return Verify(budget, before,
        [
            Item(NativeMemoryTraceKind.Admitted, 32, 0, 32, owner),
            Item(NativeMemoryTraceKind.PageAcquired, 32, 32, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.Prepared, 32, 32, 0, owner),
            Item(NativeMemoryTraceKind.Trimmed, 32, 0, 0, owner, ordinal: 1)
        ]);
    }

    internal static NativeTraceDiagnosticOracle.Expected Item(NativeMemoryTraceKind kind, nuint bytes, long committed, long reserved,
        long? owner, long? ordinal = null, long? correlation = null, nuint previous = 0, long? generation = null) =>
        new()
        {
            Kind = kind,
            RequestedBytes = bytes,
            PreviousBytes = previous,
            CommittedBytes = committed,
            ReservedBytes = reserved,
            OwnerId = owner,
            AllocationOrdinal = ordinal,
            CorrelationId = correlation,
            Generation = generation
        };

    internal static NativeMemoryTraceKind[] Verify(NativeMemoryBudget budget, long before, NativeTraceDiagnosticOracle.Expected[] expected)
    {
        long after = Stopwatch.GetTimestamp();
        for (int index = 0; index < expected.Length; index++)
            expected[index] = expected[index] with { Sequence = index + 1, TimestampTicks = before, BudgetId = budget.Id };
        NativeTraceDiagnosticOracle.VerifyHistory(budget, expected, after);
        NativeMemoryTraceEvent[] actual = new NativeMemoryTraceEvent[budget.CaptureStatistics().TraceCount];
        if (budget.CopyTraceTo(actual) != actual.Length) throw new InvalidOperationException("Trace copy count differs.");
        NativeMemoryTraceKind[] kinds = new NativeMemoryTraceKind[actual.Length];
        for (int index = 0; index < actual.Length; index++) kinds[index] = actual[index].Kind;
        if (budget.CaptureStatistics().CommittedBytes != 0 || budget.CaptureStatistics().ReservedBytes != 0)
            throw new InvalidOperationException("Event scenario left physical or pending storage charged.");
        return kinds;
    }
}
