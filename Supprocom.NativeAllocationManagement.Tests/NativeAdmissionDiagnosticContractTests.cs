using System.Reflection;
using System.Text.Json;
using Supprocom.NativeAllocationManagement.Conformance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeAdmissionDiagnosticContractTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public void PublicTransitionsMatchEveryAdmissionAndReservationField(int traceCapacity) => NativeAdmissionDiagnosticOracle.Run(traceCapacity);

    [Fact]
    public void StaleReservationObservationFollowsMovementWithoutReopeningPermission()
    {
        NativeMemoryBudget budget = new(12);
        Assert.True(budget.TryReserve<int>(3, out NativeMemoryReservation<int>? source, out _));
        NativeMemoryReservation<int> stale = source.Value;
        NativeAdmissionDiagnosticOracle.Reservation expected = NativeAdmissionDiagnosticOracle.Reservation.Pending(budget.Id, stale.Id, 3, 12);
        NativeMemoryReservation<int> moved = NativeMemoryReservation<int>.Move(ref source);
        try
        {
            expected = expected with { AuthorityVersion = 2, BindingIsActive = false, ReservationMoveCount = 1 };
            NativeAdmissionDiagnosticOracle.Verify(stale.CaptureSnapshot(), expected, "stale-permission-after-move");
            Assert.Throws<InvalidOperationException>(stale.Dispose);
            Assert.Throws<InvalidOperationException>(() => stale.PrepareBacking());
        }
        finally { moved.Dispose(); }
    }

    [Fact]
    public void BackendFailureAndRetryMatchEveryAdmissionAndReservationField()
    {
        NativeMemoryTestHooks.Reset();
        NativeMemoryBudget budget = new(12);
        Assert.True(budget.TryReserve<int>(3, out NativeMemoryReservation<int>? source, out _));
        NativeMemoryReservation<int> permission = NativeMemoryReservation<int>.Move(ref source);
        NativeAdmissionDiagnosticOracle.Reservation reservation = NativeAdmissionDiagnosticOracle.Reservation.Pending(budget.Id, permission.Id, 3, 12)
            with
        { BindingVersion = 2, AuthorityVersion = 2, ReservationMoveCount = 1, BackingPreparationFailureCount = 1 };
        NativeAdmissionDiagnosticOracle.Admission admission = NativeAdmissionDiagnosticOracle.Admission.Empty(budget.Id, 12) with
        {
            OutstandingReservationCount = 1,
            PeakOutstandingReservationCount = 1,
            PendingBytes = 12,
            PeakPendingBytes = 12,
            AdmittedReservationCount = 1,
            LedgerFieldBytes = 104,
            BackingPreparationFailureCount = 1,
            BackendAllocationFailureCount = 1
        };
        try
        {
            NativeMemoryTestHooks.FailNextAllocation();
            Assert.Throws<NativeAllocationFailedException>(() => permission.PrepareBacking());
            NativeAdmissionDiagnosticOracle.Verify(permission.CaptureSnapshot(), reservation, "backend-failed-permission-preserved");
            NativeAdmissionDiagnosticOracle.Verify(budget.CaptureAdmissionStatistics(), admission, "backend-failed-domain");
            permission.PrepareBacking();
            reservation = reservation with
            {
                Outcome = NativeMemoryReservationOutcome.Prepared,
                ReservedBytes = 0,
                OwnedBackingBytes = 12,
                PeakOwnedBackingBytes = 12,
                BackingIsPrepared = true
            };
            admission = admission with
            { PendingBytes = 0, PreparedUnpublishedBytes = 12, PeakPreparedUnpublishedBytes = 12, BackingPreparationCount = 1 };
            NativeAdmissionDiagnosticOracle.Verify(permission.CaptureSnapshot(), reservation, "successful-retry");
            NativeAdmissionDiagnosticOracle.Verify(budget.CaptureAdmissionStatistics(), admission, "successful-retry-domain");
            permission.Dispose();
            NativeAdmissionDiagnosticOracle.Verify(permission.CaptureSnapshot(), reservation with
            { Outcome = NativeMemoryReservationOutcome.Cancelled, BindingIsActive = false, OwnedBackingBytes = 0, HasReservationReturnObligation = false }, "actual-return");
            NativeAdmissionDiagnosticOracle.Verify(budget.CaptureAdmissionStatistics(), admission with
            { OutstandingReservationCount = 0, PreparedUnpublishedBytes = 0, CancelledReservationCount = 1 }, "actual-return-domain");
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            if (permission.CaptureSnapshot().BindingIsActive) permission.Dispose();
        }
    }

    [Fact]
    public void FailedConsumedCleanupKeepsEveryObligationUntilRetry()
    {
        NativeMemoryTestHooks.Reset();
        NativeMemoryBudget budget = new(12);
        Assert.True(budget.TryReserve<int>(3, out NativeMemoryReservation<int>? source, out _));
        source.Value.PrepareBacking();
        var control = (NativeMemoryReservationControl<int>)source.Value.ControlForTest()!;
        typeof(NativeMemoryReservationControl<int>).GetField("_authorityVersion", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(control, long.MaxValue);
        source = new NativeMemoryReservation<int>(control, long.MaxValue);
        NativeMemoryReservation<int> observed = source.Value;
        try
        {
            NativeMemoryTestHooks.FailAtManagedPublicationBoundary(4);
            AggregateException failure = Assert.Throws<AggregateException>(() => NativeMemoryReservation<int>.Move(ref source));
            Assert.IsType<OverflowException>(failure.InnerExceptions[0]);
            Assert.IsType<InvalidOperationException>(failure.InnerExceptions[1]);
            Assert.Null(source);
            NativeAdmissionDiagnosticOracle.Reservation reservation = NativeAdmissionDiagnosticOracle.Reservation.Pending(budget.Id, observed.Id, 3, 12) with
            {
                BindingVersion = long.MaxValue,
                AuthorityVersion = long.MaxValue,
                ReservationMoveCount = long.MaxValue - 1,
                Outcome = NativeMemoryReservationOutcome.AuthorityExhausted,
                BindingIsActive = false,
                ReservedBytes = 0,
                OwnedBackingBytes = 12,
                PeakOwnedBackingBytes = 12,
                BackingIsPrepared = true,
                ReturnFailureCount = 1
            };
            NativeAdmissionDiagnosticOracle.Admission admission = NativeAdmissionDiagnosticOracle.Admission.Empty(budget.Id, 12) with
            {
                OutstandingReservationCount = 1,
                PeakOutstandingReservationCount = 1,
                PeakPendingBytes = 12,
                PreparedUnpublishedBytes = 12,
                PeakPreparedUnpublishedBytes = 12,
                AdmittedReservationCount = 1,
                BackingPreparationCount = 1,
                ReturnFailureCount = 1,
                LedgerFieldBytes = 104
            };
            NativeAdmissionDiagnosticOracle.Verify(observed.CaptureSnapshot(), reservation, "failed-consumed-cleanup");
            NativeAdmissionDiagnosticOracle.Verify(budget.CaptureAdmissionStatistics(), admission, "failed-consumed-domain");
            Assert.Equal(12, budget.CaptureStatistics().CommittedBytes);
            Assert.True(observed.TryCompletePayloadReturn());
            NativeAdmissionDiagnosticOracle.Verify(observed.CaptureSnapshot(), reservation with
            { OwnedBackingBytes = 0, HasReservationReturnObligation = false }, "terminal-retry");
            NativeAdmissionDiagnosticOracle.Verify(budget.CaptureAdmissionStatistics(), admission with
            { OutstandingReservationCount = 0, PreparedUnpublishedBytes = 0 }, "terminal-retry-domain");
            Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
            Assert.Equal(1, budget.CaptureStatistics().FreeCount);
        }
        finally
        {
            NativeMemoryTestHooks.Reset();
            observed.TryCompletePayloadReturn();
        }
    }

    [Fact]
    public void AdmissionAndReservationInventoriesMatchEveryDefinitionAndProof()
    {
        string root = RepositoryTestPaths.Root;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "conformance", "native-admission-diagnostic-contracts.json")));
        JsonElement registry = document.RootElement;
        Assert.False(registry.GetProperty("completeReleaseInventory").GetBoolean());
        Assert.True(File.Exists(Path.Combine(root, registry.GetProperty("oracleSource").GetString()!)));
        VerifyTestReference(registry.GetProperty("packageProof").GetString()!);
        foreach (string key in new[] { "availability", "unreviewedScope", "oracleScope" }) Assert.False(string.IsNullOrWhiteSpace(registry.GetProperty(key).GetString()), key);
        JsonElement[] schemas = registry.GetProperty("schemas").EnumerateArray().ToArray();
        Assert.Equal(2, schemas.Length);
        int total = 0;
        foreach (JsonElement schema in schemas)
        {
            Type actualType = typeof(NativeMemoryBudget).Assembly.GetType(schema.GetProperty("schema").GetString()!, throwOnError: true)!;
            Type expectedType = typeof(NativeAdmissionDiagnosticOracle).GetNestedType(schema.GetProperty("expected").GetString()!, BindingFlags.NonPublic)!;
            string[] actual = actualType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray();
            string[] expected = expectedType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray();
            JsonElement[] fields = schema.GetProperty("fields").EnumerateArray().ToArray();
            Assert.Equal(actual, expected);
            Assert.Equal(actual, fields.Select(static field => field.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray());
            total += fields.Length;
            foreach (string key in new[] { "scope", "consistency", "resetPolicy", "historyOverflow" }) Assert.False(string.IsNullOrWhiteSpace(schema.GetProperty(key).GetString()), key);
            foreach (string key in new[] { "wholeSnapshotProof", "faultProof" }) VerifyTestReference(schema.GetProperty(key).GetString()!);
            foreach (JsonElement field in fields)
            {
                foreach (string key in new[] { "name", "units", "definition", "overflow" }) Assert.False(string.IsNullOrWhiteSpace(field.GetProperty(key).GetString()), key);
                string[] parts = field.GetProperty("implementation").GetString()!.Split('#', 2);
                Assert.Equal(2, parts.Length);
                Assert.Contains(parts[1], File.ReadAllText(Path.Combine(root, "Supprocom.NativeAllocationManagement", parts[0])), StringComparison.Ordinal);
                VerifyTestReference(field.GetProperty("proof").GetString()!);
            }
        }
        Assert.Equal(40, total);
    }

    private static void VerifyTestReference(string reference)
    {
        string[] parts = reference.Split('.', 2);
        Assert.Equal(2, parts.Length);
        Type type = typeof(NativeAdmissionDiagnosticContractTests).Assembly.GetType(typeof(NativeAdmissionDiagnosticContractTests).Namespace + "." + parts[0], throwOnError: true)!;
        MethodInfo? method = type.GetMethod(parts[1], BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);
        Assert.True(method.IsDefined(typeof(FactAttribute)) || method.IsDefined(typeof(TheoryAttribute)), reference);
    }
}
