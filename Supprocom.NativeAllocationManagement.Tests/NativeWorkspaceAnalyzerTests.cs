using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class NativeWorkspaceAnalyzerTests
{
    [Fact]
    public async Task DisposedWorkspaceCanBeObservedWithoutRestoringPayloadAuthority()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeWorkspace<int> workspace = new(4);
                    workspace.Dispose();
                    _ = workspace.GetStatistics();
                    _ = workspace.CaptureDiagnosticSnapshot();
                }
            }
            """);
        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task DisposedWorkspaceCompoundObservationRetainsConstructionWithoutAuthority()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static bool Run()
                {
                    using (NativeWorkspace<int> workspace = new(4))
                    {
                        workspace.Dispose();
                        NativeOwnerDiagnosticSnapshot snapshot = workspace.CaptureDiagnosticSnapshot();
                        return snapshot.OutstandingNativeBytes == 0
                            && snapshot.PeakOutstandingNativeBytes == 16
                            && workspace.GetStatistics().InitializedPayloadBytes == 0;
                    }
                }
            }
            """);
        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task ObservingDisposedWorkspaceDoesNotAllowAnotherProcess()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeWorkspace<int> workspace = new(4);
                    workspace.Dispose();
                    _ = workspace.GetStatistics();
                    _ = workspace.Process(4, 17, static (values, state) => state);
                }
            }
            """);
        Assert.Contains("NAM1037", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AmbiguousWorkspaceObservationDoesNotBypassItsStateDiagnostic()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool end)
                {
                    using NativeWorkspace<int> workspace = new(4);
                    if (end) workspace.Dispose();
                    _ = workspace.CaptureDiagnosticSnapshot();
                }
            }
            """);
        Assert.Contains("NAM1037", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ClearedWorkspaceBindingCannotObserveTheFormerConstructedControl()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeWorkspace<int> workspace = new(4);
                    workspace.Dispose();
                    workspace = null!;
                    _ = workspace.CaptureDiagnosticSnapshot();
                }
            }
            """);
        Assert.Contains("NAM1037", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task UsingWorkspaceAndBoundedOperationsAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static int Run(NativeConcurrentPool<int> pool)
                {
                    using NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 16);
                    return workspace.Process(
                        16,
                        static values => values.Fill(7),
                        static values => values[0]);
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task ExplicitStateStaticProcessCallbackIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static int Run(NativeConcurrentPool<int> pool)
                {
                    using NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 16);
                    ProcessState state = new(7, 5);
                    return workspace.Process(
                        16,
                        in state,
                        static (values, state) =>
                        {
                            values.Fill(state.Value);
                            int sum = 0;
                            foreach (int value in values)
                            {
                                sum += value;
                            }

                            return sum + state.Addend;
                        });
                }

                private readonly record struct ProcessState(
                    int Value,
                    int Addend);
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
        Assert.DoesNotContain(
            diagnostics,
            static diagnostic => diagnostic.Severity
                == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task ExplicitStateProcessViewCannotEscapeItsCallback()
    {
        const string source =
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                private static Action? retained;

                public static void Run(NativeConcurrentPool<int> pool)
                {
                    using NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 16);
                    workspace.Process(
                        16,
                        7,
                        static (values, state) =>
                        {
                            retained = () => values[0] = state;
                            return 0;
                        });
                }
            }
            """;
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(source);
        ImmutableArray<Diagnostic> compilerDiagnostics =
            AnalyzerContractTests.Compile(source);

        Assert.Contains(
            compilerDiagnostics,
            static diagnostic => diagnostic.Severity
                == DiagnosticSeverity.Error);
        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task ExplicitFinallyDisposalIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(
                    NativeConcurrentPool<int> pool,
                    bool stop)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    try
                    {
                        if (stop)
                        {
                            return;
                        }

                        workspace.Process(
                            8,
                            static values => values.Fill(11),
                            static values => values[0]);
                    }
                    finally
                    {
                        workspace.Dispose();
                    }
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task ScopedReadOnlyHelperBorrowIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static int Run(NativeConcurrentPool<int> pool)
                {
                    using NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    return Read(in workspace);
                }

                private static int Read(
                    scoped in NativeWorkspace<int> workspace)
                {
                    return workspace.Process(
                        8,
                        static values => values.Fill(13),
                        static values => values[0]);
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task PersistentWorkspaceBorrowSurvivesNestedCleanupAndExceptionLoops()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using System.Threading;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(
                    CancellationToken token,
                    bool condition)
                {
                    using NativeConcurrentPool<float> pool = new(
                        preLease: 51_200,
                        returnMemoryOnDispose:
                            NativeMemoryReturn.Free);
                    using NativeWorkspace<float> workspace =
                        new NativeWorkspace<float>(preLease: 51_200);
                    int lastValue = 0;
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            if (!TryTake(out int value))
                            {
                                continue;
                            }

                            lastValue = value;
                            try
                            {
                                if (condition)
                                {
                                    using IDisposable scope = new Scope();
                                    continue;
                                }

                                Action<int> publish = static value =>
                                {
                                    _ = value;
                                };
                                while (!token.IsCancellationRequested
                                    && TryTake(out int batch))
                                {
                                    Generate(in workspace);
                                    publish(batch);
                                }
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception)
                    {
                        _ = lastValue;
                    }
                }

                private static void Generate(
                    scoped in NativeWorkspace<float> workspace)
                {
                    workspace.Process(
                        51_200,
                        static values => values.Fill(1),
                        static values => values[0]);
                }

                private static bool TryTake(out int value)
                {
                    value = 1;
                    return true;
                }

                private sealed class Scope : IDisposable
                {
                    public void Dispose()
                    {
                    }
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task WorkspaceCopyIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    NativeWorkspace<int> alias = workspace;
                    alias.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1036", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task IncompleteWorkspaceLifetimeIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(
                    NativeConcurrentPool<int> pool,
                    bool dispose)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    if (dispose)
                    {
                        workspace.Dispose();
                    }
                }
            }
            """);

        Assert.Contains("NAM1038", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task UseAfterDisposalAndDoubleDisposalAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    workspace.Dispose();
                    _ = workspace.Capacity;
                    workspace.Dispose();
                }
            }
            """);

        Assert.Equal(
            2,
            NativeDiagnostics(diagnostics).Count(
                id => string.Equals(id, "NAM1037", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task FactoryEscapesAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static NativeWorkspace<int> Return(
                    NativeConcurrentPool<int> pool)
                {
                    return new NativeWorkspace<int>(preLease: 8);
                }

                public static void Discard(NativeConcurrentPool<int> pool)
                {
                    _ = new NativeWorkspace<int>(preLease: 8);
                    Drop(new NativeWorkspace<int>(preLease: 8));
                }

                private static void Drop(
                    NativeWorkspace<int> workspace)
                {
                    workspace.Dispose();
                }
            }
            """);

        Assert.Equal(
            3,
            NativeDiagnostics(diagnostics).Count(
                id => string.Equals(id, "NAM1039", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("NativeWorkspace<int> workspace")]
    [InlineData("in NativeWorkspace<int> workspace")]
    [InlineData("scoped ref NativeWorkspace<int> workspace")]
    [InlineData("out NativeWorkspace<int> workspace")]
    public async Task UnsupportedParameterShapesAreRejected(
        string parameter)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            $$"""
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Use({{parameter}})
                {
                }
            }
            """);

        Assert.Contains("NAM1040", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task BorrowedWorkspaceDisposalAndCopyAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Use(
                    scoped in NativeWorkspace<int> workspace)
                {
                    NativeWorkspace<int> alias = workspace;
                    workspace.Dispose();
                    alias.Dispose();
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1036", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1037", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ClosureCaptureIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run(NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    Action action = () => workspace.Reset();
                    action();
                    workspace.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1036", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task WorkspaceReturnAndRefStructStorageAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public ref struct WorkspaceHolder
            {
                public NativeWorkspace<int> Value;
            }

            public static class Sample
            {
                public static NativeWorkspace<int> Return(
                    NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    return workspace;
                }

                public static void Store(NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    WorkspaceHolder holder = default;
                    holder.Value = workspace;
                    workspace.Dispose();
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1036", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1038", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task WorkspaceAcrossAsyncSuspensionIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static async Task Run(NativeConcurrentPool<int> pool)
                {
                    NativeWorkspace<int> workspace =
                        new NativeWorkspace<int>(preLease: 8);
                    await Task.Yield();
                    workspace.Dispose();
                }
            }
            """);

        Assert.Contains("NAM1036", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task SealedWorkerFieldWithDirectCleanupIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Worker : IDisposable
            {
                private readonly NativeWorkspace<int> workspace = new(
                    preLease: 153_600);

                public long Build(int seed)
                {
                    long result = 0;
                    for (int build = 0; build < 1_179; build++)
                    {
                        result += workspace.Process(
                            153_600,
                            seed + build,
                            static (values, value) =>
                            {
                                values.Fill(value);
                                return (long)values[0] + values[^1];
                            });
                    }

                    return result;
                }

                public void Dispose() => workspace.Dispose();
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task WorkspaceFieldWithoutDirectCleanupIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Worker : IDisposable
            {
                private readonly NativeWorkspace<int> workspace = new(
                    preLease: 16);

                public void Dispose()
                {
                }
            }
            """);

        Assert.Contains("NAM1039", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task StaticWorkspaceFieldIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public static class Worker
            {
                private static readonly NativeWorkspace<int> workspace =
                    new(preLease: 16);
            }
            """);

        Assert.Contains("NAM1039", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ProvenWorkspaceFieldCannotEscapeOrAlias()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Worker : IDisposable
            {
                private readonly NativeWorkspace<int> workspace = new(
                    preLease: 16);

                public NativeWorkspace<int> Expose() => workspace;

                public void Alias()
                {
                    NativeWorkspace<int> copy = workspace;
                    copy.Dispose();
                }

                public void Dispose() => workspace.Dispose();
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.True(
            ids.Count(id => string.Equals(id, "NAM1036", StringComparison.Ordinal)) >= 2,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task ProvenWorkspaceFieldCannotEnterNestedCallback()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Worker : IDisposable
            {
                private readonly NativeWorkspace<int> workspace = new(
                    preLease: 16);

                public void Capture()
                {
                    Action action = () => workspace.Reset();
                    action();
                }

                public void Dispose() => workspace.Dispose();
            }
            """);

        Assert.Contains("NAM1036", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ThreadLocalDisposalIsNotWorkspaceCleanup()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using System.Threading;
            using Supprocom.NativeAllocationManagement;

            public sealed class Worker : IDisposable
            {
                private readonly NativeWorkspace<int> workspace = new(
                    preLease: 16);
                private readonly ThreadLocal<int> values = new();

                public void Dispose() => values.Dispose();
            }
            """);

        Assert.Contains("NAM1039", NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source) =>
        AnalyzerContractTests.AnalyzeAsync(source);

    private static string[] NativeDiagnostics(
        ImmutableArray<Diagnostic> diagnostics) =>
        AnalyzerContractTests.NativeDiagnostics(diagnostics);

    private static void AssertNoNativeDiagnostics(
        ImmutableArray<Diagnostic> diagnostics)
    {
        Assert.True(
            NativeDiagnostics(diagnostics).Length == 0,
            string.Join(Environment.NewLine, diagnostics));
    }
}
