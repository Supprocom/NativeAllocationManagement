using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

// A pattern local that binds the matched value, and the hidden copy of "using (lease)", are the same lease.
[ParallelTests]
public sealed class PatternAliasAnalyzerTests
{
    [Theory]
    [InlineData("NAM1004", "if (lease is var b)\n{\nlease.Dispose();\n_ = b.AsSpan(); // site\n}")]
    [InlineData("NAM1004", "if (lease is { } b)\n{\nb.Dispose();\n_ = lease.AsSpan(); // site\n}")]
    [InlineData("NAM1004", "if (!(lease is { } b)) return;\nlease.Dispose();\n_ = b.AsSpan(); // site")]
    [InlineData("NAM1004", "if (lease is Pooled<int> b)\n{\nb.Dispose();\n_ = lease.AsSpan(); // site\n}")]
    [InlineData("NAM1004", "switch (lease)\n{\ncase var b:\nlease.Dispose();\n_ = b.AsSpan(); // site\nbreak;\n}")]
    [InlineData("NAM1004", "if (lease is var a && a is var c)\n{\nc.Dispose();\n_ = lease.AsSpan(); // site\n}")]
    [InlineData("NAM1004", "if (lease is var a && lease is var c)\n{\na.Dispose();\n_ = c.AsSpan(); // site\n}")]
    [InlineData("NAM1004", "lease.Dispose();\nfor (int i = 0; i < 2; i++)\n{\nif (lease is var b)\n{\n_ = b.AsSpan(); // site\n}\n}")]
    [InlineData("NAM1004", "using (lease)\n{\n}\n_ = lease.AsSpan(); // site")]
    [InlineData("NAM1051", "if (lease is var b)\n{\nSpan<int> s = b.AsSpan();\nlease.Dispose();\ns[0] = 1; // site\n}")]
    [InlineData("NAM1051", "if (lease is { } b)\n{\nSpan<int> s = lease.AsSpan();\nb.Dispose();\ns[0] = 1; // site\n}")]
    [InlineData("NAM1051", "if (lease is { } a && a is { } b)\n{\nSpan<int> s = b.AsSpan();\na.Dispose();\ns[0] = 1; // site\n}")]
    [InlineData("NAM1051", "if (lease is { } a && a is { } b)\n{\nSpan<int> s = lease.AsSpan();\nb.Dispose();\ns[0] = 1; // site\n}")]
    [InlineData("NAM1051", "if (lease is { } a && a is { } b)\n{\nSpan<int> s = b.AsSpan();\nlease.Dispose();\ns[0] = 1; // site\n}")]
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
    [InlineData("if (lease is { } a && a is { } b)\n{\nSpan<int> s = b.AsSpan();\ns[0] = 1;\nb.Dispose();\n}")]
    [InlineData("if (lease is var b)\n{\nb.Dispose();\n}")]
    [InlineData("using (lease)\n{\n_ = lease.AsSpan();\n}")]
    [InlineData("if (lease is var b)\n{\n_ = b.AsSpan();\n}\n_ = lease.AsSpan();\nlease.Dispose();")]
    [InlineData("for (int i = 0; i < 2; i++)\n{\nif (lease is var b)\n{\n_ = b.AsSpan();\n}\n}\nlease.Dispose();")]
    // An assigned pattern local holds a lease of its own: disposing that one leaves the first alive.
    [InlineData("if (lease is var b)\n{\nb = pool.Rent(1, 0);\nb.Dispose();\n_ = lease.AsSpan();\n}\nlease.Dispose();")]
    [InlineData("if (lease is var b)\n{\n_ = b.AsSpan();\n}\nlease.Dispose();\nlease = pool.Rent(1, 0);\n_ = lease.AsSpan();\nlease.Dispose();")]
    [InlineData("lease.Dispose();\nfor (int i = 0; i < 2; i++)\n{\nlease = pool.Rent(1, 0);\nif (lease is var b)\n{\n_ = b.AsSpan();\n}\nlease.Dispose();\n}")]
    public async Task CodeThatNeverUsesAnEndedLeaseStaysSilent(string body)
    {
        (ImmutableArray<Diagnostic> diagnostics, _) = await RunAsync(body).ConfigureAwait(true);
        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    [Theory]
    [InlineData("sealed class Owner : IDisposable\n{\nprivate readonly NativeWorkspace<int> _work = new(4);\npublic long Read() => _work is { } x ? x.Id : 0;\npublic void Dispose() => _work.Dispose();\n}")]
    [InlineData("static class Owner\n{\nstatic void Run()\n{\nusing NativeConcurrentPool<int> pool = new();\nNativeTransfer<int>? maybe = pool.RentTransferable(1, static writer => writer.Fill(1));\nif (maybe is { } t)\n{\nt.Dispose();\n}\n}\n}")]
    public async Task ReadingOrEndingAFieldOrNullableThroughItsPatternStaysSilent(string type)
    {
        string source = "using System;\nusing Supprocom.NativeAllocationManagement;\n" + type + "\n";
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    // The value is taken out through the pattern name, and the variable it came from is written before the use.
    [Theory]
    [InlineData("NativeTransfer<int>?", "_held = null;")]
    [InlineData("NativeWorkspace<int>?", "_held = null;")]
    [InlineData("NativeBuilder<int>?", "_held = null;")]
    public Task TakingAFieldOutThroughItsPatternStaysSilent(string type, string clear) => AssertTypeSilentAsync(
        "sealed class Owner\n{\nprivate " + type + " _held;\npublic void Take()\n{\nif (_held is { } taken)\n{\n"
        + clear + "\ntaken.Dispose();\n}\n}\n}");

    // Passing a workspace field by ref is itself refused (NAM1036); the taken value must add nothing to that.
    [Fact]
    public async Task ExchangingAFieldAwayAddsNothingAtTheTakenValue()
    {
        string source = "using System.Threading;\nusing Supprocom.NativeAllocationManagement;\nsealed class Owner\n{\n"
            + "private NativeWorkspace<int>? _held;\npublic void Take()\n{\nif (_held is { } taken)\n{\n"
            + "_ = Interlocked.Exchange(ref _held, null);\ntaken.Dispose(); // site\n}\n}\n}\n";
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        string[] lines = source.Split('\n');
        Assert.DoesNotContain(
            diagnostics,
            item => item.Id.StartsWith("NAM", StringComparison.Ordinal)
                && lines[item.Location.GetLineSpan().StartLinePosition.Line].Contains("// site", StringComparison.Ordinal));
    }

    [Fact]
    public Task TakingALocalTransferOutThroughItsPatternStaysSilent() => AssertTypeSilentAsync(
        "static class Owner\n{\nstatic void Run()\n{\nusing NativeConcurrentPool<int> pool = new();\n"
        + "NativeTransfer<int>? held = pool.RentTransferable(1, static writer => writer.Fill(1));\n"
        + "if (held is { } taken)\n{\nheld = null;\ntaken.Dispose();\n}\n}\n}");

    [Fact]
    public Task SelfAssigningATransferWithAPatternAliasInScopeStaysSilent() => AssertTypeSilentAsync(
        "static class Owner\n{\nstatic void Run()\n{\nusing NativeConcurrentPool<int> pool = new();\n"
        + "NativeTransfer<int> held = pool.RentTransferable(1, static writer => writer.Fill(1));\n"
        + "if (held is { } alias)\n{\nheld = held;\nheld.Dispose();\n}\n}\n}");

    [Fact]
    public async Task SelfAssigningATransferKeepsItsPatternAliasForUseAfterDispose()
    {
        string source = "using System;\nusing Supprocom.NativeAllocationManagement;\nstatic class Owner\n{\nstatic void Run()\n{\n"
            + "using NativeConcurrentPool<int> pool = new();\n"
            + "NativeTransfer<int> held = pool.RentTransferable(1, static writer => writer.Fill(1));\n"
            + "if (held is { } alias)\n{\nheld = held;\nalias.Dispose();\n_ = held.Length; // site\n}\n}\n}\n";
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        string[] lines = source.Split('\n');
        Assert.True(
            diagnostics.Any(item => string.Equals(item.Id, "NAM1022", StringComparison.Ordinal)
                && lines[item.Location.GetLineSpan().StartLinePosition.Line].Contains("// site", StringComparison.Ordinal)),
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    private static async Task AssertTypeSilentAsync(string type)
    {
        string source = "using System;\nusing System.Threading;\nusing Supprocom.NativeAllocationManagement;\n" + type + "\n";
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
