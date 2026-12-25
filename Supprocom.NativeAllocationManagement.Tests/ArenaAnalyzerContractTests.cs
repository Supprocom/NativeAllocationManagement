using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class ArenaAnalyzerContractTests
{
    [Theory]
    [InlineData("arena.Reset(); arena.Dispose();")]
    [InlineData("arena.Dispose();")]
    public async Task EndingTheGenerationCompletesAScopedValueRentedOnOnlySomePaths(string end)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    if (System.Environment.TickCount > 0)
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(2, static writer => writer.Fill(1));
                        _ = value.Length;
                    }

                    {{end}}
                }
            }
            """;

        System.Collections.Immutable.ImmutableArray<Microsoft.CodeAnalysis.Diagnostic> diagnostics =
            await AnalyzerContractTests.AnalyzeAsync(source);

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join('\n', diagnostics.Select(static item => item.ToString())));
    }

    [Fact]
    public async Task ArenaUsesScratchOnlyAndAcceptsACompletedGeneration()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    { ArenaLease<int> values = arena.Scratch<int>(4, static writer => writer.Fill(default!)); values.Access(static view => view[0] = 1); }
                    arena.Reset();
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task ArenaResetRejectsALiveLease()
    {
        ImmutableArray<Diagnostic> diagnostics =
            await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    ArenaLease<int> values = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                    arena.Reset();
                    values.Access(static view => view[0] = 1);
                }
            }
            """);

        Assert.Contains(
            diagnostics,
            diagnostic => string.Equals(diagnostic.Id, "NAM1007", StringComparison.Ordinal) && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ConcurrentArenaTracksItsOwnerAndLease()
    {
        ImmutableArray<Diagnostic> valid =
            await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentArena arena = new();
                    ConcurrentArenaLease<int> values = arena.Scratch<int>(1, static writer => writer.Write(7));
                    values.Access(static view => view[0] = 11);
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(valid));

        ImmutableArray<Diagnostic> invalid =
            await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentArena arena = new();
                    ConcurrentArenaLease<int> values = arena.Scratch<int>(1, static writer => writer.Write(7));
                    arena.ReleaseLeasesToNativeMemory();
                    values.Access(static view => view[0] = 11);
                }
            }
            """);
        Assert.Contains(
            invalid,
            diagnostic => string.Equals(diagnostic.Id, "NAM1007", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScopedAcquisitionRequiresScopedLocalAndPostDominatingRecycle()
    {
        ImmutableArray<Diagnostic> valid = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    { scoped ArenaLease<int> values = arena.ScratchScoped<int>(2, static writer => writer.Fill(default!)); values.Access(static view => view[0] = 1); }
                    arena.RecycleScoped();
                    arena.Dispose();
                }
            }
            """);
        Assert.DoesNotContain("NAM1018", AnalyzerContractTests.NativeDiagnostics(valid), StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1020", AnalyzerContractTests.NativeDiagnostics(valid), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> missing = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    { scoped ArenaLease<int> values = arena.ScratchScoped<int>(2, static writer => writer.Fill(default!)); values.Access(static view => view[0] = 1); }
                }
            }
            """);
        Assert.Contains("NAM1020", AnalyzerContractTests.NativeDiagnostics(missing), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> ordinary = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    scoped ArenaLease<int> values = arena.Scratch<int>(2, static writer => writer.Fill(default!));
                    values.Access(static view => view[0] = 1);
                    arena.Dispose();
                }
            }
            """);
        Assert.Contains("NAM1019", AnalyzerContractTests.NativeDiagnostics(ordinary), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> escaped = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static ArenaLease<int> Run(NativeArena arena)
                    => arena.ScratchScoped<int>(2, static writer => writer.Fill(default!));
            }
            """);
        Assert.Contains("NAM1018", AnalyzerContractTests.NativeDiagnostics(escaped), StringComparer.Ordinal);
    }

    [Fact]
    public async Task BalancedScopedLoopRecyclingAcceptsZeroOneAndManyIterations()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(int count)
                {
                    NativeConcurrentPool<int> pool = new();
                    for (int index = 0; index < count; index++)
                    {
                        try
                        {
                            { scoped ConcurrentPooled<int> first = pool.LeaseScoped(2, static writer => writer.Fill(default!)); first.Access(view => view[0] = index); }
                            { scoped ConcurrentPooled<int> second = pool.LeaseScoped(2, static writer => writer.Fill(default!)); second.Access(view => view[0] = index + 1); }
                        }
                        finally
                        {
                            pool.RecycleScoped();
                        }
                    }
                    pool.Dispose();
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task RegionAcceptsBothLexicalUsingForms()
    {
        ImmutableArray<Diagnostic> valid = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using (NativeRegion region = new())
                    {
                        Local<int> values = region.Lease<int>(2, static writer => writer.Fill(default!));
                        values.Access(static view => view[0] = 1);
                    }
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(valid));

        ImmutableArray<Diagnostic> declaration = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeRegion region = new();
                    Local<int> values = region.Lease<int>(2, static writer => writer.Fill(default!));
                    values.Access(static view => view[0] = 1);
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(declaration));
    }

    [Fact]
    public async Task DelayedActivationMustBeProvenBeforeEveryAcquisition()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool activate)
                {
                    NativeConcurrentArena arena = new(doNotLeaseOnDeclaration: true);
                    if (activate) arena.LeaseFromMemory();
                    ConcurrentArenaLease<int> values = arena.Scratch<int>(1, static writer => writer.Fill(default!));
                    arena.Dispose();
                }
            }
            """);
        Assert.Contains("NAM1009", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task PoolScopedAcquisitionsRequireTheMatchingCompletion()
    {
        ImmutableArray<Diagnostic> valid = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    { scoped ConcurrentPooled<int> pooled = pool.LeaseScoped(2, static writer => writer.Fill(default!)); pooled.Access(static view => view[0] = 1); }
                    pool.RecycleScoped();
                    pool.Dispose();
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(valid));

        ImmutableArray<Diagnostic> invalid = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> value = pool.LeaseScoped(1, static writer => writer.Fill(default!));
                    value.Dispose();
                    pool.Dispose();
                }
            }
            """);
        string[] invalidIds = AnalyzerContractTests.NativeDiagnostics(invalid);
        Assert.Contains("NAM1018", invalidIds, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1003", invalidIds, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ScopedCompletionInFinallyIsAcceptedAndPartialNestedRecycleIsRejected()
    {
        ImmutableArray<Diagnostic> finallyDiagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    try
                    {
                        { scoped ArenaLease<int> values = arena.ScratchScoped<int>(2, static writer => writer.Fill(default!)); values[0] = 1; }
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                    arena.Dispose();
                }
            }
            """);
        Assert.DoesNotContain("NAM1020", AnalyzerContractTests.NativeDiagnostics(finallyDiagnostics), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> partial = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    { scoped ArenaLease<int> outer = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!)); { scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!)); } arena.RecycleScoped(); }
                    arena.RecycleScoped();
                    arena.Dispose();
                }
            }
            """);
        Assert.Contains("NAM1007", AnalyzerContractTests.NativeDiagnostics(partial), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AmbiguousScopedPendingStateCannotBeDischargedByRecycle()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool condition)
                {
                    NativeArena arena = new();
                    if (condition)
                    {
                        { scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!)); }
                    }
                    arena.RecycleScoped();
                    arena.Dispose();
                }
            }
            """);

        Diagnostic error = SingleExpected(diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "NAM1007", StringComparison.Ordinal)));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal("arena -> ambiguous scoped allocation", error.Properties["NAM.Provenance"]);
    }

    [Fact]
    public async Task RegionManualDisposeEndsTheAnalyzerScope()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using (NativeRegion region = new())
                    {
                        region.Dispose();
                        object afterDispose = new object();
                    }
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task OwnerDisposeInsideAnEnteredBorrowIsRejectedBeforeRuntimeClosure()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeConcurrentPool<int> pool = new();
                    ConcurrentPooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    value.Access(_ => pool.Dispose());
                }
            }
            """);

        Diagnostic error = SingleExpected(diagnostics.Where(diagnostic => string.Equals(diagnostic.Id, "NAM1007", StringComparison.Ordinal)));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal("pool -> value -> scoped callback", error.Properties["NAM.Provenance"]);
    }

    [Fact]
    public async Task ScopedRecyclingRequiresTheSameExclusiveOwnerProofAsScopedAcquisition()
    {
        ImmutableArray<Diagnostic> parameter = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(NativeArena arena)
                {
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    arena.RecycleScoped();
                }
            }
            """);
        string[] parameterIds = AnalyzerContractTests.NativeDiagnostics(parameter);
        Assert.Contains("NAM1018", parameterIds, StringComparer.Ordinal);
        Assert.Contains("NAM1007", parameterIds, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1019", parameterIds, StringComparer.Ordinal);

        ImmutableArray<Diagnostic> field = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                private static NativeArena Arena = new();
                public static void Run()
                {
                    scoped ArenaLease<int> value = Arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    Arena.RecycleScoped();
                }
            }
            """);
        string[] fieldIds = AnalyzerContractTests.NativeDiagnostics(field);
        Assert.Contains("NAM1018", fieldIds, StringComparer.Ordinal);
        Assert.Contains("NAM1007", fieldIds, StringComparer.Ordinal);
        Assert.DoesNotContain("NAM1019", fieldIds, StringComparer.Ordinal);

        ImmutableArray<Diagnostic> alias = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    NativeArena alias = arena;
                    scoped ArenaLease<int> value = alias.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    alias.RecycleScoped();
                    arena.Dispose();
                }
            }
            """);
        string[] aliasIds = AnalyzerContractTests.NativeDiagnostics(alias);
        Assert.Contains("NAM1018", aliasIds, StringComparer.Ordinal);
        Assert.Contains("NAM1007", aliasIds, StringComparer.Ordinal);

        ImmutableArray<Diagnostic> capture = await AnalyzerContractTests.AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeArena arena = new();
                    Action work = () =>
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        arena.RecycleScoped();
                    };
                    work();
                    arena.Dispose();
                }
            }
            """);
        string[] captureIds = AnalyzerContractTests.NativeDiagnostics(capture);
        Assert.Contains("NAM1018", captureIds, StringComparer.Ordinal);
        Assert.Contains("NAM1007", captureIds, StringComparer.Ordinal);
    }
}
