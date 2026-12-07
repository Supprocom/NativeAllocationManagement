using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ConcurrentPooledStateAnalyzerTests
{
    [Fact]
    public async Task StaticApplicationStateAndExactSourceCallbackAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public sealed class Renderer
            {
                public int Build(
                    Workspace workspace,
                    Span<int> values) =>
                    values[0] + workspace.Offset;
            }

            public sealed class Workspace
            {
                public int Offset { get; init; }
            }

            public readonly record struct ProcessState(
                Renderer Renderer,
                Workspace Workspace);

            public static class Sample
            {
                public static int Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        2,
                        static writer => writer.Fill(7));
                    ProcessState state = new(
                        new Renderer(),
                        new Workspace { Offset = 5 });
                    return values.Process(
                        2,
                        in state,
                        static (view, current) =>
                            current.Renderer.Build(
                                current.Workspace,
                                view.AsSpan()));
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task NamedCallbackAndNestedScopedHelpersAreAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                public static int Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        2,
                        static writer => writer.Fill(11));
                    ProcessState state = new(3);
                    return values.Process(
                        2,
                        in state,
                        Process);
                }

                private static int Process(
                    scoped NativeLeaseView<int> view,
                    ProcessState state) =>
                    Nested(view, in state);

                private static int Nested(
                    scoped NativeLeaseView<int> view,
                    scoped in ProcessState state) =>
                    view[0] + state.Offset;
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task StackBoundStateIsAccepted()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public readonly ref struct ProcessState
            {
                public ProcessState(ReadOnlySpan<int> values)
                {
                    Values = values;
                }

                public ReadOnlySpan<int> Values { get; }
            }

            public static class Sample
            {
                public static int Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    Span<int> source = stackalloc int[1];
                    source[0] = 13;
                    ProcessState state = new(source);
                    return values.Process(
                        1,
                        in state,
                        static (view, current) =>
                            view[0] + current.Values[0]);
                }
            }
            """);

        AssertNoNativeDiagnostics(diagnostics);
    }

    [Fact]
    public async Task CapturingAndIndirectCallbacksAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                public static void Run(bool first)
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    int captured = 3;
                    _ = values.Process(
                        1,
                        in state,
                        (view, current) =>
                            view[0] + current.Offset + captured);

                    NativeLeaseStateFunc<int, ProcessState, int> stored =
                        Direct;
                    _ = values.Process(1, in state, stored);
                    _ = values.Process(
                        1,
                        in state,
                        Identity(Direct));
                    _ = values.Process(
                        1,
                        in state,
                        first ? Direct : stored);
                }

                private static int Direct(
                    scoped NativeLeaseView<int> view,
                    ProcessState state) =>
                    view[0] + state.Offset;

                private static NativeLeaseStateFunc<int, ProcessState, int>
                    Identity(
                        NativeLeaseStateFunc<int, ProcessState, int>
                            callback) =>
                    callback;
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics)
                .Count(id => string.Equals(id, "NAM1047", StringComparison.Ordinal)) >= 4,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task AsyncAndIteratorCallbacksAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    _ = values.Process(
                        1,
                        in state,
                        Async);
                    _ = values.Process(
                        1,
                        in state,
                        Iterate);
                }

                private static async Task<int> Async(
                    NativeLeaseView<int> view,
                    ProcessState state)
                {
                    await Task.Yield();
                    return view[0] + state.Offset;
                }

                private static IEnumerable<int> Iterate(
                    NativeLeaseView<int> view,
                    ProcessState state)
                {
                    yield return view[0] + state.Offset;
                }
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics)
                .Count(id => string.Equals(id, "NAM1047", StringComparison.Ordinal)) >= 2,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task OwnerBearingStatesAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct DirectState(
                NativeConcurrentPool<int> Pool);

            public readonly record struct NestedState(DirectState Owner);

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    DirectState direct = new(pool);
                    NestedState nested = new(direct);
                    (int Value, NativeConcurrentPool<int> Pool) tuple =
                        (1, pool);
                    _ = values.Process(
                        1,
                        in direct,
                        static (view, _) => view[0]);
                    _ = values.Process(
                        1,
                        in nested,
                        static (view, _) => view[0]);
                    _ = values.Process(
                        1,
                        in tuple,
                        static (view, _) => view[0]);
                }
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics)
                .Count(id => string.Equals(id, "NAM1048", StringComparison.Ordinal)) >= 3,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task StateAliasStorageBoxAndReturnAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                private static object? retained;

                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    _ = values.Process(
                        1,
                        in state,
                        static (view, current) =>
                        {
                            ProcessState alias = current;
                            retained = current;
                            object boxed = current;
                            Store(current);
                            _ = alias;
                            _ = boxed;
                            return current;
                        });
                }

                private static void Store(ProcessState state)
                {
                }
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics)
                .Count(id => string.Equals(id, "NAM1049", StringComparison.Ordinal)) >= 4,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task ViewAliasAndUnscopedForwardingAreRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    _ = values.Process(
                        1,
                        in state,
                        static (view, current) =>
                        {
                            NativeLeaseView<int> alias = view;
                            Store(view);
                            _ = alias;
                            return Echo(view)[0] + current.Offset;
                        });
                }

                private static void Store(NativeLeaseView<int> view)
                {
                }

                private static NativeLeaseView<int> Echo(
                    NativeLeaseView<int> view) =>
                    view;
            }
            """);

        Assert.True(
            NativeDiagnostics(diagnostics)
                .Count(id => string.Equals(id, "NAM1024", StringComparison.Ordinal)) >= 3,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task NestedCallbacksCannotCaptureStateOrView()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    _ = values.Process(
                        1,
                        in state,
                        static (view, current) =>
                        {
                            Func<int> stateCapture = () => current.Offset;
                            Func<int> viewCapture = () => view[0];
                            return stateCapture() + viewCapture();
                        });
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1049", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1024", ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task NestedHelpersCannotStoreOrReturnAuthority()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;

            public readonly record struct ProcessState(int Offset);

            public static class Sample
            {
                private static object? retained;

                public static void Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(
                        1,
                        static writer => writer.Fill(1));
                    ProcessState state = new(2);
                    _ = values.Process(
                        1,
                        in state,
                        static (view, current) =>
                            Nested(view, in current));
                }

                private static int Nested(
                    scoped NativeLeaseView<int> view,
                    scoped in ProcessState state)
                {
                    retained = state;
                    NativeLeaseView<int> alias = view;
                    _ = alias;
                    return view[0];
                }
            }
            """);

        string[] ids = NativeDiagnostics(diagnostics);
        Assert.Contains("NAM1049", ids, StringComparer.Ordinal);
        Assert.Contains("NAM1024", ids, StringComparer.Ordinal);
    }

    // Library types reach the analyzer as metadata (reference assembly); private fields are the only place a lease hides.
    private const string LibrarySource = """
        using System;
        using Supprocom.NativeAllocationManagement;
        namespace Library;

        public ref struct LeaseHolder
        {
            private ConcurrentPooled<int> _lease;
            public LeaseHolder(ConcurrentPooled<int> lease) { _lease = lease; }
        }

        public ref struct Box<T> where T : allows ref struct
        {
            private T _value;
            public Box(T value) { _value = value; }
        }

        public unsafe ref struct SpanHolder
        {
            private ReadOnlySpan<int> _values;
            private object _boxed;
            private int[] _array;
            private int* _pointer;
            public SpanHolder(ReadOnlySpan<int> values) { _values = values; _boxed = null; _array = null; _pointer = null; }
        }
        """;

    [Fact]
    public async Task DelegateFormRejectsLeaseInState() =>
        Assert.Equal(1, await CountAsync(
            "_ = values.Process(1, in other, static (view, _) => view[0]);"));

    // Passed silently before: IsLeaseStateProcess required Parameters.Length == 3 (a callback), so the 2-parameter processor Process never reached the state check.
    [Fact]
    public async Task ProcessorFormRejectsLeaseInState() =>
        Assert.Equal(1, await CountAsync(
            "_ = values.Process<ConcurrentPooled<int>, int, Sum<ConcurrentPooled<int>>>(1, in other);"));

    // Passed silently before: besides IsLeaseStateProcess, AnalyzeInvocation returned when no callback argument existed
    // (callbackArgument?.Parameter?.Type is not INamedTypeSymbol ... return), which skipped the state check for any processor call.
    [Fact]
    public async Task ProcessorFormWithoutCallbackRejectsPoolInState() =>
        Assert.Equal(1, await CountAsync(
            "_ = values.Process<NativeConcurrentPool<int>, int, Sum<NativeConcurrentPool<int>>>(1, in pool);"));

    [Fact]
    public async Task SourceRefStructsHoldingLeaseAreRejectedByBothForms() =>
        Assert.Equal(2, await CountAsync(
            """
            SourceHolder holder = new() { Lease = other };
            SourceOuter outer = new() { Inner = holder };
            _ = values.Process(1, in holder, static (view, _) => view[0]);
            _ = values.Process<SourceOuter, int, Sum<SourceOuter>>(1, in outer);
            """,
            types: """
            public ref struct SourceHolder { public ConcurrentPooled<int> Lease; }
            public ref struct SourceOuter { public SourceHolder Inner; }
            """));

    // Passed silently before: IsOwnerBearingState walked fields only for types with a source location
    // (!named.Locations.Any(location => location.IsInSource) returned false), so a lease in a metadata ref struct was invisible
    // to both forms. The private field survives in the reference assembly the harness emits.
    [Fact]
    public async Task MetadataRefStructsHoldingLeaseAreRejected() =>
        Assert.Equal(3, await CountAsync(
            """
            LeaseHolder holder = new(other);
            Box<ConcurrentPooled<int>> box = new(other);
            _ = values.Process(1, in holder, static (view, _) => view[0]);
            _ = values.Process<LeaseHolder, int, Sum<LeaseHolder>>(1, in holder);
            _ = values.Process<Box<ConcurrentPooled<int>>, int, Sum<Box<ConcurrentPooled<int>>>>(1, in box);
            """));

    [Fact]
    public async Task GenericHelperStateIsRejectedByBothForms() =>
        Assert.Equal(2, await CountAsync(
            "_ = 0;",
            members: """
            private static int ByDelegate<TState>(ConcurrentPooled<int> lease, in TState state)
                where TState : allows ref struct =>
                lease.Process(1, in state, static (view, _) => view[0]);

            private static int ByProcessor<TState>(ConcurrentPooled<int> lease, in TState state)
                where TState : allows ref struct =>
                lease.Process<TState, int, Sum<TState>>(1, in state);
            """));

    [Fact]
    public async Task LeaseReachedThroughStateCannotBeProcessedOrDisposedInCallback() =>
        Assert.Equal(3, await CountAsync(
            """
            _ = values.Process(1, in other, static (view, lease) => lease.Process(1, in Zero, static (inner, _) => inner[0]));
            _ = values.Process(1, in other, static (view, lease) => { lease.Dispose(); return 0; });
            _ = values.Process<ConcurrentPooled<int>, int, DisposeProcessor>(1, in other);
            """,
            types: """
            public readonly struct DisposeProcessor : INativeSpanProcessor<int, ConcurrentPooled<int>, int>
            {
                public static int Invoke(scoped Span<int> values, scoped in ConcurrentPooled<int> state)
                {
                    state.Dispose();
                    return 0;
                }
            }
            """,
            members: "private static readonly int Zero = 0;"));

    // BCL ref structs (ReadOnlySpan, Utf8JsonReader) hold object, pointer and array fields: only ref-like or NAM fields are descended.
    [Fact]
    public async Task StateWithoutLeaseOrPoolIsAcceptedByProcessorAndDelegateForms() =>
        Assert.Equal(0, await CountAsync(
            """
            int plain = 3;
            ReadOnlySpan<int> data = new int[] { 1 };
            SourceSpans source = new() { Values = data };
            SpanHolder held = new(data);
            Utf8JsonReader reader = new(ReadOnlySpan<byte>.Empty);
            _ = values.Process<int, int, Sum<int>>(1, in plain);
            _ = values.Process<ReadOnlySpan<int>, int, Sum<ReadOnlySpan<int>>>(1, in data);
            _ = values.Process<SourceSpans, int, Sum<SourceSpans>>(1, in source);
            _ = values.Process<SpanHolder, int, Sum<SpanHolder>>(1, in held);
            _ = values.Process<Utf8JsonReader, int, Sum<Utf8JsonReader>>(1, in reader);
            _ = values.Process(1, in held, static (view, _) => view[0]);
            """,
            types: "public ref struct SourceSpans { public ReadOnlySpan<int> Values; }"));

    private static async Task<int> CountAsync(
        string body,
        string types = "",
        string members = "") =>
        NativeDiagnostics(await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using System.Text.Json;
            using Library;
            using Supprocom.NativeAllocationManagement;

            {{types}}

            public readonly struct Sum<TState> : INativeSpanProcessor<int, TState, int>
                where TState : allows ref struct
            {
                public static int Invoke(scoped Span<int> values, scoped in TState state) => values.Length;
            }

            public static class Sample
            {
                public static int Run()
                {
                    using NativeConcurrentPool<int> pool = new();
                    using ConcurrentPooled<int> values = pool.Rent(2, static writer => writer.Fill(1));
                    using ConcurrentPooled<int> other = pool.Rent(2, static writer => writer.Fill(1));
                    {{body}}
                    return 0;
                }

                {{members}}
            }
            """,
            librarySource: LibrarySource).ConfigureAwait(false))
            .Count(id => string.Equals(id, "NAM1048", StringComparison.Ordinal));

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
