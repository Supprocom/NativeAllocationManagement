using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class AsyncScopeConfinementAnalyzerTests
{
    [Theory]
    [InlineData(
        """
        using NativePool<int> pool = new();
        await foreach (int value in Values())
        {
            _ = pool.ToString();
        }
        """)]
    [InlineData(
        """
        using NativePool<int> pool = new();
        await using (new Resource())
        {
        }
        """)]
    [InlineData(
        """
        using NativePool<int> pool = new();
        await using var resource = new Resource();
        """)]
    [InlineData(
        """
        NativePool<int> pool = new();
        {
            await using var resource = new Resource();
        }

        pool.Dispose();
        """)]
    public async Task ValueAliveAcrossAnAsynchronousScopeIsReported(string body) =>
        Assert.Contains("NAM1059", await DiagnosticsAsync(body), StringComparer.Ordinal);

    [Theory]
    [InlineData(
        """
        await foreach (int value in Values())
        {
            using NativePool<int> pool = new();
            _ = pool.ToString();
        }
        """)]
    [InlineData(
        """
        {
            using NativePool<int> pool = new();
            _ = pool.ToString();
        }

        await using var resource = new Resource();
        """)]
    [InlineData(
        """
        await using var resource = new Resource();
        using NativePool<int> pool = new();
        _ = pool.ToString();
        """)]
    [InlineData(
        """
        await using (new Resource())
        {
            using NativePool<int> pool = new();
            _ = pool.ToString();
        }
        """)]
    public async Task ValueEndedBeforeAnAsynchronousScopeSuspendsStaysSilent(string body) =>
        Assert.Empty(await DiagnosticsAsync(body));

    private static async Task<string[]> DiagnosticsAsync(string body)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static async Task RunAsync()
                {
                    {{body}}
                }

                private static async IAsyncEnumerable<int> Values()
                {
                    await Task.Yield();
                    yield return 1;
                }

                private sealed class Resource : IAsyncDisposable
                {
                    public ValueTask DisposeAsync() => default;
                }
            }
            """).ConfigureAwait(false);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
