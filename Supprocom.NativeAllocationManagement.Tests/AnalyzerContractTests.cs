using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Supprocom.NativeAllocationManagement.Analyzers;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class AnalyzerContractTests
{
    [Fact]
    public async Task ScopedPoolAndLeaseHaveNoOwnershipDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(4, static writer => writer.Fill(default!));
                    values.Access(static span => Fill(span));
                }

                private static void Fill(scoped Span<int> span)
                {
                    span[0] = 1;
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task ScopedPoolAndLeaseStatementFormsHaveNoOwnershipDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using (NativeConcurrentPool<int> pool = new())
                    {
                        using (ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!)))
                        {
                            values[0] = 1;
                        }
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task ReturnedHandleUseIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> oldValues = pool.Rent(1, static writer => writer.Fill(default!));
                    pool.ReturnMemoryToNativeMemory();
                    _ = oldValues.Length;
                    pool.LeaseFromMemory();
                    ConcurrentPooled<int> currentValues = pool.Rent(1, static writer => writer.Fill(default!));
                    _ = currentValues.Length;
                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1004", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task DiagnosticsCarryStructuredSourceAndProvenanceFacts()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> stale = pool.Rent(1, static writer => writer.Fill(default!));
                    pool.ReturnMemoryToNativeMemory();
                    _ = stale.Length;
                }
            }
            """);

        Diagnostic diagnostic = diagnostics.First(item => string.Equals(item.Id, "NAM1004", StringComparison.Ordinal));
        Assert.Equal("NAM1004", diagnostic.Properties["NAM.DiagnosticId"]);
        Assert.Contains("stale", diagnostic.Properties["NAM.Provenance"]!, StringComparison.Ordinal);
        Assert.Equal(diagnostic.Properties["NAM.Provenance"], diagnostic.Properties["NAM.ProvenancePath"]);
        Assert.NotEmpty(diagnostic.Properties["NAM.Operation"]!);
        Assert.Equal("NAM1004", diagnostic.Properties["NAM.OperationId"]);
        Assert.Contains(":", diagnostic.Properties["NAM.Source"]!, StringComparison.Ordinal);
        Assert.NotEmpty(diagnostic.Properties["NAM.SourceFile"]!);
        Assert.NotEmpty(diagnostic.Properties["NAM.SourceLine"]!);
        Assert.NotEmpty(diagnostic.Properties["NAM.SourceColumn"]!);
    }

    [Fact]
    public async Task AliasUnknownCallAndLifetimeEscapeAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    ConcurrentPooled<int> alias = values;
                    Consume(values);
                }

                private static void Consume(ConcurrentPooled<int> values)
                {
                    _ = values.Length;
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1002", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1016", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1003", ids, StringComparer.Ordinal);
    }

    [Fact]
    public Task UsingOverExistingLeaseReportsTheHiddenCopy() => AssertSiteIdAsync("NAM1002", "using (lease) // site\n{\n}");

    [Fact]
    public Task UsingOverExistingLeaseExplainsTheStaleHandle() => AssertSiteMessageAsync(
        "Owner-derived value 'lease' is disposed through a hidden copy made by this using statement, and 'lease' stays in scope after it as a stale handle. Declare the value in the using statement (using var lease = ...) or call lease.Dispose().",
        "using (lease) // site\n{\n}");

    [Fact]
    public Task LeaseUseAfterUsingOverExistingLeaseIsReportedAsDisposed() =>
        AssertSiteIdAsync("NAM1004", "using (lease)\n{\n}\n_ = lease.Capacity; // site");

    [Fact]
    public Task IsVarPatternOverLeaseReportsTheCopy() =>
        AssertSiteIdAsync("NAM1002", "if (lease is var alias) // site\n{\n_ = alias.Length;\n}");

    [Fact]
    public Task IsPropertyPatternVariableOverLeaseReportsTheCopy() =>
        AssertSiteIdAsync("NAM1002", "if (lease is { } alias) // site\n{\n_ = alias.Length;\n}");

    [Fact]
    public Task SwitchExpressionArmVariableOverLeaseReportsTheCopy() =>
        AssertSiteIdAsync("NAM1002", "_ = lease switch { var alias => alias.Length }; // site");

    [Fact]
    public Task ReadsAndPatternsOnNonOwnerValuesStaySilent() => AssertSilentAsync(
        "if (lease.Length > 0)\n{\n}\nint n = lease.Length;\nif (n is var m && n is { } k)\n{\n_ = m + k;\n}\n"
        + "_ = lease.Length switch { > 0 and var len => len, _ => 0 };");

    // Discriminates the earlier NAM1003: patterns on non-owner values in the lease's own method, every switch
    // exhaustive (no implicit throw path). A NAM1003 here would be an analyzer false positive, not a test bug.
    [Fact]
    public Task PatternsOnNonOwnerValuesBesideALeaseStaySilent() => AssertSilentAsync(
        "int n = lease.Length;\nif (n is var m && n is { } k)\n{\n_ = m + k;\n}\n_ = n switch { > 0 and var len => len, _ => 0 };");

    [Fact]
    public Task NestedPropertyPatternVariableOverLeaseFieldReportsTheCopy() => AssertSiteIdAsync(
        "NAM1002",
        "Holder holder = new() { Lease = lease };\nif (holder is { Lease: var alias }) // site\n{\n_ = alias.Length;\n}",
        Holder);

    [Fact]
    public Task PositionalPatternVariableOfLeaseReportsTheCopy() => AssertSiteMessageAsync(
        "Owner-derived value 'holder' cannot be copied to 'alias'.",
        "Holder holder = new() { Lease = lease };\nif (holder is (var alias, _)) // site\n{\n_ = alias.Length;\n}",
        Holder);

    [Fact]
    public async Task PositionalPatternVariableOfMetadataDeconstructReportsTheCopy()
    {
        const string library =
            "using Supprocom.NativeAllocationManagement;\npublic ref struct MetaHolder { public void Deconstruct(out ConcurrentPooled<int> lease, out int tag) { lease = default; tag = 0; } }";
        const string source =
            "using System;\nstatic class Sample\n{\nstatic void Run()\n{\nMetaHolder holder = new();\nif (holder is (var alias, _)) // site\n{\n_ = alias.Length;\n}\n}\n}\n";
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source, treatWarningsAsErrors: true, librarySource: library);
        Assert.True(
            diagnostics.Any(item => string.Equals(item.Id, "NAM1002", StringComparison.Ordinal)
                && item.Location.GetLineSpan().StartLinePosition.Line == 6),
            string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    [Fact]
    public Task ListPatternVariableOfLeaseReportsTheCopy() => AssertSiteMessageAsync(
        "Owner-derived value 'bag' cannot be copied to 'alias'.",
        "Bag bag = new();\nif (bag is [var alias]) // site\n{\n_ = alias.Length;\n}",
        "ref struct Bag { public int Length => 1; public ConcurrentPooled<int> this[int index] => default; }");

    [Fact]
    public Task SwitchStatementCaseVariableOverLeaseReportsTheCopy() => AssertSiteIdAsync(
        "NAM1002",
        "switch (lease)\n{\ncase var alias when alias.Length > 0: // site\n_ = alias.Length;\nbreak;\n}");

    [Fact]
    public Task FieldCopyOutOfRefStructHoldingLeaseReportsTheCopy() => AssertSiteIdAsync(
        "NAM1002",
        "Holder holder = new() { Lease = lease };\nvar alias = holder.Lease; // site\n_ = alias.Length;",
        Holder);

    [Fact]
    public Task PropertyAndPositionalPatternsOnNonOwnerValuesStaySilent() => AssertSilentAsync(
        "Plain plain = new(3, 4);\nif (plain is { X: var x } && plain is (var a, _))\n{\n_ = x + a;\n}\n"
        + "switch (plain.X)\n{\ncase var v when v > 0:\n_ = v;\nbreak;\n}",
        "readonly record struct Plain(int X, int Y);");

    private const string Holder =
        "ref struct Holder { public ConcurrentPooled<int> Lease; public void Deconstruct(out ConcurrentPooled<int> lease, out int tag) { lease = Lease; tag = 0; } }";

    // Each helper wraps the body in a method that rents one lease. Every failure message carries all diagnostics,
    // compiler errors and analyzer exceptions (AD0001) included, so a failing run shows its own cause.
    private static async Task AssertSiteIdAsync(string id, string body, string members = "")
    {
        (Diagnostic[] site, string all) = await SiteDiagnosticsAsync(body, members, allLines: false).ConfigureAwait(false);
        Assert.True(site.Any(item => string.Equals(item.Id, id, StringComparison.Ordinal)), all);
    }

    private static async Task AssertSiteMessageAsync(string message, string body, string members = "")
    {
        (Diagnostic[] site, string all) = await SiteDiagnosticsAsync(body, members, allLines: false).ConfigureAwait(false);
        Assert.True(
            site.Any(item => item.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains(message, StringComparison.Ordinal)),
            all);
    }

    private static async Task AssertSilentAsync(string body, string members = "")
    {
        (Diagnostic[] nam, string all) = await SiteDiagnosticsAsync(body, members, allLines: true).ConfigureAwait(false);
        Assert.True(nam.Length == 0, all);
    }

    private static async Task<(Diagnostic[] Site, string All)> SiteDiagnosticsAsync(string body, string members, bool allLines)
    {
        string source = string.Concat(
            "using System;\nusing Supprocom.NativeAllocationManagement;\nstatic class Sample\n{\n",
            members,
            "\nstatic void Run()\n{\n",
            "NativeConcurrentPool<int> pool = new();\nConcurrentPooled<int> lease = pool.Rent(4, static w => w.Fill(0));\n",
            body,
            "\nlease.Dispose();\npool.Dispose();\n}\n}\n");
        string[] lines = source.Split('\n');
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source, treatWarningsAsErrors: true).ConfigureAwait(false);
        Diagnostic[] site = diagnostics
            .Where(item => item.Id.StartsWith("NAM", StringComparison.Ordinal)
                && (allLines || lines[item.Location.GetLineSpan().StartLinePosition.Line].Contains("// site", StringComparison.Ordinal)))
            .ToArray();
        return (site, "All diagnostics:\n" + string.Join('\n', diagnostics.Select(item => item.ToString())));
    }

    [Fact]
    public async Task RegionRequiresUsingAndAcceptsNestedRegions()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeRegion unscoped = new();
                    Local<int> first = unscoped.Lease<int>(1, static writer => writer.Fill(default!));
                    unscoped.Dispose();
                    {
                        NativeRegion naked = new();
                        Local<int> nakedValue = naked.Lease<int>(1, static writer => writer.Fill(default!));
                        naked.Dispose();
                    }
                    using (NativeRegion outer = new())
                    {
                        using (NativeRegion inner = new())
                        {
                            Local<int> second = outer.Lease<int>(1, static writer => writer.Fill(default!));
                            _ = second.Length;
                        }
                    }
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1010", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RegionUsingStatementMustHaveABracedBody()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using (NativeRegion region = new())
                        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1012", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RegionParametersAndFactoryReturnsAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static NativeRegion Create() => new();

                public static NativeRegion Alias(NativeRegion region)
                {
                    NativeRegion alias = region;
                    return alias;
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1006", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1001", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RegionOrdinaryLocalInTryFinallyIsStillRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeRegion region = new();
                    try
                    {
                        Local<int> value = region.Lease<int>(1, static writer => writer.Fill(default!));
                        value.Access(static values => values[0] = 1);
                    }
                    finally
                    {
                        region.Dispose();
                    }
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1012", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task BorrowedCallbackCannotReturnItsPool()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Access(span => pool.ReturnMemoryToNativeMemory());
                }
            }
            """);

        Assert.Contains("NAM1007", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task GarbageCollectorReturnWarnsForEveryLivePoolHandle()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> first = pool.Rent(1, static writer => writer.Fill(default!));
                    ConcurrentPooled<int> second = pool.Rent(1, static writer => writer.Fill(default!));
                    pool.ReturnMemoryToGarbageCollector();
                    pool.Dispose();
                }
            }
            """);

        Diagnostic[] warnings = diagnostics
            .Where(diagnostic => string.Equals(diagnostic.Id, "NAM1017", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
        Assert.Equal(
            ["pool -> first", "pool -> second"],
            warnings
                .Select(diagnostic => diagnostic.Properties["NAM.Provenance"] ?? string.Empty)
                .OrderBy(provenance => provenance, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task GarbageCollectorReturnInsideBorrowWarnsWithBorrowProvenance()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Access(_ => pool.ReturnMemoryToGarbageCollector());
                    pool.Dispose();
                }
            }
            """);

        Diagnostic warning = SingleExpected(
            diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "NAM1017", StringComparison.Ordinal)));
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("pool -> values -> scoped callback", warning.Properties["NAM.Provenance"]);
        Assert.DoesNotContain("NAM1007", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task GenerationReturnPoliciesShareTheSameLivenessMatrix()
    {
        (string Name, string Source, string[] Provenance)[] cases =
        [
            (
                "one-root",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        pool.ReturnMemoryToNativeMemory();
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value"]),
            (
                "multiple-roots",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> first = pool.Rent(1, static writer => writer.Fill(default!));
                        ConcurrentPooled<int> second = pool.Rent(1, static writer => writer.Fill(default!));
                        pool.ReturnMemoryToNativeMemory();
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> first", "pool -> second"]),
            (
                "access-borrow",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        value.Access(_ => pool.ReturnMemoryToNativeMemory());
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value -> scoped callback"]),
            (
                "read-borrow",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        _ = value.Read(_ => { pool.ReturnMemoryToNativeMemory(); return 0; });
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value -> scoped callback"]),
            (
                "copied-alias",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        ConcurrentPooled<int> alias = value;
                        pool.ReturnMemoryToNativeMemory();
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value", "pool -> value -> alias"]),
            (
                "unknown-retention",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        Consume(value);
                        pool.ReturnMemoryToNativeMemory();
                        pool.Dispose();
                    }

                    private static void Consume(ConcurrentPooled<int> value) { }
                }
                """,
                ["pool -> value", "pool -> value -> void Sample.Consume(ConcurrentPooled<int> value)"]),
            (
                "ended-root",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        value.Dispose();
                        pool.ReturnMemoryToNativeMemory();
                        pool.Dispose();
                    }
                }
                """,
                []),
            (
                "no-roots",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        pool.ReturnMemoryToNativeMemory();
                        pool.LeaseFromMemory();
                        pool.Dispose();
                    }
                }
                """,
                []),
            (
                "both-branches",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run(bool condition)
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        if (condition)
                        {
                            pool.ReturnMemoryToNativeMemory();
                        }
                        else
                        {
                            pool.ReturnMemoryToNativeMemory();
                        }
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value", "pool -> value"]),
            (
                "loop-generations",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run(int iterations)
                    {
                        NativeConcurrentPool<int> pool = new();
                        for (int index = 0; index < iterations; index++)
                        {
                            ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                            pool.ReturnMemoryToNativeMemory();
                            pool.LeaseFromMemory();
                        }
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> value"]),
            (
                "helper-return",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        ReturnPool(pool);
                        pool.Dispose();
                    }

                    private static void ReturnPool(NativeConcurrentPool<int> pool)
                        => pool.ReturnMemoryToNativeMemory();
                }
                """,
                ["pool -> value"]),
            (
                "re-leased-generation",
                """
                using Supprocom.NativeAllocationManagement;
                public static class Sample
                {
                    public static void Run()
                    {
                        NativeConcurrentPool<int> pool = new();
                        ConcurrentPooled<int> oldValue = pool.Rent(1, static writer => writer.Fill(default!));
                        pool.ReturnMemoryToNativeMemory();
                        pool.LeaseFromMemory();
                        ConcurrentPooled<int> currentValue = pool.Rent(1, static writer => writer.Fill(default!));
                        currentValue.Dispose();
                        pool.Dispose();
                    }
                }
                """,
                ["pool -> oldValue"])
        ];

        foreach ((string name, string source, string[] provenance) in cases)
        {
            ImmutableArray<Diagnostic> nativeDiagnostics = await AnalyzeAsync(source);
            ImmutableArray<Diagnostic> garbageCollectorDiagnostics = await AnalyzeAsync(
                source.Replace("ReturnMemoryToNativeMemory", "ReturnMemoryToGarbageCollector", StringComparison.Ordinal));

            Diagnostic[] nativeLiveness = nativeDiagnostics
                .Where(diagnostic => string.Equals(diagnostic.Id, "NAM1007", StringComparison.Ordinal))
                .ToArray();
            Diagnostic[] garbageCollectorLiveness = garbageCollectorDiagnostics
                .Where(diagnostic => string.Equals(diagnostic.Id, "NAM1017", StringComparison.Ordinal))
                .ToArray();

            Assert.Equal(
                provenance.OrderBy(path => path, StringComparer.Ordinal),
                nativeLiveness
                    .Select(diagnostic => diagnostic.Properties["NAM.Provenance"] ?? string.Empty)
                    .OrderBy(path => path, StringComparer.Ordinal));
            Assert.Equal(
                provenance.OrderBy(path => path, StringComparer.Ordinal),
                garbageCollectorLiveness
                    .Select(diagnostic => diagnostic.Properties["NAM.Provenance"] ?? string.Empty)
                    .OrderBy(path => path, StringComparer.Ordinal));
            Assert.All(nativeLiveness, diagnostic => Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity));
            Assert.All(garbageCollectorLiveness, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));
            Assert.DoesNotContain("NAM1017", NativeDiagnostics(nativeDiagnostics), StringComparer.Ordinal);
            Assert.DoesNotContain("NAM1007", NativeDiagnostics(garbageCollectorDiagnostics), StringComparer.Ordinal);

            if (provenance.Length != garbageCollectorLiveness.Length)
            {
                throw new Xunit.Sdk.XunitException($"Generation return case '{name}' produced mismatched liveness counts.");
            }
        }
    }

    [Fact]
    public async Task ScopedPoolCannotUseExplicitLifecycleOrLeaseAfterReturn()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    pool.ReturnMemoryToGarbageCollector();
                    pool.LeaseFromMemory();
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1005", ids, StringComparer.Ordinal);
        Assert.Equal(2, ids.Count(id => string.Equals(id, "NAM1005", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DeterministicFieldRequiresAnExplicitDisposePath()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public sealed class Sample
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            }
            """);

        Assert.Contains("NAM1015", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task DeterministicFieldWithAnEffectiveDisposePathIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            using System;

            public sealed class Sample : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                public void Dispose()
                {
                    _pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task AwaitCannotCrossAnActiveLease()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static async Task Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    await Task.Yield();
                    _ = values.Length;
                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1011", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task BranchesMayReturnTheSameGenerationExactlyOnce()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new();
                    if (condition)
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }
                    else
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }

                    pool.LeaseFromMemory();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Dispose();
                    pool.Dispose();

                }
            }
            """);

        Assert.DoesNotContain("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task LoopStateUsesTheLeastPermissivePostLoopFact()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new();
                    while (condition)
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }

                    _ = pool.Rent(1, static writer => writer.Fill(default!));
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FinallyDisposesAHandleOnEveryExceptionalPath()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    try
                    {
                        values[0] = 1;
                    }
                    finally
                    {
                        values.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task TupleAndLocalFunctionEscapesAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    var tuple = (values, 1);

                    void ReadLater()
                    {
                        _ = values.Length;
                    }

                    ReadLater();
                    values.Dispose();
                    pool.Dispose();
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1013", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RegionLocalsCannotBeUsedOutsideTheirRegion()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    Local<int> value;
                    using (NativeRegion region = new())
                    {
                        value = region.Lease<int>(1, static writer => writer.Fill(default!));
                    }

                    _ = value.Length;
                }
            }
            """);

        Assert.Contains("NAM1012", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ExplicitRegionUsingStatementIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

                public static void Run()
                {
                    using (NativeRegion region = new())
                    {
                        Local<int> value = region.Lease<int>(1, static writer => writer.Fill(default!));
                        value.Access(static values => values[0] = 42);
                    }
                }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task DelayedPoolAndActiveRegionAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new(doNotLeaseOnDeclaration: true);
                    pool.LeaseFromMemory();
                    using ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));

                    using (NativeRegion region = new())
                    {
                        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
                        int source = values[0];
                        _ = local.Process(
                            source,
                            static (localValues, value) =>
                            {
                                localValues[0] = value;
                                return value;
                            });
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task UnleasedPoolRejectsUseBeforeActivation()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new(doNotLeaseOnDeclaration: true);
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    pool.Dispose();

                    using (NativeRegion region = new())
                    {
                        Local<int> local = region.Lease<int>(1, static writer => writer.Fill(default!));
                        _ = local.Length;
                    }
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        SingleExpected(ids, id => string.Equals(id, "NAM1009", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AmbiguousDelayedActivationRemainsUnsafe()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool activate)
                {
                    NativeConcurrentPool<int> pool = new(doNotLeaseOnDeclaration: true);
                    if (activate)
                    {
                        pool.LeaseFromMemory();
                    }

                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Dispose();
                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task TopLevelRegionUsingDeclarationIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            using NativeRegion region = new();
            Local<int> value = region.Lease<int>(1, static writer => writer.Fill(default!));
            value.Access(static values => values[0] = 42);
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.DoesNotContain("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1012", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task BlockRegionUsingDeclarationIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeRegion region = new();
                    Local<int> value = region.Lease<int>(1, static writer => writer.Fill(default!));
                    value.Access(static values => values[0] = 42);
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.DoesNotContain("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1012", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task RegionUsingDeclarationsDoNotCreateNestedRegionDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            using NativeRegion outer = new();
            using NativeRegion inner = new();
            Local<int> value = outer.Lease<int>(1, static writer => writer.Fill(default!));
            value.Access(static values => values[0] = 42);
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.DoesNotContain("NAM1006", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1010", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1012", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task SequentialRegionStatementsAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using (NativeRegion first = new())
                    {
                        Local<int> value = first.Lease<int>(1, static writer => writer.Fill(default!));
                        value.Access(static values => values[0] = 1);
                    }

                    using (NativeRegion second = new())
                    {
                        Local<int> value = second.Lease<int>(1, static writer => writer.Fill(default!));
                        value.Access(static values => values[0] = 2);
                    }
                }
            }
            """);

        Assert.DoesNotContain("NAM1010", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task SourceVisibleLifecycleHelpersCarryOwnerEffects()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ReturnPool(pool);
                    pool.LeaseFromMemory();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Dispose();
                    pool.Dispose();

                }

                private static void ReturnPool(NativeConcurrentPool<int> pool)
                {
                    pool.ReturnMemoryToNativeMemory();
                }
            }
            """);

        Assert.DoesNotContain("NAM1001", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task EarlyReturnCannotAbandonAnActiveNativeValue()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        return;
                    }

                    values.Dispose();
                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FinallyCleanupMakesAnEarlyReturnValid()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    try
                    {
                        if (condition)
                        {
                            return;
                        }

                        values[0] = 1;
                    }
                    finally
                    {
                        values.Dispose();
                        pool.Dispose();
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task YieldCannotCrossAnActiveLease()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System.Collections.Generic;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static IEnumerable<int> Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    yield return 1;
                    values.Dispose();
                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1011", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task EveryPostReturnHandleOperationIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> stale = pool.Rent(2, static writer => writer.Fill(default!));
                    pool.ReturnMemoryToNativeMemory();
                    _ = stale.Length;
                    _ = stale.Capacity;
                    stale.Clear();
                    stale.CopyFrom(new int[2]);
                    stale.CopyTo(new int[2]);
                    stale.Access(static _ => { });
                    _ = stale.Read(static span => span[0]);
                    int state = 0;
                    _ = stale.Process(
                        1,
                        in state,
                        static (span, current) =>
                            span[0] + current);
                    stale.Dispose();
                    pool.Dispose();
                }
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics).Count(id => string.Equals(id, "NAM1004", StringComparison.Ordinal)) >= 9,
            string.Join(", ", NativeDiagnostics(diagnostics)));
    }

    [Fact]
    public async Task ExpressionAndExceptionalExitsRemainChecked()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static ConcurrentPooled<int> ReturnHandle(NativeConcurrentPool<int> pool) => pool.Rent(1, static writer => writer.Fill(default!));

                public static void ReturnInsideTry(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    try
                    {
                        if (condition)
                        {
                            return;
                        }

                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                        return;
                    }
                    finally
                    {
                        if (condition)
                        {
                            value.Dispose();
                            pool.Dispose();
                        }
                    }
                }

                public static void ThrowWithoutCleanup()
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    throw new InvalidOperationException();
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1013", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1003", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task OneBranchOnlyOwnerReturnRemainsAmbiguous()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    if (condition)
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }

                    pool.LeaseFromMemory();
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task OneBranchOnlyLeaseDisposalRemainsAmbiguous()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        values.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ZeroOneManyLoopIterationsRemainConservative()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int attempts)
                {
                    NativeConcurrentPool<int> pool = new();
                    for (int index = 0; index < attempts; index++)
                    {
                        if (index == 0)
                        {
                            continue;
                        }

                        pool.ReturnMemoryToNativeMemory();
                        if (index == 2)
                        {
                            break;
                        }
                    }

                    pool.LeaseFromMemory();
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task BalancedReusablePoolGenerationLoopAcceptsZeroOneAndManyIterations()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int iterations)
                {
                    NativeConcurrentPool<int> pool = new();
                    for (int index = 0; index < iterations; index++)
                    {
                        pool.ReturnMemoryToNativeMemory();
                        pool.LeaseFromMemory();
                        ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                        values.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task BalancedReusablePoolLoopAcceptsBothReturnPoliciesOnEveryCycle()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int iterations, bool native)
                {
                    NativeConcurrentPool<int> pool = new();
                    for (int index = 0; index < iterations; index++)
                    {
                        if (native)
                        {
                            pool.ReturnMemoryToNativeMemory();
                        }
                        else
                        {
                            pool.ReturnMemoryToGarbageCollector();
                        }

                        pool.LeaseFromMemory();
                        ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                        values.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task BalancedReusablePoolRetryGotoAcceptsEveryCompletedCycle()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int iterations)
                {
                    NativeConcurrentPool<int> pool = new();
                    int completed = 0;
                Retry:
                    if (completed == iterations)
                    {
                        goto Done;
                    }

                    completed++;
                    pool.ReturnMemoryToNativeMemory();
                    pool.LeaseFromMemory();
                    goto Retry;

                Done:
                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task HandleRetainedFromAnEarlierGenerationRemainsStaleAfterBalancedCycles()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int iterations)
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> stale = pool.Rent(1, static writer => writer.Fill(default!));
                    for (int index = 0; index < iterations; index++)
                    {
                        pool.ReturnMemoryToNativeMemory();
                        pool.LeaseFromMemory();
                        _ = stale.Length;
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1004", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task NestedDefaultGcRootAbandonedReportsLifetimeEscape()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task NestedRootFollowedOnlyByOwnerDisposeReportsTheRoot()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    }

                    pool.Dispose();
                }
            }
            """);

        Diagnostic[] lifetimeDiagnostics = diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "NAM1003", StringComparison.Ordinal)).ToArray();
        SingleExpected(lifetimeDiagnostics);
        Assert.Contains("value", lifetimeDiagnostics[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedRootExplicitlyDisposedIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        value.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task NestedRootEndedByWholeGenerationReturnReportsNativeMemoryReturnLiveness()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        pool.ReturnMemoryToNativeMemory();
                    }

                    pool.LeaseFromMemory();
                    pool.Dispose();
                }
            }
            """);

        Diagnostic diagnostic = SingleExpected(
            diagnostics.Where(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("pool -> value", diagnostic.Properties["NAM.Provenance"]);
    }

    [Fact]
    public async Task LoopLocalDisposedRootIsAcceptedForZeroOneAndManyIterations()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int iterations)
                {
                    NativeConcurrentPool<int> pool = new();
                    for (int index = 0; index < iterations; index++)
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        value.Dispose();
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task ActiveRootsLeavingSwitchBreakAndContinueEdgesAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int value, bool continueLoop)
                {
                    NativeConcurrentPool<int> pool = new();
                    while (continueLoop)
                    {
                        switch (value)
                        {
                            case 1:
                                ConcurrentPooled<int> switched = pool.Rent(1, static writer => writer.Fill(default!));
                                break;
                            default:
                                ConcurrentPooled<int> continued = pool.Rent(1, static writer => writer.Fill(default!));
                                continue;
                        }

                        break;
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.True(NativeDiagnostics(diagnostics).Count(id => string.Equals(id, "NAM1003", StringComparison.Ordinal)) >= 2);
    }

    [Fact]
    public async Task ActiveRootsLeavingGotoFallthroughReturnAndExceptionEdgesAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void GotoPath()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        goto Done;
                    }

                Done:
                    pool.Dispose();
                }

                public static int ReturnPath()
                {
                    NativeConcurrentPool<int> pool = new();
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        return 42;
                    }
                }

                public static void ExceptionPath()
                {
                    NativeConcurrentPool<int> pool = new();
                    try
                    {
                        ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    pool.Dispose();
                }
            }
            """);

        Assert.True(NativeDiagnostics(diagnostics).Count(id => string.Equals(id, "NAM1003", StringComparison.Ordinal)) >= 3);
    }

    [Fact]
    public async Task SwitchWithoutDefaultAndExceptionalExitRemainConservative()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(int value)
                {
                    NativeConcurrentPool<int> pool = new();
                    switch (value)
                    {
                        case 1:
                            pool.ReturnMemoryToNativeMemory();
                            break;
                    }

                    try
                    {
                        pool.ReturnMemoryToGarbageCollector();
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    pool.LeaseFromMemory();
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task GotoAndRetryPathsRemainConservative()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition, bool shouldReturn)
                {
                    NativeConcurrentPool<int> pool = new();
                Retry:
                    if (condition)
                    {
                        condition = false;
                        goto Retry;
                    }

                    if (shouldReturn)
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }

                    pool.LeaseFromMemory();
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task GotoCanSkipCleanupAndMustNotSuppressExitDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        goto Done;
                    }

                    value.Dispose();
                    pool.Dispose();
                Done:
                    _ = value.Length;
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        Assert.Contains("NAM1004", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ValueReturnsReportActiveOwnershipAtEveryExit()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static int Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        return 42;
                    }

                    return 7;
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task UnrelatedUsingBodiesDoNotCreateAutomaticCleanupScopes()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class DisposableThing : IDisposable
            {
                public void Dispose() { }
            }

            public static class Sample
            {
                public static void Run()
                {
                    using (new DisposableThing())
                    {
                        NativeRegion region = new();
                        NativeConcurrentPool<int> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                        ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    }
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1006", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1003", ids, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1005", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ConditionalAndDeferredLifecycleHelpersRemainUnknown()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new();
                    ConditionalReturn(pool, condition);
                    Action deferred = () => pool.ReturnMemoryToNativeMemory();
                    deferred();
                    pool.LeaseFromMemory();
                }

                private static void ConditionalReturn(NativeConcurrentPool<int> pool, bool condition)
                {
                    if (condition)
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task MultipleTransitionAndTryHelpersRemainUnknown()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    Multiple(pool);
                    TryReturn(pool);
                    pool.LeaseFromMemory();
                }

                private static void Multiple(NativeConcurrentPool<int> pool)
                {
                    pool.ReturnMemoryToNativeMemory();
                    pool.ReturnMemoryToGarbageCollector();
                }

                private static void TryReturn(NativeConcurrentPool<int> pool)
                {
                    try
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }
                    finally
                    {
                    }
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FieldProofRejectsTextOnlyConditionalAndDeferredDisposal()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Sample : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                public void Dispose()
                {
                    Console.WriteLine(nameof(_pool));
                    if (DateTime.UtcNow.Ticks == 0)
                    {
                        _pool.Dispose();
                    }

                    Action deferred = () => _pool.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1015", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FieldProofAcceptsDelegatedAndExplicitInterfaceDisposal()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Delegated : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                public void Dispose() => Release();
                private void Release() => _pool.Dispose();
            }

            public sealed class Explicit : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                void IDisposable.Dispose() => _pool.Dispose();
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task HelperWithUnconditionalTryFinallyLifecycleIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ReturnPool(pool);
                    pool.LeaseFromMemory();
                    ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    value.Dispose();
                    pool.Dispose();
                }

                private static void ReturnPool(NativeConcurrentPool<int> pool)
                {
                    try
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }
                    finally
                    {
                    }
                }
            }
            """);

        Assert.DoesNotContain("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task NestedAndPostTransitionEarlyReturnHelpersAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ReturnOuter(pool);
                    pool.LeaseFromMemory();
                    ConcurrentPooled<int> values = pool.Rent(1, static writer => writer.Fill(default!));
                    values.Dispose();
                    pool.Dispose();

                    NativeConcurrentPool<int> second = new();
                    ReturnThenMaybeExit(second, condition: true);
                    second.LeaseFromMemory();
                    ConcurrentPooled<int> secondValues = second.Rent(1, static writer => writer.Fill(default!));
                    secondValues.Dispose();
                    second.Dispose();
                }

                private static void ReturnOuter(NativeConcurrentPool<int> pool)
                    => ReturnInner(pool);

                private static void ReturnInner(NativeConcurrentPool<int> pool)
                    => pool.ReturnMemoryToNativeMemory();

                private static void ReturnThenMaybeExit(NativeConcurrentPool<int> pool, bool condition)
                {
                    pool.ReturnMemoryToNativeMemory();
                    if (condition)
                    {
                        return;
                    }
                }
            }
            """);

        Assert.DoesNotContain("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task HelperWithAnEarlyReturnOrNormalCatchIsUnknown()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeConcurrentPool<int> pool = new();
                    ReturnMaybe(pool, condition);
                    ReturnWithCatch(pool);
                    pool.LeaseFromMemory();
                }

                private static void ReturnMaybe(NativeConcurrentPool<int> pool, bool condition)
                {
                    if (condition)
                    {
                        return;
                    }

                    pool.ReturnMemoryToNativeMemory();
                }

                private static void ReturnWithCatch(NativeConcurrentPool<int> pool)
                {
                    try
                    {
                        pool.ReturnMemoryToNativeMemory();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }
            """);

        Assert.Contains("NAM1009", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FieldProofFollowsTheNormalBaseAndDerivedDisposeChain()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public class Base : IDisposable
            {
                protected readonly NativeConcurrentPool<int> BasePool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                public void Dispose() => Dispose(disposing: true);

                protected virtual void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        BasePool.Dispose();
                    }
                }
            }

            public sealed class Derived : Base
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                protected override void Dispose(bool disposing)
                {
                    base.Dispose(disposing);
                    if (disposing)
                    {
                        _pool.Dispose();
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task FieldProofAcceptsDisposeCallingProtectedVirtualDisposeBoolean()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public class Sample : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                public void Dispose()
                {
                    Dispose(true);
                    GC.SuppressFinalize(this);
                }

                protected virtual void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        _pool.Dispose();
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task FieldProofDoesNotAcceptAnUncalledDisposeBooleanOverload()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Sample : IDisposable
            {
                private readonly NativeConcurrentPool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

                public void Dispose()
                {
                }

                private void Dispose(bool disposing)
                {
                    if (disposing)
                    {
                        _pool.Dispose();
                    }
                }
            }
            """);

        Assert.Contains("NAM1015", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task NestedUsingFinalizersConvergeWithoutOwnershipDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool first, bool second)
                {
                    using NativeConcurrentPool<int> one = new();
                    using NativeConcurrentPool<int> two = new();
                    using NativeConcurrentPool<int> three = new();
                    using NativeConcurrentPool<int> four = new();
                    using NativeConcurrentPool<int> five = new();
                    using NativeConcurrentPool<int> six = new();
                    using ConcurrentPooled<int> values = one.Rent(4, static writer => writer.Fill(default!));
                    if (first)
                    {
                        values[0] = 1;
                    }
                    else if (second)
                    {
                        values[0] = 2;
                    }
                    else
                    {
                        values[0] = 3;
                    }
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task FinallyTransferCachePreservesDistinctHandleStates()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool endLease)
                {
                    using NativeConcurrentPool<int> one = new();
                    using NativeConcurrentPool<int> two = new();
                    using NativeConcurrentPool<int> three = new();
                    ConcurrentPooled<int> values = one.Rent(4, static writer => writer.Fill(default!));
                    if (endLease)
                    {
                        values.Dispose();
                        return;
                    }

                    values[0] = 1;
                }
            }
            """);

        Assert.Contains("NAM1003", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task SourceVisibleNonRetainingOwnerHelperIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    Fill(pool);
                }

                private static void Fill(NativeConcurrentPool<int> pool)
                {
                    using ConcurrentPooled<int> values = pool.Rent(4, static writer => writer.Fill(default!));
                    values[0] = 1;
                }
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task RetainingOwnerHelpersRemainRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                private static NativeConcurrentPool<int>? _retained;

                public static void Run()
                {
                    using NativeConcurrentPool<int> first = new();
                    using NativeConcurrentPool<int> second = new();
                    using NativeConcurrentPool<int> third = new();
                    Retain(first);
                    Alias(second);
                    Capture(third);
                }

                private static void Retain(NativeConcurrentPool<int> pool)
                {
                    _retained = pool;
                }

                private static void Alias(NativeConcurrentPool<int> pool)
                {
                    NativeConcurrentPool<int> alias = pool;
                    _ = alias;
                }

                private static void Capture(NativeConcurrentPool<int> pool)
                {
                    Action callback = () => pool.LeaseFromMemory();
                    _ = callback;
                }
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics).Count(id => string.Equals(id, "NAM1001", StringComparison.Ordinal)) >= 3);
    }

    [Fact]
    public async Task PureDiagnosticSnapshotsCanBeReturnedFromBorrowedOwners()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using NativeConcurrentArena arena = new();
                    _ = PeekPool(pool);
                    _ = PeekArena(arena);
                }
                private static NativeOwnerDiagnosticSnapshot PeekPool(NativeConcurrentPool<int> pool)
                    => pool.CaptureDiagnosticSnapshot();
                private static NativeOwnerDiagnosticSnapshot PeekArena(NativeConcurrentArena arena)
                    => arena.CaptureDiagnosticSnapshot();
            }
            """);

        Assert.Empty(NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task DiagnosticMethodNameDoesNotAuthorizeRetainingAnOwner()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                private static NativeConcurrentPool<int>? _saved;
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    _ = CaptureDiagnosticSnapshot(pool);
                }
                private static NativeOwnerDiagnosticSnapshot CaptureDiagnosticSnapshot(NativeConcurrentPool<int> pool)
                {
                    _saved = pool;
                    return pool.CaptureDiagnosticSnapshot();
                }
            }
            """);

        Assert.Contains("NAM1001", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    internal static string[] NativeDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        return diagnostics
            .Where(diagnostic => diagnostic.Id.StartsWith("NAM", StringComparison.Ordinal))
            .Select(diagnostic => diagnostic.Id)
            .ToArray();
    }

    internal static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool treatWarningsAsErrors = false,
        string? librarySource = null)
    {
        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        List<MetadataReference> references =
        [
            ..GetTrustedPlatformReferences(),
            MetadataReference.CreateFromFile(typeof(NativeConcurrentPool<int>).Assembly.Location)
        ];
        if (librarySource is not null)
        {
            // A second compilation as a reference assembly (no private members requested), so the analyzer sees metadata types as a consumer's build does.
            using MemoryStream image = new();
            EmitResult emitted = CSharpCompilation.Create(
                "NativeAllocationAnalyzerLibrary",
                [CSharpSyntaxTree.ParseText(librarySource, parseOptions)],
                references,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    allowUnsafe: true)).Emit(
                image,
                options: new EmitOptions(
                    metadataOnly: true,
                    includePrivateMembers: false));
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            references.Add(MetadataReference.CreateFromImage(image.ToArray()));
        }

        CSharpCompilationOptions options = new(
            outputKind,
            allowUnsafe: true);
        if (treatWarningsAsErrors)
        {
            options = options.WithGeneralDiagnosticOption(
                ReportDiagnostic.Error);
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "NativeAllocationAnalyzerContract",
            syntaxTrees: [tree],
            references: references,
            options: options);

        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeBuilderWriteAnalyzer(),
                new NativeLeaseStateAnalyzer(),
                new NativeSpanLifetimeAnalyzer(),
                new NativeObjectUsageAnalyzer()));
        return treatWarningsAsErrors
            ? await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(true)
            : await analyzed.GetAnalyzerDiagnosticsAsync().ConfigureAwait(true);
    }

    internal static ImmutableArray<Diagnostic> Compile(
        string source,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, parseOptions);
        List<MetadataReference> references =
        [
            ..GetTrustedPlatformReferences(),
            MetadataReference.CreateFromFile(
                typeof(NativeConcurrentPool<int>).Assembly.Location)
        ];
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "NativeAllocationCompilerContract",
            syntaxTrees: [tree],
            references: references,
            options: new CSharpCompilationOptions(
                outputKind,
                allowUnsafe: true));
        return compilation.GetDiagnostics();
    }

    internal static IEnumerable<MetadataReference> GetTrustedPlatformReferences()
    {
        string trustedAssemblies =
            AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string
            ?? throw new InvalidOperationException("The test host did not expose trusted platform assemblies.");

        return trustedAssemblies
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
    }
}
