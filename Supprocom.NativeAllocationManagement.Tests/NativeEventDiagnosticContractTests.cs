using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Supprocom.NativeAllocationManagement.Conformance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeEventDiagnosticContractTests
{
    [Fact]
    public void EveryActualEventKindHasACompleteDefinitionAndOrderedHistoryProof()
    {
        string root = RepositoryTestPaths.Root;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "conformance", "native-event-diagnostic-contracts.json")));
        JsonElement registry = document.RootElement;
        Assert.False(registry.GetProperty("completeReleaseInventory").GetBoolean());
        Assert.True(File.Exists(Path.Combine(root, registry.GetProperty("oracleSource").GetString()!)));
        foreach (string key in new[] { "consistency", "resetPolicy", "identityPolicy", "units", "overflow", "unreviewedScope" })
            Assert.False(string.IsNullOrWhiteSpace(registry.GetProperty(key).GetString()), key);
        JsonElement[] entries = registry.GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(35, entries.Length);
        Assert.Equal(Enum.GetNames<NativeMemoryTraceKind>().Order(StringComparer.Ordinal),
            entries.Select(static entry => entry.GetProperty("name").GetString()!).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (JsonElement entry in entries)
        {
            foreach (string key in new[] { "definition", "negative" }) Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty(key).GetString()), key);
            string[] source = entry.GetProperty("implementation").GetString()!.Split('#', 2);
            Assert.Equal(2, source.Length);
            Assert.Contains(source[1], File.ReadAllText(Path.Combine(root, "Supprocom.NativeAllocationManagement", source[0])), StringComparison.Ordinal);
            MethodInfo? proof = GetType().GetMethod(entry.GetProperty("proof").GetString()!, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(proof);
            Assert.True(proof.IsDefined(typeof(FactAttribute)) || proof.IsDefined(typeof(TheoryAttribute)));
        }
        MethodInfo? packageProof = typeof(PackageSmokeTests).GetMethod(registry.GetProperty("packageProof").GetString()!.Split('.', 2)[1]);
        Assert.NotNull(packageProof);
        Assert.True(packageProof.IsDefined(typeof(FactAttribute)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public void OrdinaryBackingTransitionsVerifyEveryEventField(int capacity) => NativeEventDiagnosticOracle.RunOrdinary(capacity);
    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public void PermissionMovementAndPreparationVerifyEveryEventField(int capacity) => NativeEventDiagnosticOracle.RunPermission(capacity);
    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(64, false)]
    [InlineData(64, true)]
    public void PendingAndPreparedCancellationVerifyEveryEventField(int capacity, bool prepared) => NativeEventDiagnosticOracle.RunCancelled(capacity, prepared);
    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public void PreparedPageReuseAndWholeIdleTrimVerifyEveryEventField(int capacity) => NativeEventDiagnosticOracle.RunPreparedPages(capacity);

    [Fact]
    public void BackendReallocationVerifiesEveryEventField()
    {
        NativeMemoryBudget budget = new(32, 64);
        long before = Stopwatch.GetTimestamp();
        const long ownerId = 73;
        NativeBlock block = NativeBlockAllocator.Allocate(8, "TestOwner", "Allocate", budget, ownerId);
        try
        {
            Assert.True(NativeBlockAllocator.TryResize<byte>(block, 16, 16, "TestOwner", "Reallocate", budget, throwOnBudgetFailure: true, out block, out _, ownerId));
        }
        finally
        {
            NativeBlockAllocator.Free(block);
        }

        NativeEventDiagnosticOracle.Verify(budget, before,
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Admitted, 8, 0, 8, ownerId),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, ownerId, ordinal: 1),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Admitted, 16, 8, 16, ownerId),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Reallocated, 16, 16, 0, ownerId, ordinal: 1, previous: 8),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Released, 16, 0, 0, ownerId, ordinal: 1)
        ]);
    }

    [Fact]
    public void PreparedLeaseMovementRecordsOneMovedEvent()
    {
        NativeMemoryBudget budget = new(16, 8);
        using NativePreparedPool<int> pool = new(new NativePoolPreparation(1, 4, 1), budget);
        long ownerId = pool.Id;
        PreparedPooled<int> lease = pool.Rent(4, static writer => writer.Fill(42));
        PreparedPooled<int> moved = PreparedPooled<int>.Move(ref lease);
        moved.Dispose();
        Span<NativeMemoryTraceEvent> events = stackalloc NativeMemoryTraceEvent[8];
        int count = budget.CopyTraceTo(events);
        Assert.Contains(events[..count].ToArray(), entry => entry.Kind == NativeMemoryTraceKind.Moved && entry.OwnerId == ownerId
            && entry.RequestedBytes == 16 && entry.CommittedBytes == 16 && entry.AllocationOrdinal == 1);
    }

    [Fact]
    public void LegacyGenerationTraceKindsRemainValueRepresentable()
    {
        NativeMemoryBudget budget = new(128, 64);
        long before = Stopwatch.GetTimestamp();
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationDetached, ownerId: 17, generation: 2, bytes: 64);
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationRetired, ownerId: 17, generation: 2, bytes: 64);
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationQuarantined, ownerId: 17, generation: 2, bytes: 64);
        budget.RecordGenerationTransition(NativeMemoryTraceKind.GenerationReleased, ownerId: 17, generation: 2, bytes: 64);
        NativeEventDiagnosticOracle.Verify(budget, before,
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.GenerationDetached, 64, 0, 0, 17, correlation: 2, generation: 2),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.GenerationRetired, 64, 0, 0, 17, correlation: 2, generation: 2),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.GenerationQuarantined, 64, 0, 0, 17, correlation: 2, generation: 2),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.GenerationReleased, 64, 0, 0, 17, correlation: 2, generation: 2)
        ]);
    }

    [Fact]
    public void LegacyRemovedFeatureTraceKindsRemainValueRepresentable()
    {
        NativeMemoryBudget budget = new(128, 64);
        long before = Stopwatch.GetTimestamp();
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.Shared, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.WeakCreated, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.WeakUpgraded, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.UpgradeRejected, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.OwnershipReleased, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.PayloadReturned, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.Detached, ownerId: 19, correlationId: 37, bytes: 16, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.UniqueReturned, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.Retired, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.ReservationActivated, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.ReservationInitializationFailed, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        budget.RecordOwnershipTransition(NativeMemoryTraceKind.ReservationReturned, ownerId: 19, correlationId: 31, bytes: 64, allocationOrdinal: 1);
        NativeEventDiagnosticOracle.Verify(budget, before,
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Shared, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.WeakCreated, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.WeakUpgraded, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.UpgradeRejected, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.OwnershipReleased, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.PayloadReturned, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Detached, 16, 0, 0, 19, ordinal: 1, correlation: 37),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.UniqueReturned, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Retired, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationActivated, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationInitializationFailed, 64, 0, 0, 19, ordinal: 1, correlation: 31),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationReturned, 64, 0, 0, 19, ordinal: 1, correlation: 31)
        ]);
    }

    [Fact]
    public void FailedBackendAcquisitionHasNoInventedAllocatedOrReleaseEvent()
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        const long owner = 41;
        try
        {
            NativeMemoryTestHooks.FailNextAllocation();
            Assert.Throws<NativeAllocationFailedException>(() => NativeBlockAllocator.Allocate(8, "TestOwner", "Allocate", budget, owner));
            NativeEventDiagnosticOracle.Verify(budget, before,
            [
                NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Admitted, 8, 0, 8, owner),
                NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.AcquisitionFailed, 8, 0, 0, owner)
            ]);
        }
        finally { NativeMemoryTestHooks.Reset(); }
    }

    [Fact]
    public void MetadataPreparationFailureIsOwnerlessAndUncharged()
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        try
        {
            NativeMemoryTestHooks.FailAtManagedPublicationBoundary(6);
            Assert.Throws<InvalidOperationException>(() => budget.TryReserve<int>(2, out _, out _));
            NativeEventDiagnosticOracle.Verify(budget, before,
                [NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationPreparationFailed, 8, 0, 0, null)]);
        }
        finally { NativeMemoryTestHooks.Reset(); }
    }

    [Fact]
    public void FailedPreparedBackingThenRetryRecordsOnlyActualAcquisition()
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        Assert.True(budget.TryReserve<int>(2, out NativeMemoryReservation<int>? permission, out _));
        long owner = permission.Value.Id;
        try
        {
            NativeMemoryTestHooks.FailNextAllocation();
            Assert.Throws<NativeAllocationFailedException>(() => permission.Value.PrepareBacking());
            permission.Value.PrepareBacking();
        }
        finally { permission.Value.Dispose(); NativeMemoryTestHooks.Reset(); }
        NativeEventDiagnosticOracle.Verify(budget, before,
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationBackingFailed, 8, 0, 8, owner, correlation: owner),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, owner, ordinal: 1, correlation: owner),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationCancelled, 8, 0, 0, owner, ordinal: 1, correlation: owner)
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedConsumedReturnAndRetryPreserveExactEventTiming(bool failReturn)
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        Assert.True(budget.TryReserve<byte>(8, out NativeMemoryReservation<byte>? permission, out _));
        long owner = permission.Value.Id;
        permission.Value.PrepareBacking();
        var control = (NativeMemoryReservationControl<byte>)permission.Value.ControlForTest()!;
        typeof(NativeMemoryReservationControl<byte>).GetField("_authorityVersion", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, long.MaxValue);
        permission = new NativeMemoryReservation<byte>(control, long.MaxValue);
        NativeMemoryReservation<byte> numericAlias = permission.Value;
        try
        {
            if (failReturn) NativeMemoryTestHooks.FailAtManagedPublicationBoundary(4);
            Exception? failure = Record.Exception(() => NativeMemoryReservation<byte>.Move(ref permission));
            if (failReturn) Assert.IsType<AggregateException>(failure);
            else Assert.IsType<OverflowException>(failure);
            Assert.Null(permission);
            if (failReturn)
            {
                Assert.Equal(8, budget.CaptureStatistics().CommittedBytes);
                Assert.True(numericAlias.TryCompletePayloadReturn());
            }
        }
        finally { NativeMemoryTestHooks.Reset(); }
        List<NativeTraceDiagnosticOracle.Expected> expected =
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, owner, ordinal: 1, correlation: owner)
        ];
        if (failReturn) expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationReturnFailed, 8, 8, 0, owner, ordinal: 1, correlation: owner));
        expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1));
        expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAuthorityExhausted, 8, 0, 0, owner, ordinal: 1, correlation: owner));
        NativeEventDiagnosticOracle.Verify(budget, before, expected.ToArray());
    }

    [Fact]
    public void CheckedAuthorityExhaustionReturnsPermissionWithoutWrappedMove()
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        Assert.True(budget.TryReserve<int>(2, out NativeMemoryReservation<int>? permission, out _));
        long owner = permission.Value.Id;
        var control = (NativeMemoryReservationControl<int>)permission.Value.ControlForTest()!;
        typeof(NativeMemoryReservationControl<int>).GetField("_authorityVersion", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(control, long.MaxValue);
        permission = new NativeMemoryReservation<int>(control, long.MaxValue);
        Assert.Throws<OverflowException>(() => NativeMemoryReservation<int>.Move(ref permission));
        Assert.Null(permission);
        NativeEventDiagnosticOracle.Verify(budget, before,
        [
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner),
            NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAuthorityExhausted, 8, 0, 0, owner, correlation: owner)
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmergencyPermissionReturnRecordsActualAbandonment(bool prepared)
    {
        NativeMemoryBudget budget = new(8, 64);
        long before = Stopwatch.GetTimestamp();
        (WeakReference control, long owner) = Abandon(budget, prepared);
        for (int attempt = 0; attempt < 8 && control.IsAlive; attempt++)
        { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(control.IsAlive);
        List<NativeTraceDiagnosticOracle.Expected> expected =
            [NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAdmitted, 8, 0, 8, owner, correlation: owner)];
        if (prepared)
        {
            expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Allocated, 8, 8, 0, owner, ordinal: 1));
            expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationBackingPrepared, 8, 8, 0, owner, ordinal: 1, correlation: owner));
            expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.Released, 8, 0, 0, owner, ordinal: 1));
        }
        expected.Add(NativeEventDiagnosticOracle.Item(NativeMemoryTraceKind.ReservationAbandoned, 8, 0, 0, owner,
            ordinal: prepared ? 1 : null, correlation: owner));
        NativeEventDiagnosticOracle.Verify(budget, before, expected.ToArray());
        GC.KeepAlive(budget);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Control, long Owner) Abandon(NativeMemoryBudget budget, bool prepared)
    {
        Assert.True(budget.TryReserve<int>(2, out NativeMemoryReservation<int>? permission, out _));
        if (prepared) permission.Value.PrepareBacking();
        return (new WeakReference(permission.Value.ControlForTest()!), permission.Value.Id);
    }
}
