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
                    NativeLayoutBuilder shape = new(1);
                    NativeLayoutField<int> field = shape.Add<int>(1);
                    NativeLayout layout = shape.Build();
                    NativeMemoryBudget budget = new(16);
                    if (!layout.TryReserve(budget, out NativeLayoutReservation? permission, out _)) return;
                    _ = permission.Value.Id;
                    NativeLayoutOwner owner = NativeLayoutReservation.Activate(ref permission, field,
                        static (writer, token) => writer.Region(token).Fill(1));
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
