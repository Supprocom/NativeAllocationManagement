using System.Reflection;
using System.Text.Json;
using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.NAM;
using Supprocom.NativeAllocationManagement.Demos.VoxelChunkPipeline.SharedContract;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(ProcessCounterGroup.Name)]
public sealed class VoxelAllocatorDiagnosticContractTests
{
    [VoxelDemonstrationFact]
    public void EveryDeclaredDemoFieldHasAnExactRealMappingAndExecutedProof()
    {
        string root = RepositoryTestPaths.Root;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "conformance", "voxel-allocator-diagnostic-contracts.json")));
        JsonElement registry = document.RootElement;
        Assert.False(registry.GetProperty("completeReleaseInventory").GetBoolean());
        foreach (string key in new[] { "scope", "consistency", "resetPolicy", "availability", "unreviewedScope" })
            Assert.False(string.IsNullOrWhiteSpace(registry.GetProperty(key).GetString()), key);
        PropertyInfo[] properties = typeof(PressureAllocatorDiagnosticSnapshot)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .OrderBy(static property => property.Name, StringComparer.Ordinal).ToArray();
        JsonElement[] fields = registry.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(24, fields.Length);
        Assert.Equal(properties.Select(static property => property.Name),
            fields.Select(static field => field.GetProperty("name").GetString()!).Order(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (JsonElement field in fields)
        {
            foreach (string key in new[] { "name", "units", "definition", "overflow" })
                Assert.False(string.IsNullOrWhiteSpace(field.GetProperty(key).GetString()), key);
            string[] source = field.GetProperty("implementation").GetString()!.Split('#', 2);
            Assert.Equal(2, source.Length);
            Assert.Contains(source[1], File.ReadAllText(Path.Combine(root, source[0])), StringComparison.Ordinal);
            string name = field.GetProperty("name").GetString()!;
            if (!string.Equals(name, nameof(PressureAllocatorDiagnosticSnapshot.Available), StringComparison.Ordinal))
            {
                PropertyInfo actual = typeof(NativeOwnerDiagnosticSnapshot).GetProperty(name)!;
                Assert.NotNull(actual);
                PropertyInfo mapped = properties.Single(property => string.Equals(property.Name, name, StringComparison.Ordinal));
                Assert.Equal(mapped.PropertyType == typeof(string) ? mapped.PropertyType : Nullable.GetUnderlyingType(mapped.PropertyType),
                    actual.PropertyType.IsEnum ? typeof(string) : actual.PropertyType);
            }
            foreach (JsonElement proof in field.GetProperty("proofs").EnumerateArray())
            {
                MethodInfo? method = typeof(VoxelAllocatorDiagnosticContractTests).GetMethod(proof.GetString()!, BindingFlags.Public | BindingFlags.Instance);
                Assert.NotNull(method);
                Assert.True(method.IsDefined(typeof(FactAttribute)), proof.GetString());
            }
        }
    }

    [VoxelDemonstrationFact]
    public void RootedScopedAndFastStatesMapEveryFieldWithoutInventingRecords()
    {
        NativeOwnerDiagnosticSnapshot syntheticRooted = new(
            NativeOwnerLifecycle.Active,
            Generation: 3,
            ScopeEpoch: 5,
            MetricsEpoch: 1,
            ActiveRecords: 2,
            ScopedRecords: 1,
            ReferenceRoots: 2,
            OrdinaryTraversalIndex: 0,
            ScopedTraversalIndex: 0,
            RetainedSegmentCount: 1,
            AvailableSegmentCount: 0,
            RetiredGenerationCount: 0,
            RetiredSegmentCount: 0,
            RetiredBytes: 0,
            QuarantinedGenerationCount: 0,
            QuarantinedSegmentCount: 0,
            CurrentGenerationQuarantined: false)
        {
            Model = NativeOwnerModel.ThreadConfinedArena,
            OwnerId = 77,
            OutstandingNativeBytes = 128,
            PeakOutstandingNativeBytes = 128,
        };
        PressureAllocatorDiagnosticSnapshot active = VerifyCompleteMapping(syntheticRooted);
        Assert.Equal(2, active.ActiveRecords);
        Assert.Equal(1, active.ScopedRecords);
        Assert.Equal(2, active.ReferenceRoots);
        Assert.Equal(1, active.RetainedSegmentCount);

        using NativeArena fast = new(preAllocateBytes: 128, returnMemoryOnDispose: NativeMemoryReturn.Free);
        VerifyCompleteMapping(fast.CaptureDiagnosticSnapshot());
        _ = fast.Scratch<int>(1, static writer => writer.Write(17));
        _ = fast.ScratchScoped<int>(1, static writer => writer.Write(19));
        PressureAllocatorDiagnosticSnapshot fastActive = VerifyCompleteMapping(fast.CaptureDiagnosticSnapshot());
        Assert.Equal(NativeOwnerModel.ThreadConfinedArena.ToString(), fastActive.Model);
        Assert.Equal(0, fastActive.ActiveRecords);
        Assert.Equal(0, fastActive.ScopedRecords);
        Assert.Equal(0, fastActive.ReferenceRoots);
        Assert.Equal(0, fastActive.RetiredGenerationCount);
        Assert.Equal(0, fastActive.QuarantinedGenerationCount);
        Assert.False(fastActive.CurrentGenerationQuarantined);
        fast.RecycleScoped();
        PressureAllocatorDiagnosticSnapshot recycled = VerifyCompleteMapping(fast.CaptureDiagnosticSnapshot());
        Assert.True(recycled.ScopeEpoch > fastActive.ScopeEpoch);
        fast.Reset();
        PressureAllocatorDiagnosticSnapshot fastReset = VerifyCompleteMapping(fast.CaptureDiagnosticSnapshot());
        Assert.True(fastReset.AvailableSegmentCount > 0);
        Assert.True(fastReset.Generation > fastActive.Generation);
        Assert.Equal(fastActive.OwnerId, fastReset.OwnerId);
        fast.Dispose();
        VerifyNativeCleanup(fast.CaptureDiagnosticSnapshot());
    }

    [VoxelDemonstrationFact]
    public void RetiredAndQuarantinedBanksKeepTheirRealChargeAndHealthyCurrentFlag()
    {
        NativeOwnerDiagnosticSnapshot retiredSource = new(
            NativeOwnerLifecycle.Active,
            Generation: 2,
            ScopeEpoch: 1,
            MetricsEpoch: 0,
            ActiveRecords: 0,
            ScopedRecords: 0,
            ReferenceRoots: 0,
            OrdinaryTraversalIndex: -1,
            ScopedTraversalIndex: -1,
            RetainedSegmentCount: 1,
            AvailableSegmentCount: 1,
            RetiredGenerationCount: 1,
            RetiredSegmentCount: 1,
            RetiredBytes: 64,
            QuarantinedGenerationCount: 0,
            QuarantinedSegmentCount: 0,
            CurrentGenerationQuarantined: false)
        {
            Model = NativeOwnerModel.ThreadConfinedArena,
            OwnerId = 88,
            OutstandingNativeBytes = 128,
            PeakOutstandingNativeBytes = 128,
        };
        PressureAllocatorDiagnosticSnapshot retired = VerifyCompleteMapping(retiredSource);
        Assert.Equal(1, retired.RetiredGenerationCount);
        Assert.Equal(1, retired.RetiredSegmentCount);
        Assert.Equal(64, retired.RetiredBytes);
        Assert.Equal(0, retired.QuarantinedGenerationCount);
        Assert.False(retired.CurrentGenerationQuarantined);

        PressureAllocatorDiagnosticSnapshot quarantined = VerifyCompleteMapping(retiredSource with
        {
            RetiredGenerationCount = 0,
            QuarantinedGenerationCount = 1,
            QuarantinedSegmentCount = 1,
        });
        Assert.Equal(0, quarantined.RetiredGenerationCount);
        Assert.Equal(1, quarantined.QuarantinedGenerationCount);
        Assert.Equal(1, quarantined.QuarantinedSegmentCount);
        Assert.Equal(quarantined.QuarantinedSegmentCount, quarantined.RetiredSegmentCount);
        Assert.False(quarantined.CurrentGenerationQuarantined);
        Assert.Equal(64, quarantined.RetiredBytes);
    }

    [VoxelDemonstrationFact]
    public void SaturatedHistoryAndMetricsResetPreserveOwnerPeaksAfterPhysicalCleanup()
    {
        NativeMemoryBudget budget = new(512);
        NativePool<int> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
        typeof(NativePool<int>).GetField("_freshSegmentAllocationCount", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(pool, long.MaxValue);
        try
        {
            using (Pooled<int> value = pool.Rent(1, static writer => writer.Write(29)))
            {
                Assert.Equal(29, value.Read(static view => view[0]));
                PressureAllocatorDiagnosticSnapshot active = VerifyCompleteMapping(pool.CaptureDiagnosticSnapshot());
                Assert.True(active.HistoryOverflowed);
                long epoch = active.MetricsEpoch!.Value;
                NativeMemoryTestHooks.Reset();
                PressureAllocatorDiagnosticSnapshot measured = VerifyCompleteMapping(pool.CaptureDiagnosticSnapshot());
                Assert.Equal(checked(epoch + 1), measured.MetricsEpoch);
                Assert.Equal(active.OwnerId, measured.OwnerId);
                Assert.Equal(active.PeakOutstandingNativeBytes, measured.PeakOutstandingNativeBytes);
                Assert.True(measured.HistoryOverflowed);
            }
            Assert.True(pool.TrimRetainedMemory() > 0);
            PressureAllocatorDiagnosticSnapshot trimmed = VerifyCompleteMapping(pool.CaptureDiagnosticSnapshot());
            Assert.Equal(0, trimmed.OutstandingNativeBytes);
            Assert.True(trimmed.PeakOutstandingNativeBytes > 0);
            Assert.True(trimmed.HistoryOverflowed);
        }
        finally { NativeMemoryTestHooks.Reset(); pool.Dispose(); }
        VerifyNativeCleanup(pool.CaptureDiagnosticSnapshot());
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [VoxelDemonstrationFact]
    public void DetachedBackingRemainsMeasuredAndChargedUntilActualFinalization()
    {
        NativeOwnerDiagnosticSnapshot detachedSource = new(
            NativeOwnerLifecycle.Disposed,
            Generation: 4,
            ScopeEpoch: 0,
            MetricsEpoch: 0,
            ActiveRecords: 0,
            ScopedRecords: 0,
            ReferenceRoots: 0,
            OrdinaryTraversalIndex: -1,
            ScopedTraversalIndex: -1,
            RetainedSegmentCount: 0,
            AvailableSegmentCount: 0,
            RetiredGenerationCount: 0,
            RetiredSegmentCount: 0,
            RetiredBytes: 0,
            QuarantinedGenerationCount: 0,
            QuarantinedSegmentCount: 0,
            CurrentGenerationQuarantined: false)
        {
            Model = NativeOwnerModel.ThreadConfinedPool,
            OwnerId = 99,
            OutstandingNativeBytes = 64,
            DetachedNativeBytes = 64,
            PeakOutstandingNativeBytes = 64,
        };
        PressureAllocatorDiagnosticSnapshot detached = VerifyCompleteMapping(detachedSource);
        Assert.Equal(64, detached.OutstandingNativeBytes);
        Assert.Equal(64, detached.DetachedNativeBytes);
        Assert.Equal(64, detached.PeakOutstandingNativeBytes);
        Assert.Equal(NativeOwnerLifecycle.Disposed.ToString(), detached.Lifecycle);
        Assert.Equal(0, detached.AvailableSegmentCount);
    }

    [VoxelDemonstrationFact]
    public void UnspecifiedSnapshotSerializesEveryUnsupportedFieldAsNullNotZero()
    {
        PressureAllocatorDiagnosticSnapshot unavailable = NativePressureSession.CaptureAllocatorDiagnostic(default);
        Assert.False(unavailable.Available);
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(unavailable, VoxelJson.Options));
        JsonProperty[] fields = document.RootElement.EnumerateObject().ToArray();
        Assert.Equal(24, fields.Length);
        foreach (JsonProperty field in fields)
            Assert.Equal(string.Equals(field.Name, "available", StringComparison.Ordinal) ? JsonValueKind.False : JsonValueKind.Null, field.Value.ValueKind);
        Assert.Equal(default, JsonSerializer.Deserialize<PressureAllocatorDiagnosticSnapshot>(document.RootElement.GetRawText(), VoxelJson.Options));
    }

    private static PressureAllocatorDiagnosticSnapshot VerifyCompleteMapping(NativeOwnerDiagnosticSnapshot source)
    {
        PressureAllocatorDiagnosticSnapshot mapped = NativePressureSession.CaptureAllocatorDiagnostic(source);
        Assert.True(mapped.Available);
        Assert.Equal(source.Lifecycle.ToString(), mapped.Lifecycle);
        Assert.Equal(source.Model.ToString(), mapped.Model);
        Assert.Equal(source.OwnerId, mapped.OwnerId);
        Assert.Equal(source.Generation, mapped.Generation);
        Assert.Equal(source.ScopeEpoch, mapped.ScopeEpoch);
        Assert.Equal(source.MetricsEpoch, mapped.MetricsEpoch);
        Assert.Equal(source.ActiveRecords, mapped.ActiveRecords);
        Assert.Equal(source.ScopedRecords, mapped.ScopedRecords);
        Assert.Equal(source.ReferenceRoots, mapped.ReferenceRoots);
        Assert.Equal(source.OrdinaryTraversalIndex, mapped.OrdinaryTraversalIndex);
        Assert.Equal(source.ScopedTraversalIndex, mapped.ScopedTraversalIndex);
        Assert.Equal(source.RetainedSegmentCount, mapped.RetainedSegmentCount);
        Assert.Equal(source.AvailableSegmentCount, mapped.AvailableSegmentCount);
        Assert.Equal(source.RetiredGenerationCount, mapped.RetiredGenerationCount);
        Assert.Equal(source.RetiredSegmentCount, mapped.RetiredSegmentCount);
        Assert.Equal(source.RetiredBytes, mapped.RetiredBytes);
        Assert.Equal(source.QuarantinedGenerationCount, mapped.QuarantinedGenerationCount);
        Assert.Equal(source.QuarantinedSegmentCount, mapped.QuarantinedSegmentCount);
        Assert.Equal(source.CurrentGenerationQuarantined, mapped.CurrentGenerationQuarantined);
        Assert.Equal(source.HistoryOverflowed, mapped.HistoryOverflowed);
        Assert.Equal(source.OutstandingNativeBytes, mapped.OutstandingNativeBytes);
        Assert.Equal(source.DetachedNativeBytes, mapped.DetachedNativeBytes);
        Assert.Equal(source.PeakOutstandingNativeBytes, mapped.PeakOutstandingNativeBytes);
        Assert.Equal(mapped, JsonSerializer.Deserialize<PressureAllocatorDiagnosticSnapshot>(JsonSerializer.Serialize(mapped, VoxelJson.Options), VoxelJson.Options));
        return mapped;
    }

    private static void VerifyNativeCleanup(NativeOwnerDiagnosticSnapshot source)
    {
        PressureAllocatorDiagnosticSnapshot terminal = VerifyCompleteMapping(source);
        Assert.Equal(NativeOwnerLifecycle.Disposed.ToString(), terminal.Lifecycle);
        Assert.Equal(0, terminal.OutstandingNativeBytes);
        Assert.Equal(0, terminal.DetachedNativeBytes);
        Assert.Equal(0, terminal.RetainedSegmentCount);
        Assert.Equal(0, terminal.RetiredSegmentCount);
        Assert.Equal(0, terminal.RetiredBytes);
        Assert.Equal(0, terminal.RetiredGenerationCount);
        Assert.Equal(0, terminal.QuarantinedGenerationCount);
        Assert.Equal(0, terminal.QuarantinedSegmentCount);
    }
}
