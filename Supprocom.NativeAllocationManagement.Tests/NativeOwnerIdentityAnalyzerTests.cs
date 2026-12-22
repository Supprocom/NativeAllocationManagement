using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeOwnerIdentityAnalyzerTests
{
    [Fact]
    public async Task CanonicalImmutableIdentitiesRemainReadableAfterAuthorityEnds()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeMemoryBudget budget = new(16);
                    if (!budget.TryReserve<int>(1, out NativeMemoryReservation<int>? permission, out _)) return;
                    _ = permission.Value.Id;
                    NativeMemoryReservation<int> owner = NativeMemoryReservation<int>.Move(ref permission);
                    _ = owner.Id;
                    owner.Dispose();
                    _ = owner.Id;
                    using NativeWorkspace<int> workspace = new(preLease: 1);
                    workspace.Dispose();
                    _ = workspace.Id;
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Theory]
    [InlineData("workspace", "Length", "NAM1037")]
    [InlineData("workspace", "Capacity", "NAM1037")]
    public async Task IdentityExemptionDoesNotAuthorizeTerminalPayloadOrCapacity(
        string owner, string property, string expectedDiagnostic)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeWorkspace<int> workspace = new(preLease: 1);
                    workspace.Dispose();
                    _ = {{owner}}.Id;
                    _ = {{owner}}.{{property}};
                }
            }
            """);
        Assert.Contains(expectedDiagnostic, AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ReadingAnIdentityDoesNotAuthorizeAnOwnerAlias()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeWorkspace<int> workspace = new(preLease: 1);
                    NativeWorkspace<int> alias = workspace;
                    _ = alias.Id;
                }
            }
            """);
        Assert.Contains("NAM1036", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }
}
