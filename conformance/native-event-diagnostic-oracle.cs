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
            bool refused = false;
            try
            {
                using NativeWorkspace<int> denied = new(budget, 5);
            }
            catch (NativeMemoryBudgetExceededException)
            {
                refused = true;
            }
            if (!refused) throw new InvalidOperationException("Declared refusal differs.");
        }
        long? refusedOwner = NativeTraceDiagnosticOracle.RefusedOwner(budget, owner);
        return Verify(budget, before,
        [
            Item(NativeMemoryTraceKind.Admitted, 8, 0, 8, owner),
            Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            Item(NativeMemoryTraceKind.Rejected, 20, 8, 0, refusedOwner),
            Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1)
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
