using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Supprocom.NativeAllocationManagement.Conformance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeProcessDiagnosticContractTests
{
    [Fact]
    public void PublicOperationsMatchEveryProcessField() => NativeProcessDiagnosticOracle.Run();

    [Fact]
    public void FailedAcquisitionCannotInventAnyProcessField()
    {
        NativeMemoryTestHooks.Reset();
        try
        {
            NativeProcessDiagnosticOracle.Expected expected = NativeProcessDiagnosticOracle.Expected.FromBaseline(NativeMemoryDiagnostics.Snapshot());
            NativeMemoryTestHooks.FailNextAllocation();
            Assert.Throws<NativeAllocationFailedException>(() => new NativeWorkspace<int>(preLease: 4));
            NativeProcessDiagnosticOracle.Verify(expected, "failed-acquisition:no-successful-event-or-clear");
        }
        finally { NativeMemoryTestHooks.Reset(); }
    }

    [Fact]
    public void FailedReplacementCreditsOnlyActualOldBackingRelease()
    {
        NativeMemoryTestHooks.Reset();
        try
        {
            NativeProcessDiagnosticOracle.Expected expected = NativeProcessDiagnosticOracle.Expected.FromBaseline(NativeMemoryDiagnostics.Snapshot());
            NativeBlock block = NativeBlockAllocator.Allocate(8, "TestOwner", "Allocate", budget: null, ownerId: 1);
            expected = expected.WithAcquisition(8);
            NativeProcessDiagnosticOracle.Verify(expected, "failed-replacement:initial-backing-acquired");
            NativeMemoryTestHooks.FailNextAllocation();
            Assert.Throws<NativeAllocationFailedException>(() =>
                NativeBlockAllocator.TryResize<byte>(block, 12, 12, "TestOwner", "Reallocate", budget: null, throwOnBudgetFailure: true, out _, out _, ownerId: 1));
            NativeProcessDiagnosticOracle.Verify(expected, "failed-replacement:old-storage-still-outstanding");
            NativeBlockAllocator.Free(block);
            expected = expected.WithRelease(8);
            NativeProcessDiagnosticOracle.Verify(expected, "failed-replacement:old-storage-actually-released");
        }
        finally { NativeMemoryTestHooks.Reset(); }
    }

    [Fact]
    public void ProcessContractInventoryMatchesEveryPublishedPropertyAndProof()
    {
        string root = RepositoryTestPaths.Root;
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "conformance", "native-process-diagnostic-contracts.json")));
        JsonElement contract = document.RootElement;
        Assert.Equal(typeof(NativeMemoryStatistics).FullName, contract.GetProperty("schema").GetString());
        Assert.False(contract.GetProperty("completeReleaseInventory").GetBoolean());
        foreach (string key in new[] { "scope", "consistency", "resetPolicy", "availability", "oracleScope", "unreviewedScope" })
            Assert.False(string.IsNullOrWhiteSpace(contract.GetProperty(key).GetString()), key);
        Assert.True(File.Exists(Path.Combine(root, contract.GetProperty("oracleSource").GetString()!)));
        foreach (string key in new[] { "wholeSnapshotProof", "ordinaryFaultProof", "reallocationFaultProof", "packageProof" })
            VerifyTestReference(contract.GetProperty(key).GetString()!);
        string[] actual = typeof(NativeMemoryStatistics).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray();
        string[] expected = typeof(NativeProcessDiagnosticOracle.Expected).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(static property => property.Name).Order(StringComparer.Ordinal).ToArray();
        JsonElement[] fields = contract.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(20, actual.Length);
        Assert.Equal(actual, expected);
        Assert.Equal(actual, fields.Select(static field => field.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray());
        foreach (JsonElement field in fields)
        {
            foreach (string key in new[] { "name", "units", "role", "definition", "overflow" })
                Assert.False(string.IsNullOrWhiteSpace(field.GetProperty(key).GetString()), key);
            JsonElement[] implementation = field.GetProperty("implementation").EnumerateArray().ToArray();
            Assert.NotEmpty(implementation);
            foreach (JsonElement link in implementation)
            {
                string[] parts = link.GetString()!.Split('#', 2);
                Assert.Equal(2, parts.Length);
                Assert.Contains(parts[1], File.ReadAllText(Path.Combine(root, "Supprocom.NativeAllocationManagement", parts[0])), StringComparison.Ordinal);
            }
            JsonElement[] proofs = field.GetProperty("additionalProofs").EnumerateArray().ToArray();
            Assert.NotEmpty(proofs);
            foreach (JsonElement proof in proofs) VerifyTestReference(proof.GetString()!);
        }
    }

    private static void VerifyTestReference(string reference)
    {
        string[] parts = reference.Split('.', 2);
        Assert.Equal(2, parts.Length);
        Type type = typeof(NativeProcessDiagnosticContractTests).Assembly.GetType(typeof(NativeProcessDiagnosticContractTests).Namespace + "." + parts[0], throwOnError: true)!;
        MethodInfo? method = type.GetMethod(parts[1], BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(method);
        Assert.True(method.IsDefined(typeof(FactAttribute)) || method.IsDefined(typeof(TheoryAttribute)), reference);
    }
}
