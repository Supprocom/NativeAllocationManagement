using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;

namespace Supprocom.NativeAllocationManagement.Tests;

// Negative tests: every way a consumer can copy or alias a ConcurrentPooled<T> lease must produce a NAM error on the
// line marked "// site". A null expected ID means the docs do not say which rule reports it: the test accepts any NAM
// error there, and the observed ID is the finding. Positive tests are the "Right" blocks of NAM1002, NAM1004, NAM1013
// and NAM1016.
public sealed class ConcurrentPooledAliasAnalyzerTests
{
    private const string Site = "// site";

    private const string External =
        """
        public static class External
        {
            public static void TakeIn<T>(in T value) where T : allows ref struct { }
            public static void TakeRef<T>(ref T value) where T : allows ref struct { }
            public static void TakeOut<T>(out T value) where T : allows ref struct { value = default!; }
        }
        """;

    [Fact]
    public Task AssignmentIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> alias = lease; // site\n_ = alias.Length;"),
        "NAM1002");

    [Fact]
    public Task ByValueArgumentIsReported() => AssertSiteErrorAsync(
        Run("Keep(lease); // site", "static void Keep(ConcurrentPooled<int> value) { }"),
        "NAM1016");

    [Fact]
    public Task ExtensionReceiverIsReported() => AssertSiteErrorAsync(
        Run("_ = lease.Len(); // site") + "static class Ext { public static int Len(this ConcurrentPooled<int> value) => value.Length; }",
        null);

    [Fact]
    public Task InArgumentToExternalGenericIsReported() => AssertSiteErrorAsync(
        Run("External.TakeIn(in lease); // site"),
        null,
        External);

    [Fact]
    public Task RefArgumentToExternalGenericIsReported() => AssertSiteErrorAsync(
        Run("External.TakeRef(ref lease); // site"),
        null,
        External);

    [Fact]
    public Task OutArgumentToExternalGenericIsReported() => AssertSiteErrorAsync(
        Run("External.TakeOut(out ConcurrentPooled<int> made); // site\nmade.Clear(); // site"),
        null,
        External);

    [Fact]
    public Task RefLocalAliasWithTwoDisposesIsReported() => AssertSiteErrorAsync(
        Run("ref ConcurrentPooled<int> alias = ref lease; // site\nalias.Dispose();\nlease.Dispose(); // site", dispose: false),
        null);

    // Fails on purpose: a real analyzer gap, kept as a pinned negative until the analyzer reports it.
    [Fact]
    public Task UsingOverExistingVariableIsReported() => AssertSiteErrorAsync(
        Run("using (lease) // site\n{\n}\nlease.Dispose(); // site", dispose: false),
        null);

    [Fact]
    public Task UsingVarOverLeaseIsReported() => AssertSiteErrorAsync(
        Run("using ConcurrentPooled<int> second = lease; // site", dispose: false),
        null);

    // A readonly ref struct accepts an empty "with" (C# 10 struct with-expression); if the compiler rejects it, the
    // compile-error guard fails the test and the finding is "impossible by language".
    [Fact]
    public Task WithExpressionIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> copy = lease with { }; // site\n_ = copy.Length;"),
        null);

    [Fact]
    public Task ConditionalResultIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> pick = flag ? lease : lease; // site\n_ = pick.Length;", "static bool flag => Environment.TickCount > 0;"),
        null);

    [Fact]
    public Task SwitchExpressionResultIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> pick = Environment.TickCount switch { 0 => lease, _ => lease }; // site\n_ = pick.Length;"),
        null);

    // Fails on purpose: a real analyzer gap, kept as a pinned negative until the analyzer reports it.
    [Fact]
    public Task IsVarPatternIsReported() => AssertSiteErrorAsync(
        Run("if (lease is var alias) // site\n{\n_ = alias.Length;\n}"),
        null);

    // Fails on purpose: a real analyzer gap, kept as a pinned negative until the analyzer reports it.
    [Fact]
    public Task IsPropertyPatternVariableIsReported() => AssertSiteErrorAsync(
        Run("if (lease is { } alias) // site\n{\n_ = alias.Length;\n}"),
        null);

    [Fact]
    public Task FieldOfUserRefStructIsReported() => AssertSiteErrorAsync(
        Run("Holder holder = new() { Lease = lease }; // site\n_ = holder.Lease.Length;")
        + "ref struct Holder { public ConcurrentPooled<int> Lease; }",
        null);

    [Fact]
    public Task ReturnIsReported() => AssertSiteErrorAsync(
        Run(
            "_ = Make(); // site: NAM1013 for the escaped lease; NAM1003 also fires on 'l' inside Make",
            "static ConcurrentPooled<int> Make()\n{\nNativeConcurrentPool<int> p = new();\nConcurrentPooled<int> l = p.Rent(4, static w => w.Fill(0));\nreturn l;\n}"),
        "NAM1013");

    [Fact]
    public Task GenericAllowsRefStructMethodIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> same = Identity(lease); // site\n_ = same.Length;", "static T Identity<T>(T value) where T : allows ref struct => value;"),
        null);

    [Fact]
    public Task DefaultLeaseUsedAsRentedIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> made = default; // site\nmade.Clear(); // site"),
        null);

    [Fact]
    public Task NewLeaseUsedAsRentedIsReported() => AssertSiteErrorAsync(
        Run("ConcurrentPooled<int> made = new(); // site\nmade.Clear(); // site"),
        null);

    // Every public member of a lease, used after Dispose: NAM1004 per the docs ("used after it was disposed").
    [Fact]
    public Task LengthAfterDisposeIsReported() => AfterDisposeAsync("_ = lease.Length;");

    [Fact]
    public Task CapacityAfterDisposeIsReported() => AfterDisposeAsync("_ = lease.Capacity;");

    [Fact]
    public Task ClearAfterDisposeIsReported() => AfterDisposeAsync("lease.Clear();");

    [Fact]
    public Task CopyFromAfterDisposeIsReported() => AfterDisposeAsync("lease.CopyFrom(new int[4]);");

    [Fact]
    public Task CopyToAfterDisposeIsReported() => AfterDisposeAsync("lease.CopyTo(new int[4]);");

    [Fact]
    public Task AccessAfterDisposeIsReported() => AfterDisposeAsync("lease.Access(static view => { });");

    [Fact]
    public Task ReadAfterDisposeIsReported() => AfterDisposeAsync("_ = lease.Read(static view => 1);");

    [Fact]
    public Task ProcessWithDelegateAfterDisposeIsReported() =>
        AfterDisposeAsync("_ = lease.Process(2, 0, static (view, state) => state);");

    [Fact]
    public Task ProcessWithProcessorAfterDisposeIsReported() => AfterDisposeAsync(
        "_ = lease.Process<int, int, SumProcessor>(2, 0);",
        "struct SumProcessor : INativeSpanProcessor<int, int, int> { public static int Invoke(scoped Span<int> values, scoped in int state) => state; }");

    [Fact]
    public Task SecondDisposeIsReported() => AfterDisposeAsync("lease.Dispose();");

    // Capacity read after Dispose through each construct. A null ID: the docs do not say which rule reports it.
    // Fails on purpose: a real analyzer gap, kept as a pinned negative until the analyzer reports it.
    [Fact]
    public Task CapacityAfterUsingStatementIsReported() => AssertSiteErrorAsync(
        Run("using (lease) { }\n_ = lease.Capacity; // site", dispose: false),
        null);

    [Fact]
    public Task CapacityAfterUsingVarScopeIsReported() => AssertSiteErrorAsync(
        Run("{\nusing var inner = lease; // site\n}\n_ = lease.Capacity;", dispose: false),
        "NAM1002");

    // The using-declared variable itself is out of scope after its block.
    [Fact]
    public Task CapacityOfScopedUsingVarOutOfScopeIsACompilerError() => AssertCompilerErrorAsync(
        Run("{\nusing ConcurrentPooled<int> inner = pool.Rent(4, static w => w.Fill(0));\n}\n_ = inner.Capacity;"),
        "CS0103");

    [Fact]
    public Task CapacityAfterDisposeThroughRefLocalIsReported() => AssertSiteErrorAsync(
        Run("ref ConcurrentPooled<int> alias = ref lease; // site\nalias.Dispose();\n_ = lease.Capacity;", dispose: false),
        "NAM1002");

    [Fact]
    public Task CapacityAfterDisposeInScopedRefCalleeIsReported() => AssertSiteErrorAsync(
        Run(
            "End(ref lease); // site\n_ = lease.Capacity;",
            "static void End(scoped ref ConcurrentPooled<int> value) => value.Dispose();",
            dispose: false),
        "NAM1016");

    [Fact]
    public Task CapacityAfterDisposeInInCalleeIsReported() => AssertSiteErrorAsync(
        Run(
            "End(in lease); // site\n_ = lease.Capacity;",
            "static void End(scoped in ConcurrentPooled<int> value) => value.Dispose();",
            dispose: false),
        "NAM1016");

    [Fact]
    public Task CapacityAfterDisposeOnOneBranchIsReported() => AssertSiteErrorAsync(
        Run(
            "if (flag)\n{\nlease.Dispose();\n}\nelse\n{\n_ = lease.Length;\n}\n_ = lease.Capacity; // site",
            "static bool flag => Environment.TickCount > 0;",
            dispose: false),
        null);

    [Fact]
    public Task CapacityInLoopAfterEarlierDisposeIsReported() => AssertSiteErrorAsync(
        Run("for (int i = 0; i < 2; i++)\n{\n_ = lease.Capacity; // site\nlease.Dispose();\n}", dispose: false),
        null);

    // ConcurrentPooled has no move or transfer API (only Rent and LeaseScoped produce it, and Dispose
    // ends it), so no move construct exists to test; copying is covered by the alias tests above.

    [Fact]
    public Task CapacityOfLeaseReturnedFromDisposingHelperIsReported() => AssertSiteErrorAsync(
        Run(
            "ConcurrentPooled<int> back = Make();\n_ = back.Capacity; // site",
            "static ConcurrentPooled<int> Make()\n{\nNativeConcurrentPool<int> p = new();\nConcurrentPooled<int> l = p.Rent(4, static w => w.Fill(0));\nl.Dispose();\nreturn l;\n}"),
        null);

    [Fact]
    public Task CapacityOfOriginalAfterHolderCopyDisposedIsReported() => AssertSiteErrorAsync(
        Run(
            "Holder holder = new() { Lease = lease }; // site\nholder.Lease.Dispose();\n_ = lease.Capacity;",
            "ref struct Holder { public ConcurrentPooled<int> Lease; }",
            dispose: false),
        "NAM1013");

    [Fact]
    public Task CapacityThroughHolderFieldAfterCopyDisposedIsReported() => AssertSiteErrorAsync(
        Run(
            "Holder holder = new() { Lease = lease };\nholder.Lease.Dispose();\n_ = holder.Lease.Capacity; // site",
            "ref struct Holder { public ConcurrentPooled<int> Lease; }",
            dispose: false),
        null);

    [Fact]
    public Task CapacityBeforeDisposeIsAccepted() => AssertCleanAsync(Run("_ = lease.Capacity;"));

    [Fact]
    public Task Nam1002RightPatternIsAccepted() => AssertCleanAsync(
        """
        using Supprocom.NativeAllocationManagement;

        static class Example
        {
            static void Run()
            {
                using NativePool<int> pool = new(4);
                using Pooled<int> lease = pool.Rent(4, 0);
                lease.Access(static view => view[0] = 1);
            }
        }
        """);

    [Fact]
    public Task Nam1004RightPatternIsAccepted() => AssertCleanAsync(
        """
        using Supprocom.NativeAllocationManagement;

        static class Example
        {
            static void Run()
            {
                NativeConcurrentPool<int> pool = new();
                ConcurrentPooled<int> lease = pool.Rent(4, static w => w.Fill(0));
                lease.Clear();
                lease.Dispose();
                pool.Dispose();
            }
        }
        """);

    [Fact]
    public Task Nam1013RightPatternIsAccepted() => AssertCleanAsync(
        """
        using Supprocom.NativeAllocationManagement;

        static class Example
        {
            static void Run()
            {
                using NativePool<int> pool = new(4);
                using Pooled<int> lease = pool.Rent(4, 0);
                lease.Access(static view => view[0] = 1);
            }
        }
        """);

    [Fact]
    public Task Nam1016RightPatternIsAccepted() => AssertCleanAsync(
        """
        using System;
        using Supprocom.NativeAllocationManagement;

        static class Example
        {
            static void Run()
            {
                using NativePool<int> pool = new(4);
                using Pooled<int> lease = pool.Rent(4, 0);
                lease.Access(static view => Fill(view.AsSpan()));
            }

            static void Fill(Span<int> values) => values.Fill(1);
        }
        """);

    // Wraps a body in a method that rents one lease; members go beside Run. Disposing is appended unless the body
    // does it itself.
    private static string Run(string body, string members = "", bool dispose = true) =>
        string.Concat(
            "using System;\nusing Supprocom.NativeAllocationManagement;\n",
            "static class Sample\n{\n",
            members,
            "\nstatic void Run()\n{\n",
            "NativeConcurrentPool<int> pool = new();\n",
            "ConcurrentPooled<int> lease = pool.Rent(4, static w => w.Fill(0));\n",
            body,
            dispose ? "\nlease.Dispose();" : string.Empty,
            "\npool.Dispose();\n}\n}\n");

    // Disposes the lease, then runs one use of it on the site line.
    private static Task AfterDisposeAsync(string use, string members = "") => AssertSiteErrorAsync(
        Run("lease.Dispose();\n" + use + " // site", members, dispose: false),
        "NAM1004");

    private static async Task AssertCompilerErrorAsync(string source, string code)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source, null).ConfigureAwait(false);
        Assert.Contains(diagnostics, item => item.Severity == DiagnosticSeverity.Error
            && string.Equals(item.Id, code, StringComparison.Ordinal));
    }

    private static async Task AssertSiteErrorAsync(
        string source,
        string? expectedId,
        string? library = null)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source, library).ConfigureAwait(false);
        string all = string.Join(Environment.NewLine, diagnostics);

        // "Impossible by language" would show up here; the failing CS ID names it.
        Assert.True(
            !diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error
                && item.Id.StartsWith("CS", StringComparison.Ordinal)),
            all);

        string[] lines = source.Split('\n');
        Diagnostic[] atSite = diagnostics
            .Where(item => item.Severity == DiagnosticSeverity.Error
                && item.Id.StartsWith("NAM", StringComparison.Ordinal)
                && item.Location.IsInSource
                && lines[item.Location.GetLineSpan().StartLinePosition.Line]
                    .Contains(Site, StringComparison.Ordinal))
            .ToArray();
        Assert.True(atSite.Length > 0, "No NAM error on a site line. All diagnostics:" + Environment.NewLine + all);
        if (expectedId is not null)
        {
            Assert.Contains(atSite, item => string.Equals(item.Id, expectedId, StringComparison.Ordinal));
        }
    }

    private static async Task AssertCleanAsync(string source)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source, null).ConfigureAwait(false);
        Assert.True(
            !diagnostics.Any(item => item.Severity == DiagnosticSeverity.Error
                || item.Id.StartsWith("NAM", StringComparison.Ordinal)),
            string.Join(Environment.NewLine, diagnostics));
    }

    // Like AnalyzerContractTests.AnalyzeAsync but keeps compiler diagnostics and can add a separately emitted
    // library, so the analyzer sees its methods as metadata only.
    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source, string? library)
    {
        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        string trusted = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string
            ?? throw new InvalidOperationException("The test host did not expose trusted platform assemblies.");
        List<MetadataReference> references =
        [
            ..trusted.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)),
            MetadataReference.CreateFromFile(typeof(NativeConcurrentPool<int>).Assembly.Location),
        ];

        if (library is not null)
        {
            CSharpCompilation lib = CSharpCompilation.Create(
                "AliasExternalLibrary",
                [CSharpSyntaxTree.ParseText(library, parseOptions)],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using MemoryStream image = new();
            Microsoft.CodeAnalysis.Emit.EmitResult emitted = lib.Emit(image);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
            references.Add(MetadataReference.CreateFromImage(image.ToArray()));
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            "NativeAllocationAliasContract",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeBuilderWriteAnalyzer(),
                new NativeLeaseStateAnalyzer(),
                new NativeSpanLifetimeAnalyzer()));
        return await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(true);
    }
}
