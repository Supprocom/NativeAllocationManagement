using System;
using Supprocom.NativeAllocationManagement;

namespace Supprocom.NativeAllocationManagement.Tests;

// Public NAM calls only: the same source is compiled by isolated package consumers.
internal static partial class NativeGeneratedScenarios
{
    internal static void RunAdmission(int seed, int steps, Action<string> trace)
    {
        SeededRandom random = new(seed);
        NativeMemoryBudget budget = new(128);
        NativeLayout?[] layouts = new NativeLayout?[8];
        NativeLayoutField<byte>[] fields = new NativeLayoutField<byte>[8];
        NativeLayoutField<byte>[] secondFields = new NativeLayoutField<byte>[8];
        NativeLayoutReservation?[] permissions = new NativeLayoutReservation?[8];
        NativeLayoutOwner?[] owners = new NativeLayoutOwner?[8];
        int[] states = new int[8]; // Independent model: empty, pending, prepared, published.
        int[] lengths = new int[8];
        byte[] values = new byte[8];
        try
        {
            for (int step = 0; step < steps; step++)
            {
                int slot = random.Next(states.Length);
                int operation = random.Next(7);
                trace($"admission seed={seed} step={step} slot={slot} operation={operation} state={states[slot]}");
                if (operation == 0 && states[slot] == 0)
                {
                    int length = random.Next(1, 9);
                    int totalBytes = length * 4;
                    NativeLayoutBuilder shape = new(2);
                    NativeLayoutField<byte> first = shape.Add<byte>(totalBytes - 1);
                    NativeLayoutField<byte> second = shape.Add<byte>(1);
                    NativeLayout layout = shape.Build();
                    long admitted = 0;
                    for (int index = 0; index < states.Length; index++)
                        if (states[index] != 0) admitted += lengths[index] * 4L;
                    bool expected = admitted + length * 4L <= 128;
                    bool accepted = layout.TryReserve(budget, out permissions[slot], out NativeMemoryAdmissionExhaustionReason reason);
                    Require(expected == accepted, "admission result differs from independent byte sum");
                    Require(reason == (expected ? NativeMemoryAdmissionExhaustionReason.None : NativeMemoryAdmissionExhaustionReason.NativeByteCapacity), "admission reason differs");
                    if (accepted)
                    {
                        states[slot] = 1;
                        lengths[slot] = length;
                        values[slot] = (byte)random.Next(1, 100);
                        layouts[slot] = layout;
                        fields[slot] = first;
                        secondFields[slot] = second;
                    }
                    else Require(!permissions[slot].HasValue, "refusal published permission");
                }
                else if (operation == 1 && states[slot] == 1)
                {
                    permissions[slot]!.Value.PrepareBacking();
                    states[slot] = 2;
                }
                else if (operation == 2 && states[slot] is 1 or 2)
                {
                    NativeLayoutReservation stale = permissions[slot]!.Value;
                    permissions[slot] = NativeLayoutReservation.Move(ref permissions[slot]);
                    ExpectInvalid(stale.Dispose);
                }
                else if (operation == 2 && states[slot] == 3)
                {
                    NativeLayoutOwner stale = owners[slot]!.Value;
                    owners[slot] = NativeLayoutOwner.Move(ref owners[slot]);
                    ExpectInvalid(stale.Dispose);
                }
                else if (operation == 3 && states[slot] is 1 or 2)
                {
                    byte value = values[slot];
                    NativeLayoutField<byte> first = fields[slot];
                    NativeLayoutField<byte> second = secondFields[slot];
                    owners[slot] = NativeLayoutReservation.Activate(ref permissions[slot], (first, second, value), static (writer, s) =>
                    {
                        writer.Region(s.first).Fill(s.value);
                        writer.Region(s.second).Fill(s.value);
                    });
                    Require(!permissions[slot].HasValue, "activation did not clear permission");
                    states[slot] = 3;
                }
                else if (operation == 4 && states[slot] != 0)
                {
                    if (states[slot] == 3) { owners[slot]!.Value.Dispose(); owners[slot] = null; }
                    else { permissions[slot]!.Value.Dispose(); permissions[slot] = null; }
                    states[slot] = 0;
                }
                else if (operation == 5 && states[slot] is 1 or 2)
                {
                    NativeLayoutField<byte> first = fields[slot];
                    ExpectInvalid(() => NativeLayoutReservation.Activate(ref permissions[slot], first, static (writer, f) => writer.Region(f).Fill(1)));
                    Require(!permissions[slot].HasValue, "incomplete publication retained producer permission");
                    states[slot] = 0;
                }
                else if (operation == 6 && states[slot] == 3)
                {
                    NativeLayoutField<byte> first = fields[slot];
                    NativeLayoutField<byte> second = secondFields[slot];
                    int actual = owners[slot]!.Value.Read((first, second), static (view, s) =>
                    {
                        int sum = 0;
                        foreach (ref readonly byte b in view.Region(s.first)) sum += b;
                        foreach (ref readonly byte b in view.Region(s.second)) sum += b;
                        return sum;
                    });
                    Require(actual == lengths[slot] * 4 * values[slot], "initialized unique output differs");
                }
                long reserved = 0, committed = 0, prepared = 0, outstanding = 0;
                for (int index = 0; index < states.Length; index++)
                {
                    if (states[index] == 1) reserved += lengths[index] * 4L;
                    if (states[index] is 2 or 3) committed += lengths[index] * 4L;
                    if (states[index] == 2) prepared += lengths[index] * 4L;
                    if (states[index] is 1 or 2) outstanding++;
                }
                NativeMemoryBudgetStatistics actualBudget = budget.CaptureStatistics();
                NativeMemoryAdmissionStatistics admission = budget.CaptureAdmissionStatistics();
                Require(actualBudget.ReservedBytes == reserved && actualBudget.CommittedBytes == committed, "reservation/physical charge differs");
                Require(admission.PreparedUnpublishedBytes == prepared && admission.OutstandingReservationCount == outstanding, "producer gauge differs");
                Require(reserved + committed <= 128, "oracle exceeded native cap");
            }
        }
        finally
        {
            for (int index = 0; index < states.Length; index++)
            {
                owners[index]?.Dispose();
                permissions[index]?.Dispose();
            }
        }
        Require(budget.CaptureStatistics().CommittedBytes == 0 && budget.CaptureStatistics().ReservedBytes == 0, "admission teardown leaked native charge");
    }

    internal static void RunPreparedPool(int seed, int steps, Action<string> trace)
    {
        PoolOracle model = new(seed, steps, trace);
        NativeMemoryBudget budget = new(256);
        using NativePreparedPool<int> pool = new(new NativePoolPreparation(4, 4, 2), budget);
        while (model.Remaining > 0) ExercisePool(pool, budget, model, 0);
        Require(pool.CapturePreparedSnapshot().OccupiedSlotCount == 0, "prepared pool retained occupied slots");
        Require(pool.TrimRetainedMemory() == 64, "idle prepared page release differs");
        Require(budget.CaptureStatistics().CommittedBytes == 0, "trimmed pool retained native charge");
        Require(!pool.TryRent(1, static writer => writer.Write(1), out _, out _), "trim implicitly refilled prepared pool");
    }

    private static void ExercisePool(NativePreparedPool<int> pool, NativeMemoryBudget budget, PoolOracle model, int occupied)
    {
        if (model.Remaining-- <= 0) return;
        int request = model.Random.Next(1, 7);
        model.Trace($"pool step={model.Step++} occupied={occupied} request={request}");
        bool expected = request <= 4 && occupied < 4;
        if (!pool.TryRent(request, static writer => writer.Fill(19), out PreparedPooled<int> lease, out NativePoolExhaustionReason reason))
        {
            Require(!expected, "prepared slot acquisition differs");
            if (request > 4) { model.RejectedShape++; Require(reason == NativePoolExhaustionReason.ShapeExceeded, "shape refusal differs"); }
            else { model.RejectedFull++; Require(reason == NativePoolExhaustionReason.NoAvailableSlot, "slot refusal differs"); }
            CheckPool(pool, budget, model, occupied);
            return;
        }
        PreparedPooled<int> acquisitionAlias = lease;
        try
        {
            Require(expected, "prepared slot acquisition differs");
            model.Successful++;
            model.PeakOccupied = Math.Max(model.PeakOccupied, occupied + 1);
            CheckPool(pool, budget, model, occupied + 1);
            ExercisePool(pool, budget, model, occupied + 1);

            // Derive movement from the existing program state without changing
            // the acquisition RNG stream. The model owns the same slot throughout.
            int moves = (model.Step + occupied) % 4;
            model.Trace($"pool-move step={model.Step} occupied={occupied + 1} request={request} moves={moves}");
            for (int movement = 0; movement < moves; movement++)
            {
                PreparedPooled<int> previous = lease;
                PreparedPooled<int> destination = PreparedPooled<int>.Move(ref lease);
                Require(lease.Length == 0 && lease.Capacity == 0, "successful movement did not clear its source binding");
                lease = destination;
                RequireReturnedPoolAlias(previous);
                CheckPool(pool, budget, model, occupied + 1);
            }
            if (moves != 0) RequireReturnedPoolAlias(acquisitionAlias);
            Require(lease.Read(static view =>
            {
                int sum = 0;
                foreach (ref readonly int value in view.AsSpan()) sum += value;
                return sum;
            }) == request * 19, "movement or another slot damaged initialized output");
        }
        finally { lease.Dispose(); }
        RequireReturnedPoolAlias(lease);
        RequireReturnedPoolAlias(acquisitionAlias);
        CheckPool(pool, budget, model, occupied);
    }

    private static void RequireReturnedPoolAlias(scoped PreparedPooled<int> alias)
    {
        bool rejectedRead = false;
        try { _ = alias.Read(static view => view[0]); }
        catch (NativeAllocationReturnedException) { rejectedRead = true; }
        Require(rejectedRead, "stale prepared slot authority remained readable");
        bool rejectedReturn = false;
        try { alias.Dispose(); }
        catch (NativeAllocationReturnedException) { rejectedReturn = true; }
        Require(rejectedReturn, "stale prepared slot authority returned a live slot");
        bool rejectedMove = false;
        try { _ = PreparedPooled<int>.Move(ref alias); }
        catch (NativeAllocationReturnedException) { rejectedMove = true; }
        Require(rejectedMove, "stale prepared slot authority published another binding");
    }

    private static void CheckPool(NativePreparedPool<int> pool, NativeMemoryBudget budget, PoolOracle model, int occupied)
    {
        NativePreparedPoolStatistics actual = pool.CapturePreparedSnapshot();
        Require(actual.OccupiedSlotCount == occupied && actual.AvailableSlotCount == 4 - occupied, "prepared occupancy differs");
        Require(actual.PeakOccupiedSlotCount == model.PeakOccupied, "prepared occupancy high-water differs");
        Require(actual.RetainedPageCount == 2 && actual.RetainedSlotCount == 4 && actual.RetainedBytes == 64, "prepared page extent differs");
        Require(actual.UnusedSlotBytes == (4 - occupied) * 16, "usable idle bytes include padding or omit slots");
        Require(actual.SuccessfulRentCount == model.Successful && actual.RejectedShapeCount == model.RejectedShape && actual.RejectedFullCount == model.RejectedFull, "prepared history differs");
        Require(budget.CaptureStatistics().AllocationCount == 2 && budget.CaptureStatistics().CommittedBytes == 64, "prepared execution grew native backing");
    }

    internal static void RunPreparedArena(int seed, int steps, Action<string> trace)
    {
        SeededRandom random = new(seed);
        NativeMemoryBudget budget = new(256);
        using NativeArena arena = new(new NativeArenaPreparation(64, 64), budget);
        long ordinary = 0, scoped = 0, peakOrdinary = 0, peakScoped = 0, successes = 0, refusals = 0;
        for (int step = 0; step < steps; step++)
        {
            int operation = random.Next(4), length = random.Next(1, 25);
            trace($"arena seed={seed} step={step} operation={operation} length={length} ordinary={ordinary} scoped={scoped}");
            if (operation is 0 or 1)
            {
                long prior = operation == 0 ? ordinary : scoped;
                long end = prior + length * 4L;
                bool expected = end <= 64;
                bool accepted = operation == 0
                    ? arena.TryScratch(length, static writer => writer.Fill(23), out ArenaLease<int> lease)
                    : arena.TryScratchScoped(length, static writer => writer.Fill(23), out lease);
                Require(accepted == expected, "prepared bump admission differs");
                if (accepted)
                {
                    Require(lease.Read(static view => view[0]) == 23, "prepared arena output differs");
                    successes++;
                    if (operation == 0) { ordinary = end; peakOrdinary = Math.Max(peakOrdinary, end); }
                    else { scoped = end; peakScoped = Math.Max(peakScoped, end); }
                }
                else refusals++;
            }
            else if (operation == 2) { arena.RecycleScoped(); scoped = 0; }
            else { arena.Reset(); ordinary = 0; scoped = 0; }
            NativePreparedArenaStatistics actual = arena.CapturePreparedSnapshot();
            Require(actual.OrdinaryUsedBytes == ordinary && actual.ScopedUsedBytes == scoped, "arena lane gauges differ");
            Require(actual.OrdinaryAvailableBytes == 64 - ordinary && actual.ScopedAvailableBytes == 64 - scoped, "arena lane availability differs");
            Require(actual.PeakOrdinaryUsedBytes == peakOrdinary && actual.PeakScopedUsedBytes == peakScoped, "arena lane high-water differs");
            Require(actual.SuccessfulScratchCount == successes && actual.RejectedCapacityCount == refusals, "arena history differs");
            Require(actual.RetainedBytes == 256 && budget.CaptureStatistics().CommittedBytes == 256 && budget.CaptureStatistics().AllocationCount == 2, "prepared arena grew backing");
        }
        arena.Dispose();
        Require(budget.CaptureStatistics().CommittedBytes == 0, "arena teardown leaked native charge");
    }

    internal static void RunLayouts(int seed, int steps, Action<string> trace)
    {
        SeededRandom random = new(seed);
        for (int step = 0; step < steps; step++)
        {
            int byteCount = random.Next(8), intCount = random.Next(1, 9);
            int offset = (byteCount + 15) / 16 * 16;
            int extent = offset + intCount * 4, backing = extent + 15;
            trace($"layout seed={seed} step={step} bytes={byteCount} ints={intCount} offset={offset} backing={backing}");
            NativeLayoutBuilder builder = new(2);
            NativeLayoutField<byte> bytes = builder.Add<byte>(byteCount);
            NativeLayoutField<int> integers = builder.Add<int>(intCount, 16);
            NativeLayout layout = builder.Build();
            Require(layout.ExtentBytes == extent && layout.BackingBytes == backing, "checked layout differs from independent arithmetic");
            NativeMemoryBudget budget = new(backing + intCount * 4L);
            Require(layout.TryReserve(budget, out NativeLayoutReservation? permission, out _), "layout admission failed within cap");
            Require(budget.CaptureStatistics().ReservedBytes == backing && budget.CaptureStatistics().CommittedBytes == 0, "layout admission acquired backing prematurely");
            permission!.Value.PrepareBacking();
            Require(budget.CaptureStatistics().ReservedBytes == 0 && budget.CaptureStatistics().CommittedBytes == backing, "layout preparation charge differs");
            NativeLayoutOwner? source = NativeLayoutReservation.Activate(ref permission, (bytes, integers), static (writer, fields) =>
            {
                writer.Region(fields.bytes).Fill(7);
                writer.Region(fields.integers).Fill(29);
            });
            NativeLayoutOwner stale = source.Value;
            NativeLayoutOwner owner = NativeLayoutOwner.Move(ref source);
            bool ownerReturned = false;
            try
            {
                ExpectInvalid(() => stale.Read(integers, static (view, token) => view.Region(token)[0]));
                Require(owner.Read(integers, static (view, token) => view.Region(token)[0]) == 29, "typed initialized output differs");
                NativeLayoutStatistics actual = owner.CaptureSnapshot();
                Require(actual.LogicalInitializedBytes == byteCount + intCount * 4L && actual.InitializedRegionCount == 2, "typed initialization gauges differ");
                Require(actual.InterRegionPaddingBytes == offset - byteCount && actual.AlignmentSlackBytes == 15, "typed padding/slack differs");
                owner.Dispose(); ownerReturned = true;
                Require(budget.CaptureStatistics().CommittedBytes == 0, "layout teardown leaked charge");
            }
            finally
            {
                if (!ownerReturned) owner.Dispose();
            }
        }
    }

    internal static void RunOutliers(int seed, int steps, Action<string> trace)
    {
        SeededRandom random = new(seed);
        NativeMemoryBudget budget = new(2_000_000);
        using NativeArena arena = new(budget, new NativeArenaRetentionPolicy(4096, 4160), 0, NativeMemoryReturn.Free);
        long released = 0;
        for (int step = 0; step < steps; step++)
        {
            int outlierBytes = random.Next(128, 1025) * 64;
            trace($"outlier seed={seed} step={step} request={outlierBytes} expectedExtent={outlierBytes + 64}");
            ArenaLease<int> normal = arena.Scratch<int>(1, static writer => writer.Write(31));
            ArenaLease<byte> outlier = arena.Scratch<byte>(outlierBytes, static writer => writer.Fill(11));
            Require(normal.Read(static view => view[0]) == 31 && outlier.Read(static view => view[0]) == 11, "outlier damaged normal output");
            Require(budget.CaptureStatistics().CommittedBytes == 4160 + outlierBytes + 64, "outlier extent differs");
            arena.Reset();
            released += outlierBytes + 64;
            NativeArenaRetentionStatistics actual = arena.CaptureRetentionSnapshot();
            Require(actual.RetainedBytes == 4160 && actual.IdleBytes == 4160 && actual.OversizedBytes == 0 && actual.ReleasedBytes == released, "normal/outlier retention differs");
            bool rejected = false;
            try { _ = normal.Read(static view => view[0]); }
            catch (NativeAllocationReturnedException) { rejected = true; }
            Require(rejected, "reset left prior bump authority active");
            Require(budget.CaptureStatistics().AllocationCount == step + 2L, "normal working set acquired again after outlier");
        }
        arena.Dispose();
        Require(budget.CaptureStatistics().CommittedBytes == 0, "outlier teardown leaked charge");
    }

    internal static void RunDirectOwners(int seed, int steps, Action<string> trace)
    {
        SeededRandom random = new(seed);
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[32];
        for (int step = 0; step < steps; step++)
        {
            NativeMemoryBudget budget = new(320, traceCapacity: 32);
            using NativeWorkspace<int> workspace = new(budget, 32);
            int processLength = random.Next(33);
            int value = seed + step;
            int result = workspace.Process(processLength, (workspace, value), static (values, state) =>
            {
                Require(state.workspace.GetStatistics().RequestedBytes == values.Length * 4L,
                    "entered workspace demand differs from bounded process range");
                values.Fill(state.value);
                return values.Length == 0 ? 0 : values[0] + values[^1];
            });
            Require(result == (processLength == 0 ? 0 : value * 2)
                && workspace.GetStatistics().RequestedBytes == 0,
                "workspace process published persistent demand or incorrect output");
            int initializedLength = random.Next(1, 33);
            workspace.Initialize(initializedLength, writer => writer.Fill(value));
            Require(workspace.Read(static values => values[0]) == value
                && workspace.GetStatistics().RequestedBytes == initializedLength * 4L,
                "workspace initialized prefix differs");
            workspace.Reset();
            workspace.Dispose();
            NativeOwnerDiagnosticSnapshot workspaceSnapshot = workspace.CaptureDiagnosticSnapshot();
            Require(workspaceSnapshot.Lifecycle == NativeOwnerLifecycle.Disposed
                && workspaceSnapshot.OutstandingNativeBytes == 0
                && workspaceSnapshot.PeakOutstandingNativeBytes == 128,
                "workspace reset/release erased genuine historical backing");
            Require(budget.CaptureStatistics().CommittedBytes == 0, "direct owner teardown leaked charge");
            int eventCount = budget.CopyTraceTo(events);
            Require(eventCount != 0 && budget.CaptureStatistics().DroppedTraceEventCount == 0,
                "prepared direct trace omitted a storage transition");
            foreach (ref readonly NativeMemoryTraceEvent entry in events[..eventCount])
            {
                if (entry.Kind is NativeMemoryTraceKind.Allocated or NativeMemoryTraceKind.Reallocated or NativeMemoryTraceKind.Released)
                    Require(entry.AllocationOrdinal == 1 && entry.RequestedBytes != 0
                        && entry.OwnerId == workspace.Id,
                        "direct backing trace differs from its single-block owner lineage");
            }
            trace($"direct seed={seed} step={step} workspaceProcess={processLength} workspaceInitialized={initializedLength} finalCommitted=0");
        }
    }

    private sealed class PoolOracle(int seed, int remaining, Action<string> trace)
    {
        internal SeededRandom Random { get; } = new(seed);
        internal Action<string> Trace { get; } = trace;
        internal int Remaining = remaining;
        internal int Step;
        internal int PeakOccupied;
        internal long Successful;
        internal long RejectedShape;
        internal long RejectedFull;
    }

    // Fixed xorshift32 selection for reproducible non-security test sequences.
    // The independent lifecycle/byte oracle never uses this state for authority.
    internal sealed class SeededRandom(int seed)
    {
        private uint _state = seed == 0 ? 0x6D2B79F5u : unchecked((uint)seed);

        internal int Next(int maximum)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
            uint next = _state;
            next ^= next << 13;
            next ^= next >> 17;
            next ^= next << 5;
            _state = next;
            return (int)(next % (uint)maximum);
        }

        internal int Next(int minimum, int maximum)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximum, minimum);
            return checked(minimum + Next(checked(maximum - minimum)));
        }
    }

    private static void ExpectInvalid(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("A stale or incomplete operation unexpectedly succeeded.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
