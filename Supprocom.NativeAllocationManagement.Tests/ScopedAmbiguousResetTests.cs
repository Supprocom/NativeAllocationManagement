using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ScopedAmbiguousResetTests
{
    [Theory]
    [InlineData("arena.ReleaseLeasesToNativeMemory(); arena.RecycleScoped(); arena.Dispose();")]
    [InlineData("arena.ReleaseLeasesToNativeMemory(); { scoped ArenaLease<int> next = arena.ScratchScoped<int>(2, static writer => writer.Fill(2)); _ = next.Length; } arena.RecycleScoped(); arena.Dispose();")]
    public async Task ReleasingLeasesClearsScopedPendingAmbiguousFromEarlierBranch(string tail)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeArena arena = new();
                    if (condition)
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(2, static writer => writer.Fill(1));
                        _ = value.Length;
                    }

                    {{tail}}
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(static item => item.ToString())));
    }
}
