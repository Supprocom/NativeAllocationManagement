using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

// A pattern local that binds the matched value, and the hidden copy of "using (lease)", are the same lease.
public sealed class PatternAliasAnalyzerTests
{
    [Theory]
    [InlineData("NAM1004", "if (lease is var b)\n{\nlease.Dispose();\n_ = b.Length; // site\n}")]
    [InlineData("NAM1004", "if (lease is { } b)\n{\nb.Dispose();\n_ = lease.Length; // site\n}")]
    [InlineData("NAM1004", "if (!(lease is { } b)) return;\nlease.Dispose();\n_ = b.Length; // site")]
    [InlineData("NAM1004", "if (lease is Pooled<int> b)\n{\nb.Dispose();\n_ = lease.Length; // site\n}")]
    [InlineData("NAM1004", "switch (lease)\n{\ncase var b:\nlease.Dispose();\n_ = b.Length; // site\nbreak;\n}")]
    [InlineData("NAM1004", "if (lease is var a && a is var c)\n{\nc.Dispose();\n_ = lease.Length; // site\n}")]
    [InlineData("NAM1004", "if (lease is var a && lease is var c)\n{\na.Dispose();\n_ = c.Length; // site\n}")]
    [InlineData("NAM1004", "lease.Dispose();\nfor (int i = 0; i < 2; i++)\n{\nif (lease is var b)\n{\n_ = b.Length; // site\n}\n}")]
    [InlineData("NAM1004", "using (lease)\n{\n}\n_ = lease.Length; // site")]
    public async Task UseAfterTheEndThroughEitherNameIsReported(string id, string body)
    {
        (ImmutableArray<Diagnostic> diagnostics, string[] lines) = await RunAsync(body).ConfigureAwait(true);
        Assert.True(
            diagnostics.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal)
                && lines[item.Location.GetLineSpan().StartLinePosition.Line].Contains("// site", StringComparison.Ordinal)),
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    [Theory]
    [InlineData("if (lease is { } b)\n{\nb.Dispose();\n}")]
    [InlineData("if (lease is var b)\n{\nb.Dispose();\n}")]
    [InlineData("using (lease)\n{\n_ = lease.Length;\n}")]
    [InlineData("if (lease is var b)\n{\n_ = b.Length;\n}\n_ = lease.Length;\nlease.Dispose();")]
    [InlineData("for (int i = 0; i < 2; i++)\n{\nif (lease is var b)\n{\n_ = b.Length;\n}\n}\nlease.Dispose();")]
    // An assigned pattern local holds a lease of its own: disposing that one leaves the first alive.
    [InlineData("if (lease is var b)\n{\nb = pool.Rent(1, static w => w.Fill(0));\nb.Dispose();\n_ = lease.Length;\n}\nlease.Dispose();")]
    [InlineData("if (lease is var b)\n{\n_ = b.Length;\n}\nlease.Dispose();\nlease = pool.Rent(1, static w => w.Fill(0));\n_ = lease.Length;\nlease.Dispose();")]
    [InlineData("lease.Dispose();\nfor (int i = 0; i < 2; i++)\n{\nlease = pool.Rent(1, static w => w.Fill(0));\nif (lease is var b)\n{\n_ = b.Length;\n}\nlease.Dispose();\n}")]
    public async Task CodeThatNeverUsesAnEndedLeaseStaysSilent(string body)
    {
        (ImmutableArray<Diagnostic> diagnostics, _) = await RunAsync(body).ConfigureAwait(true);
        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    [Theory]
    [InlineData("sealed class Owner : IDisposable\n{\nprivate readonly NativeWorkspace<int> _work = new(4);\npublic long Read() => _work is { } x ? x.Length : 0;\npublic void Dispose() => _work.Dispose();\n}")]
    [InlineData("static class Owner\n{\nstatic void Run()\n{\nusing NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? maybe = pool.RentTransferable(1, static writer => writer.Fill(1));\nif (maybe is { } t)\n{\nt.Dispose();\n}\nelse\n{\nmaybe?.Dispose();\n}\n}\n}")]
    public async Task ReadingOrEndingAFieldOrNullableThroughItsPatternStaysSilent(string type)
    {
        string source = "using System;\nusing Supprocom.NativeAllocationManagement;\n" + type + "\n";
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    private static async Task<(ImmutableArray<Diagnostic> Diagnostics, string[] Lines)> RunAsync(string body)
    {
        string source = "using System;\nusing Supprocom.NativeAllocationManagement;\nstatic class Sample\n{\nstatic void Run()\n{\n"
            + "using NativePool<int> pool = new();\nPooled<int> lease = pool.Rent(4, static w => w.Fill(0));\n"
            + body + "\n}\n}\n";
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        return (diagnostics, source.Split('\n'));
    }
}
