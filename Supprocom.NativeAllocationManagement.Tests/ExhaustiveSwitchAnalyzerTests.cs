using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ExhaustiveSwitchAnalyzerTests
{
    [Theory]
    [InlineData("if (n is var m) { _ = m; }")]
    [InlineData("if (n is { } k) { _ = k; }")]
    [InlineData("if (n is > 0 and var m) { _ = m; }")]
    [InlineData("_ = n switch { > 0 and var len => len, _ => 0 };")]
    [InlineData("if (lease.Length > 0) { }")]
    [InlineData("if (n is var m && n is { } k) { _ = m + k; } _ = n switch { > 0 and var len => len, _ => 0 };")]
    public async Task PatternsAndExhaustiveSwitchesDoNotChangeALeaseLifetime(string statements)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(PatternSource(statements)).ConfigureAwait(true);

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.ToString())));
    }

    [Fact]
    public async Task NonExhaustiveSwitchExpressionBeforeDisposeStillReportsTheLease()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            PatternSource("_ = n switch { > 0 => 1 };")).ConfigureAwait(true);

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Contains("NAM1003", StringComparer.Ordinal),
            string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.ToString())));
    }

    private static string PatternSource(string statements) =>
        $$"""
        using Supprocom.NativeAllocationManagement;

        public static class Sample
        {
            public static void Run()
            {
                NativeConcurrentPool<int> pool = new();
                ConcurrentPooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));
                int n = lease.Length;
                {{statements}}
                lease.Dispose();
                pool.Dispose();
            }
        }
        """;
}
