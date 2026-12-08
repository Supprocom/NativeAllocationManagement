using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class Section6FixesAndCompilerProbeTests
{
    [Theory]
    [InlineData("if (t is var copy) { _ = copy.Length; }")]
    [InlineData("if (t is { Length: > 0 } copy) { _ = copy.Length; }")]
    [InlineData("switch (t) { case var copy: _ = copy.Length; break; }")]
    [InlineData("_ = t switch { var copy => copy.Length };")]
    [InlineData("if ((t, 1) is (var copy, _)) { _ = copy.Length; }")]
    [InlineData("if ((t, 1) is var (copy, _)) { _ = copy.Length; }")]
    public async Task PatternVariableCopiesOfTransferReportNam1021(string patternSite)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeTransfer<int> t = NativeTransfer<int>.Create(4, 1);
                    {{patternSite}}
                }
            }
            """;
        Assert.Empty(CompilerErrors(source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains("NAM1021", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("if (b is var copy) { _ = copy.Count; }")]
    [InlineData("if (b is { Count: >= 0 } copy) { _ = copy.Count; }")]
    [InlineData("switch (b) { case var copy: _ = copy.Count; break; }")]
    [InlineData("_ = b switch { var copy => copy.Count };")]
    public async Task PatternVariableCopiesOfBuilderReportNam1028(string patternSite)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeBuilder<int> b = new(4);
                    {{patternSite}}
                }
            }
            """;
        Assert.Empty(CompilerErrors(source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains("NAM1028", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("if (w is var copy) { _ = copy.Id; }")]
    [InlineData("if (w is { Id: > 0 } copy) { _ = copy.Id; }")]
    [InlineData("switch (w) { case var copy: _ = copy.Id; break; }")]
    [InlineData("_ = w switch { var copy => copy.Id };")]
    public async Task PatternVariableCopiesOfWorkspaceReportNam1036(string patternSite)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeWorkspace<int> w = new(4);
                    {{patternSite}}
                }
            }
            """;
        Assert.Empty(CompilerErrors(source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains("NAM1036", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("using NativePool<int> owner = new(); if (owner is var copy) { _ = copy.GetStatistics(); }")]
    [InlineData("using NativeArena owner = new(); if (owner is { } copy) { _ = copy.GetStatistics(); }")]
    [InlineData("using NativeRegion owner = new(); if (owner is var copy) { _ = copy.GetStatistics(); }")]
    [InlineData("using NativePool<int> owner = new(); switch (owner) { case var copy: _ = copy.GetStatistics(); break; }")]
    [InlineData("using NativePool<int> owner = new(); _ = owner switch { var copy => copy.GetStatistics().Generation };")]
    [InlineData("using NativePool<int> owner = new(); if ((owner, 1) is (var copy, _)) { _ = copy.GetStatistics(); }")]
    [InlineData("using NativePool<int> owner = new(); if ((owner, 1) is var (copy, _)) { _ = copy.GetStatistics(); }")]
    [InlineData("using NativeUtf8Table owner = new(); if (owner is var copy) { _ = copy.Count; }")]
    [InlineData("using NativeMap<int, int> owner = new(); if (owner is var copy) { _ = copy.Count; }")]
    public async Task PatternVariableCopiesOfOwnersReportNam1001(string body)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    {{body}}
                }
            }
            """;
        Assert.Empty(CompilerErrors(source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains("NAM1001", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Fact]
    public async Task PatternVariableBindingOfSharedPoolRemainsPermitted()
    {
        const string Source = """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    if (NativePool<int>.Shared is var pool)
                    {
                        using Pooled<int> lease = pool.Rent(4, 0);
                        _ = lease.Length;
                    }
                }
            }
            """;
        Assert.Empty(CompilerErrors(Source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(Source).ConfigureAwait(true);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diags));
    }

    [Theory]
    [InlineData("if (pair is (var copy, _)) { _ = copy.Length; }")]
    [InlineData("if (pair is var (copy, _)) { _ = copy.Length; }")]
    [InlineData("if (pair is (var copy, _)) { }")]
    [InlineData("if (pair is var (copy, _)) { }")]
    public async Task PatternVariableCopiesOfHandleViaDeconstructAndVarDeconstructReportNam1002(string patternSite)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public readonly ref struct LeasePair
            {
                private readonly Pooled<int> _lease;
                public LeasePair(Pooled<int> lease) => _lease = lease;
                public void Deconstruct(out Pooled<int> lease, out int tag) { lease = _lease; tag = 1; }
            }
            public static class Sample
            {
                public static void Run(in LeasePair pair)
                {
                    {{patternSite}}
                }
            }
            """;
        Assert.Empty(CompilerErrors(source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains("NAM1002", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Fact]
    public async Task S7StalePreparedOnlyMarkAfterResetDoesNotSuppressAmbiguousScopedRecycle()
    {
        const string Source = """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new(new NativeArenaPreparation(32, 32), new NativeMemoryBudget(4096));
                    {
                        if (arena.TryScratchScoped<int>(2, static writer => writer.Fill(0), out ArenaLease<int> a0))
                        {
                            _ = a0.Length;
                        }
                    }

                    arena.Reset();

                    bool c = System.Environment.TickCount > 0;
                    if (c)
                    {
                        if (arena.TryScratchScoped<int>(2, static writer => writer.Fill(1), out ArenaLease<int> a1))
                        {
                            _ = a1.Length;
                        }
                    }

                    arena.RecycleScoped();
                }
            }
            """;
        Assert.Empty(CompilerErrors(Source));
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(Source).ConfigureAwait(true);
        Assert.Contains("NAM1007", AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Theory]
    // 1. NAM1011 handle across await in C# 13: csc allows an unread ref-struct local across await (0 csc errors), leaking the lease across await without NAM1011!
    [InlineData(
        "NAM1011",
        """
        using System.Threading.Tasks;
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static async Task M()
            {
                Pooled<int> lease = NativePool<int>.Shared.Rent(4, 0);
                _ = lease.Length;
                await Task.Yield();
            }
        }
        """)]
    // 2. NAM1012/NAM1013 ref-struct lease returned from method: csc compiles returning Pooled<int> cleanly (0 csc errors)!
    [InlineData(
        "NAM1013",
        """
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static Pooled<int> Escape() => NativePool<int>.Shared.Rent(4, 0);
        }
        """)]
    // 3. NAM1024 callback view returned from static helper: csc compiles returning NativeLeaseView<int> cleanly (0 csc errors)!
    [InlineData(
        "NAM1024",
        """
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static int Run(ConcurrentPooled<int> values)
            {
                int state = 1;
                return values.Process(1, in state, static (view, s) =>
                {
                    _ = Echo(view);
                    return s;
                });
            }

            private static NativeLeaseView<int> Echo(NativeLeaseView<int> view) => view;
        }
        """)]
    // 4. NAM1043 / PROBES.md 8:M3: returning or assigning a `scoped ref NativeBuilderBorrow<int>` value compiles cleanly (0 csc errors; scoped scopes the ref, not the value)!
    [InlineData(
        "NAM1044",
        """
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static NativeBuilderBorrow<int> ReturnBorrow(scoped ref NativeBuilderBorrow<int> b) => b;
            public static void AssignBorrow(scoped ref NativeBuilderBorrow<int> b, ref NativeBuilderBorrow<int> o) { o = b; }
        }
        """)]
    // 5. NAM1045: copying `scoped in` state to a static field inside a Write helper compiles cleanly (0 csc errors)!
    [InlineData(
        "NAM1045",
        """
        using Supprocom.NativeAllocationManagement;
        public readonly record struct WriteState(int Value);
        public static class CscProbe
        {
            private static WriteState _escaped;
            public static void Run()
            {
                using NativeBuilder<int> b = new(preLease: 2);
                WriteState state = new(7);
                b.Write(1, in state, Escape);
            }

            private static void Escape(scoped NativeBuilderWriter<int> w, scoped in WriteState s)
            {
                _escaped = s;
                w.Commit(0);
            }
        }
        """)]
    // 6. NAM1047 / PROBES.md 9:L9 & 9:L11: C# 13 allows ref-struct parameters on async methods/iterators when not read across await/yield, AND allows non-static non-capturing lambdas!
    [InlineData(
        "NAM1047",
        """
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static int NonStaticNonCapturing(ConcurrentPooled<int> values)
            {
                int state = 3;
                return values.Process(1, in state, (view, s) => view[0] + s);
            }
        }
        """)]
    // 7. NAM1051: Span<int> held across arena.Reset() compiles cleanly in csc (0 csc errors)!
    [InlineData(
        "NAM1051",
        """
        using System;
        using Supprocom.NativeAllocationManagement;
        public static class CscProbe
        {
            public static int UseAfterReset()
            {
                using NativeArena arena = new();
                Span<int> span = arena.Scratch(4, 1).AsSpan();
                arena.Reset();
                return span[0];
            }
        }
        """)]
    public async Task W3CompilerProbeProvesCscDoesNotRejectCandidateOverlapCases(string expectedNamId, string source)
    {
        // Step 1: csc alone (C# 13, zero NAM analyzers) accepts every one of these cases with 0 compiler errors!
        Assert.Empty(CompilerErrors(source));

        // Step 2: NAM's analyzer catches it, proving no candidate rule can be deleted as redundant with csc!
        ImmutableArray<Diagnostic> diags = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.Contains(expectedNamId, AnalyzerContractTests.NativeDiagnostics(diags), StringComparer.Ordinal);
    }

    [Fact]
    public void W3CompilerProbeConfirmsCsc13RejectsAsyncAndIteratorRefStructParameters()
    {
        // PROBES.md 9:L9 direct compiler check: verify whether C# 13 csc rejects NativeLeaseView<int> parameters on async/iterator methods.
        const string Source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;
            public static class CscAsyncIteratorProbe
            {
                public static async Task<int> A(NativeLeaseView<int> view, int state)
                {
                    await Task.Yield();
                    return state;
                }

                public static IEnumerable<int> I(NativeLeaseView<int> view, int state)
                {
                    yield return state;
                }
            }
            """;
        ImmutableArray<Diagnostic> errors = CompilerErrors(Source);
        // CS4012 / CS4013: Parameters or locals of type 'NativeLeaseView<int>' cannot be declared in async methods or async lambda expressions / iterators.
        Assert.Contains(errors, static d => d.Id is "CS4012" or "CS4013");
    }

    private static ImmutableArray<Diagnostic> CompilerErrors(string source) =>
        [.. AnalyzerContractTests.Compile(source).Where(static d => d.Severity == DiagnosticSeverity.Error)];
}
