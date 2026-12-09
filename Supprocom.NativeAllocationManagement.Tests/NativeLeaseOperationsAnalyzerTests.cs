using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeLeaseOperationsAnalyzerTests
{
    [Fact]
    public async Task PairCompositeAccessAcceptsDirectViewsWithOwnerCleanup()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativePool<int> pool = new();
                    using Pooled<int> faces = pool.Rent(1, static writer => writer.Fill(default!));
                    using Pooled<int> vertices = pool.Rent(1, static writer => writer.Fill(default!));
                    NativeLeaseOperations.Access(
                        faces,
                        vertices,
                        static (faceView, vertexView) =>
                        {
                            faceView[0] = vertexView[0];
                        });
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task CompositeAccessStillRequiresPoolOwnershipCleanup()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativePool<int> pool = new();
                    Pooled<int> faces = pool.Rent(1, static writer => writer.Fill(default!));
                    Pooled<int> vertices = pool.Rent(1, static writer => writer.Fill(default!));
                    NativeLeaseOperations.Access(
                        faces,
                        vertices,
                        static (_, _) => { });
                }
            }
            """);

        string[] ids = AnalyzerContractTests.NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1003", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task CompositeScopedRootsRequireCompletionOnEveryControlFlowPath()
    {
        ImmutableArray<Diagnostic> missing = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    {
                        scoped ArenaLease<int> faces = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        scoped ArenaLease<int> vertices = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        _ = faces.Length + vertices.Length;
                        if (condition)
                        {
                            arena.RecycleScoped();
                        }
                    }
                }
            }
            """);
        Assert.Contains("NAM1020", AnalyzerContractTests.NativeDiagnostics(missing), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> premature = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    arena.RecycleScoped();
                    _ = value.Length;
                }
            }
            """);
        Assert.Contains("NAM1007", AnalyzerContractTests.NativeDiagnostics(premature), StringComparer.Ordinal);
    }

    [Fact]
    public async Task CompositeOperationsRejectUnknownHandleRetentionBeforeEntry()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativePool<int> pool = new();
                    using Pooled<int> value = pool.Rent(1, static writer => writer.Fill(default!));
                    Retain(value);
                    NativeLeaseOperations.Access(value, value, static (_, _) => { });
                }

                private static void Retain(Pooled<int> value) { }
            }
            """);

        string[] ids = AnalyzerContractTests.NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1016", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task CompositeScopedFlowChecksRemainConservativeAcrossBranchesAndExceptions()
    {
        ImmutableArray<Diagnostic> branch = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena first = new();
                    using NativeArena second = new();
                    scoped ArenaLease<int> left = first.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    scoped ArenaLease<int> right = second.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    _ = left.Length + right.Length;
                    if (condition)
                    {
                        first.RecycleScoped();
                    }
                    second.RecycleScoped();
                }
            }
            """);
        Assert.Contains("NAM1020", AnalyzerContractTests.NativeDiagnostics(branch), StringComparer.Ordinal);

        ImmutableArray<Diagnostic> exceptional = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    try
                    {
                        scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        _ = value.Length + inner.Length;
                        if (condition)
                        {
                            throw new System.InvalidOperationException();
                        }
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);
        Diagnostic[] exceptionalNative = exceptional
            .Where(item => item.Id is "NAM1007" or "NAM1020")
            .ToArray();
        Assert.Equal(2, exceptionalNative.Length);
        Diagnostic live = SingleExpected(exceptionalNative.Where(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)));
        Assert.Contains("arena.RecycleScoped", (await live.Location.SourceTree!.GetTextAsync()).ToString(live.Location.SourceSpan), StringComparison.Ordinal);
        Assert.Contains("value", live.Properties["NAM.Provenance"]!, StringComparison.Ordinal);
        Diagnostic missing = SingleExpected(exceptionalNative.Where(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)));
        Assert.Equal("NAM1020", missing.Properties["NAM.DiagnosticId"]);
        Assert.Contains("arena", missing.Properties["NAM.Provenance"]!, StringComparison.Ordinal);

        ImmutableArray<Diagnostic> premature = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena first = new();
                    using NativeArena second = new();
                    scoped ArenaLease<int> left = first.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    scoped ArenaLease<int> right = second.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    first.RecycleScoped();
                    _ = left.Length + right.Length;
                    second.RecycleScoped();
                }
            }
            """);
        Assert.Contains("NAM1007", AnalyzerContractTests.NativeDiagnostics(premature), StringComparer.Ordinal);
    }

    [Fact]
    public async Task CompositeScopedRootsRejectEarlyAndLoopExitsBeforeRecycle()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void ReturnBeforeRecycle(bool condition)
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        return;
                    }

                    arena.RecycleScoped();
                }

                public static void ThrowBeforeRecycle(bool condition)
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        throw new System.InvalidOperationException();
                    }

                    arena.RecycleScoped();
                }

                public static void ContinueBeforeRecycle()
                {
                    using NativeArena arena = new();
                    for (int index = 0; index != 2; index++)
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        if (index == 0)
                        {
                            continue;
                        }

                        arena.RecycleScoped();
                    }
                }

                public static void BreakBeforeRecycle()
                {
                    using NativeArena arena = new();
                    while (true)
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        break;
                    }
                }

                public static void GotoBeforeRecycle()
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    goto Exit;
                    arena.RecycleScoped();
                Exit:
                    _ = arena;
                }
            }
            """);

        Assert.Contains("NAM1020", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task CompositeScopedRecycleRejectsAnOuterLiveRootAndAmbiguousAcquisition()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void OuterRoot()
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> outer = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    {
                        scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        arena.RecycleScoped();
                    }
                }

                public static void AmbiguousAcquisition(bool condition)
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = condition
                        ? arena.ScratchScoped<int>(1, static writer => writer.Fill(default!))
                        : arena.ScratchScoped<int>(2, static writer => writer.Fill(default!));
                    if (condition)
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Assert.Contains("NAM1020", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task FinallyRecycleCannotDischargeAnOuterScopedRoot()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> outer = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    try
                    {
                        {
                            scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        }
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Assert.True(
            diagnostics.Any(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, diagnostics.Select(item => item.ToString())));
        Diagnostic diagnostic = diagnostics.First(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal));
        Assert.Contains("outer", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("RecycleScoped", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(16, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public async Task FinallyRecycleMustRunOnEveryCleanupPath()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    }
                    finally
                    {
                        if (condition)
                        {
                            arena.RecycleScoped();
                        }
                    }
                }
            }
            """);

        Assert.True(
            diagnostics.Count(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)) == 1,
            string.Join(Environment.NewLine, diagnostics.Select(item => item.ToString())));
        Diagnostic diagnostic = diagnostics.First(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal));
        Assert.Contains("arena", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics, item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FinallyCleanupReportsEachEarlyExitIndependently()
    {
        string[] bodies =
        [
            "if (condition) { return; }",
            "if (condition) { throw new System.InvalidOperationException(); }",
            "while (condition) { scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!)); break; }",
            "while (condition) { scoped ArenaLease<int> inner = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!)); continue; }",
            "if (condition) { goto Exit; }"
        ];

        foreach (string body in bodies)
        {
            ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
                $$"""
                using Supprocom.NativeAllocationManagement;

                public static class Sample
                {
                    public static void Run(bool condition)
                    {
                        using NativeArena arena = new();
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        {{body}}
                        arena.RecycleScoped();
                    Exit:
                        _ = arena;
                    }
                }
                """);

            Diagnostic[] missing = diagnostics.Where(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)).ToArray();
            Assert.True(missing.Length == 1, string.Join(Environment.NewLine, diagnostics));
            Assert.Contains("arena", missing[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.Equal("NAM1020", missing[0].Properties["NAM.DiagnosticId"]);
            Assert.Equal("Scoped native storage is not recycled on every exit", missing[0].Properties["NAM.Operation"]);
            Assert.Contains("arena", missing[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
            Assert.Contains("arena.ScratchScoped", (await missing[0].Location.SourceTree!.GetTextAsync()).ToString(missing[0].Location.SourceSpan), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task NestedFinallyRequiresCleanupOnEveryNestedExit()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        try
                        {
                            if (condition)
                            {
                                throw new System.InvalidOperationException();
                            }
                        }
                        finally
                        {
                            if (condition)
                            {
                                arena.RecycleScoped();
                            }
                        }
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Diagnostic[] liveRoot = diagnostics.Where(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)).ToArray();
        Assert.True(liveRoot.Length == 1, string.Join(Environment.NewLine, diagnostics));
        Assert.Contains("value", liveRoot[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal("NAM1007", liveRoot[0].Properties["NAM.DiagnosticId"]);
        Assert.Equal("Native return has live generation state", liveRoot[0].Properties["NAM.Operation"]);
        Assert.Contains("value", liveRoot[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
        Assert.Contains("arena.RecycleScoped", (await liveRoot[0].Location.SourceTree!.GetTextAsync()).ToString(liveRoot[0].Location.SourceSpan), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RoslynFinallyEdgesCoverCatchFiltersAndNestedFinallyWithoutFalseMissingCleanup()
    {
        ImmutableArray<Diagnostic> catchFilter = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void CatchFilter(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        if (condition)
                        {
                            throw new System.InvalidOperationException();
                        }
                    }
                    catch (System.InvalidOperationException) when (condition)
                    {
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(catchFilter));

        ImmutableArray<Diagnostic> nested = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Nested(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        try
                        {
                            if (condition)
                            {
                                throw new System.InvalidOperationException();
                            }
                        }
                        finally
                        {
                        }
                    }
                    finally
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(nested));
    }

    [Fact]
    public async Task RoslynFinallyEdgesRejectUncleanCatchFilterAndNestedFinallyExits()
    {
        ImmutableArray<Diagnostic> catchFilter = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void CatchFilter(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                        throw new System.InvalidOperationException();
                    }
                    catch (System.InvalidOperationException) when (condition)
                    {
                        arena.RecycleScoped();
                    }
                }
            }
            """);

        Diagnostic[] catchMissing = catchFilter.Where(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)).ToArray();
        SingleExpected(catchMissing);
        Assert.Contains("arena", catchMissing[0].Properties["NAM.Provenance"]!, StringComparison.OrdinalIgnoreCase);

        ImmutableArray<Diagnostic> nestedFinally = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void NestedFinally(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    }
                    finally
                    {
                        try
                        {
                            if (condition)
                            {
                                arena.RecycleScoped();
                            }
                        }
                        finally
                        {
                        }
                    }
                }
            }
            """);

        Diagnostic[] nestedMissing = nestedFinally.Where(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)).ToArray();
        SingleExpected(nestedMissing);
        Assert.Contains("arena", nestedMissing[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinallyLoopFixedPointReportsOneStableMissingCompletion()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                        scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    }
                    finally
                    {
                        for (int index = 0; index < 2; index++)
                        {
                            if (condition && index == 1)
                            {
                                arena.RecycleScoped();
                            }
                        }
                    }
                }
            }
            """);

        Diagnostic[] missing = diagnostics.Where(item => string.Equals(item.Id, "NAM1020", StringComparison.Ordinal)).ToArray();
        SingleExpected(missing);
        Assert.Equal("NAM1020", missing[0].Properties["NAM.DiagnosticId"]);
        Assert.Equal("Scoped native storage is not recycled on every exit", missing[0].Properties["NAM.Operation"]);
        Assert.Contains("arena", missing[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
        Diagnostic[] ambiguous = diagnostics.Where(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)).ToArray();
        SingleExpected(ambiguous);
        Assert.Equal("NAM1007", ambiguous[0].Properties["NAM.DiagnosticId"]);
        Assert.Contains("ambiguous scoped allocation", ambiguous[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinallyConvergenceDoesNotReportTransientInvalidState()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    try
                    {
                    }
                    finally
                    {
                        if (condition)
                        {
                            arena.RecycleScoped();
                        }
                        else
                        {
                            arena.RecycleScoped();
                        }
                    }
                }
            }
            """);

        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Fact]
    public async Task FinallyConvergenceReportsTrulyInvalidStableStateOnce()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(bool condition)
                {
                    using NativeArena arena = new();
                    scoped ArenaLease<int> value = arena.ScratchScoped<int>(1, static writer => writer.Fill(default!));
                    try
                    {
                    }
                    finally
                    {
                        if (condition)
                        {
                            arena.RecycleScoped();
                        }
                    }
                }
            }
            """);

        Diagnostic[] live = diagnostics.Where(item => string.Equals(item.Id, "NAM1007", StringComparison.Ordinal)).ToArray();
        SingleExpected(live);
        Assert.Contains("arena.RecycleScoped", (await live[0].Location.SourceTree!.GetTextAsync()).ToString(live[0].Location.SourceSpan), StringComparison.Ordinal);
        Assert.Equal("NAM1007", live[0].Properties["NAM.DiagnosticId"]);
        Assert.Contains("arena", live[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "The expected diagnostic IDs are a one-shot test assertion.")]
    public async Task FinallyStableReportingPreservesNonRecycleDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    NativePool<int> pool = new();
                    pool.Dispose();
                    try
                    {
                    }
                    finally
                    {
                        using Pooled<int> lease = pool.Rent(1, static writer => writer.Fill(default!));
                    }
                }
            }
            """);

        Diagnostic[] native = diagnostics.Where(item => string.Equals(item.Id, "NAM1009", StringComparison.Ordinal)).ToArray();
        SingleExpected(native);
        Assert.Equal(new[] { "NAM1009" }, native.Select(item => item.Id).ToArray());
        Assert.Contains("pool.Rent", (await native[0].Location.SourceTree!.GetTextAsync()).ToString(native[0].Location.SourceSpan), StringComparison.Ordinal);
        Assert.Equal("NAM1009", native[0].Properties["NAM.DiagnosticId"]);
        Assert.Contains("pool", native[0].Properties["NAM.Provenance"]!, StringComparison.Ordinal);
        SingleExpected(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Theory]
    [InlineData("if (n is var m) { _ = m; }")]
    [InlineData("if (n is { } k) { _ = k; }")]
    [InlineData("if (n is > 0 and var m) { _ = m; }")]
    [InlineData("_ = n switch { > 0 and var len => len, _ => 0 };")]
    [InlineData("if (lease.Length > 0) { }")]
    [InlineData("if (n is var m && n is { } k) { _ = m + k; } _ = n switch { > 0 and var len => len, _ => 0 };")]
    public async Task PatternsAndExhaustiveSwitchesDoNotChangeALeaseLifetime(string statements)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(PatternSource(statements));

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.ToString())));
    }

    [Fact]
    public async Task NonExhaustiveSwitchExpressionBeforeDisposeStillReportsTheLease()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            PatternSource("_ = n switch { > 0 => 1 };"));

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
                NativePool<int> pool = new();
                Pooled<int> lease = pool.Rent(4, static w => w.Fill(0));
                int n = lease.Length;
                {{statements}}
                lease.Dispose();
                pool.Dispose();
            }
        }
        """;
}
