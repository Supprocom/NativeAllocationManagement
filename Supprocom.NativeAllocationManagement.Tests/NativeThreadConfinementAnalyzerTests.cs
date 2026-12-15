using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Supprocom.NativeAllocationManagement.Analyzers;
using Supprocom.NativeAllocationManagement.CodeFixes;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeThreadConfinementAnalyzerTests
{
    private const string ValidWorkerHeader = """
        using System;
        using System.Collections.Concurrent;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Channels;
        using System.Threading.Tasks;
        using Supprocom.NativeAllocationManagement;

        [NativeThreadConfined]
        public sealed class Worker : IDisposable
        {
            private readonly NativePool<int> _pool = new(preLease: 16, returnMemoryOnDispose: NativeMemoryReturn.Free);

            public int Step(int x)
            {
                using Pooled<int> lease = _pool.Rent(4, x);
                return lease.Read(static view => view[0]);
            }

            public void Run() => _ = Step(1);

            public void Dispose() => _pool.Dispose();
        }
        """;

    [Theory]
    // T1 (NAM1058): holder declaration & primary-constructor capture
    [InlineData("NAM1058", """
        public sealed class UnmarkedHolder : IDisposable
        {
            private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            public void Dispose() => _pool.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        public struct UnmarkedStructHolder : IDisposable
        {
            private readonly NativeArena _arena;
            public UnmarkedStructHolder(int bytes) => _arena = new(bytes, NativeMemoryReturn.Free);
            public void Dispose() => _arena.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        [NativeThreadConfined]
        public class UnsealedHolder : IDisposable
        {
            private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            public void Dispose() => _pool.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        [NativeThreadConfined]
        public sealed class MutableFieldHolder : IDisposable
        {
            private NativeArena _arena = new(64, NativeMemoryReturn.Free);
            public void Dispose() => _arena.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        [NativeThreadConfined]
        public sealed class PrimaryCtorHolder(NativePool<int> pool) : IDisposable
        {
            public int Use()
            {
                using Pooled<int> lease = pool.Rent(4, 1);
                return lease.Read(static v => v[0]);
            }
            public void Dispose() => pool.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        public sealed class OuterUnmarked : IDisposable
        {
            private readonly Worker _inner = new();
            public void Dispose() => _inner.Dispose();
        }
        """)]
    [InlineData("NAM1058", """
        [NativeThreadConfined]
        public sealed class AutoPropertyHolder : IDisposable
        {
            public NativeUtf8Table Table { get; set; } = new();
            public void Dispose() => Table.Dispose();
        }
        """)]
    // T2/T3 (NAM1059): captures, method groups, query syntax, await, yield
    [InlineData("NAM1059", """
        public static class CaseLambdaCapture
        {
            public static Action Make()
            {
                using Worker w = new();
                return () => w.Run();
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseAnonymousMethodCapture
        {
            public static Action Make()
            {
                using Worker w = new();
                return delegate { w.Run(); };
            }
        }
        """)]
    [InlineData("NAM1059", """
        [NativeThreadConfined]
        public sealed class CaseCaptureThis : IDisposable
        {
            private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            public Action Capture() => () => _pool.TrimRetainedMemory();
            public void Dispose() => _pool.Dispose();
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseLocalFunctionDelegate
        {
            public static Action Make()
            {
                using Worker w = new();
                void Call() => w.Run();
                return Call;
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseAsyncLocalFunctionCapture
        {
            public static Task Make()
            {
                using Worker w = new();
                async Task CallAsync() { await Task.Yield(); w.Run(); }
                return CallAsync();
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseMethodGroupThread
        {
            public static Thread Start()
            {
                using Worker w = new();
                return new Thread(w.Run);
            }
        }
        """)]
    [InlineData("NAM1059", """
        [NativeThreadConfined]
        public sealed class CaseMethodGroupThis : IDisposable
        {
            private readonly NativeArena _arena = new(64, NativeMemoryReturn.Free);
            public Action Bind() => _arena.Reset;
            public void Dispose() => _arena.Dispose();
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseQuerySyntaxCapture
        {
            public static int[] Query(int[] items)
            {
                using Worker w = new();
                return (from item in items where item > 0 select w.Step(item)).ToArray();
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseUsingAcrossAwait
        {
            public static async Task RunAsync()
            {
                using Worker w = new();
                _ = w.Step(1);
                await Task.Yield();
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseLocalUsedAfterAwait
        {
            public static async Task RunAsync()
            {
                Worker w = new();
                await Task.Yield();
                w.Dispose();
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseAsyncParameter
        {
            public static async Task RunAsync(Worker w)
            {
                _ = w.Step(1);
                await Task.Yield();
            }
        }
        """)]
    [InlineData("NAM1059", """
        [NativeThreadConfined]
        public sealed class CaseAsyncInstanceOnHolder : IDisposable
        {
            private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            public async Task RunAsync()
            {
                await Task.Yield();
                _ = _pool.TrimRetainedMemory();
            }
            public void Dispose() => _pool.Dispose();
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseUsingAcrossYield
        {
            public static IEnumerable<int> Seq()
            {
                using Worker w = new();
                yield return w.Step(1);
                yield return w.Step(2);
            }
        }
        """)]
    [InlineData("NAM1059", """
        public static class CaseIteratorParameter
        {
            public static IEnumerable<int> Seq(Worker w)
            {
                yield return w.Step(1);
            }
        }
        """)]
    // T4 (NAM1061): static storage, [ThreadStatic], finalizers (D7)
    [InlineData("NAM1061", """
        public static class CaseStaticOwner
        {
            private static readonly NativePool<int> Pool = new();
        }
        """)]
    [InlineData("NAM1061", """
        public static class CaseThreadStaticOwner
        {
            [ThreadStatic]
            private static NativeArena? t_arena;
        }
        """)]
    [InlineData("NAM1061", """
        public static class CaseStaticHolder
        {
            public static Worker Instance { get; } = new();
        }
        """)]
    [InlineData("NAM1061", """
        [NativeThreadConfined]
        public sealed class CaseHolderFinalizer : IDisposable
        {
            private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
            ~CaseHolderFinalizer() { }
            public void Dispose() => _pool.Dispose();
        }
        """)]
    [InlineData("NAM1061", """
        public sealed class CaseFinalizerTouchesSharedPool
        {
            ~CaseFinalizerTouchesSharedPool()
            {
                using Pooled<int> lease = NativePool<int>.Shared.Rent(4, 0);
            }
        }
        """)]
    // T2/T3 (NAM1060): arrays, collections, tuples, boxes, interfaces, object, dynamic, generics, ref/out, return/alias
    [InlineData("NAM1060", """
        public static class CaseArray
        {
            public static void Run()
            {
                Worker[] arr = new Worker[2];
                _ = arr;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseCollection
        {
            public static void Run()
            {
                List<Worker> list = new();
                _ = list;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseTuple
        {
            public static void Run()
            {
                using Worker w = new();
                var pair = (w, 42);
                _ = pair.Item2;
            }
        }
        """)]
    [InlineData("NAM1060", """
        [NativeThreadConfined]
        public struct StructHolder : IDisposable
        {
            private readonly NativePool<int> _pool;
            public StructHolder(int cap) => _pool = new(cap, NativeMemoryReturn.Free);
            public void Dispose() => _pool.Dispose();
        }
        public static class CaseBoxing
        {
            public static object Box()
            {
                StructHolder h = new(4);
                return h;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseInterfaceConversion
        {
            public static void Run()
            {
                using Worker w = new();
                IDisposable d = w;
                _ = d;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseObjectConversion
        {
            public static void Run()
            {
                using Worker w = new();
                object o = w;
                _ = o;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseDynamicConversion
        {
            public static void Run()
            {
                using Worker w = new();
                dynamic d = w;
                _ = d;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseLazyHolder
        {
            public static void Run()
            {
                Lazy<Worker> lazy = new(() => new Worker());
                _ = lazy;
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseThreadLocalHolder
        {
            public static void Run()
            {
                using ThreadLocal<Worker> tl = new();
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseThreadLocalOwner
        {
            public static void Run()
            {
                using ThreadLocal<NativePool<int>> tl = new();
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseGenericTypeArg
        {
            private static void Accept<T>(T value) => _ = value;
            public static void Run()
            {
                using Worker w = new();
                Accept(w);
            }
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseRefParameter
        {
            public static void Swap(ref Worker a, ref Worker b) => (a, b) = (b, a);
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseOutParameter
        {
            public static void Create(out Worker w) => w = new Worker();
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseReturnHolder
        {
            public static Worker Create() => new();
        }
        """)]
    [InlineData("NAM1060", """
        public static class CaseAliasHolder
        {
            public static void Run()
            {
                using Worker w = new();
                Worker alias = w;
                _ = alias.Step(1);
            }
        }
        """)]
    public async Task RejectsThreadConfinementViolation(string expectedId, string snippet)
    {
        string source = ValidWorkerHeader + Environment.NewLine + snippet;
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        string[] ids = AnalyzerContractTests.NativeDiagnostics(diagnostics);
        Assert.Contains(expectedId, ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task AcceptsDocumentedConfinedAndTransferPatterns()
    {
        string source = ValidWorkerHeader + """

            [NativeThreadConfined]
            public sealed class OuterWorker : IDisposable
            {
                private readonly Worker _inner = new();
                private readonly NativeUtf8Table _table = new();
                private readonly NativeMap<int, int> _map = new(16);

                public int Execute(int x)
                {
                    _ = _table.Add("BTC"u8);
                    _map[x] = _inner.Step(x);
                    return LocalCompute(x);

                    int LocalCompute(int k) => _map[k] + _inner.Step(k);
                }

                public void Dispose()
                {
                    _map.Dispose();
                    _table.Dispose();
                    _inner.Dispose();
                }
            }

            public ref struct StackHolder
            {
                private readonly NativePool<int> _pool = new(4);
                public StackHolder() { }
                public int Sample()
                {
                    using Pooled<int> lease = _pool.Rent(2, 9);
                    return lease.Read(static v => v[0]);
                }
                public void Dispose() => _pool.Dispose();
            }

            public sealed class LayoutEnvelope : IDisposable
            {
                private NativeLayoutOwner? _payload;
                public LayoutEnvelope(int size)
                {
                    NativeLayoutBuilder shape = new(1);
                    NativeLayoutField<byte> field = shape.Add<byte>(size);
                    NativeLayout layout = shape.Build();
                    NativeMemoryBudget budget = new(layout.BackingBytes);
                    if (!layout.TryReserve(budget, out NativeLayoutReservation? permission, out _)) return;
                    NativeLayoutOwner? temp = null;
                    try
                    {
                        temp = NativeLayoutReservation.Activate(ref permission, field, static (w, f) => w.Region(f).Fill(1));
                        _payload = NativeLayoutOwner.Move(ref temp);
                    }
                    finally
                    {
                        temp?.Dispose();
                        permission?.Dispose();
                    }
                }
                public void Dispose() => _payload?.Dispose();
            }

            public static class Patterns
            {
                public static int SynchronousFlow()
                {
                    using OuterWorker outer = new();
                    int a = RunHelper(outer);
                    using (Worker second = new())
                    {
                        a += second.Step(3);
                    }

                    using StackHolder stackHolder = new();
                    return a + stackHolder.Sample();
                }

                private static int RunHelper(OuterWorker worker) => worker.Execute(5);

                public static async Task<int> ReReadSharedPoolAfterAwaitAsync()
                {
                    int before;
                    {
                        using Pooled<int> first = NativePool<int>.Shared.Rent(4, 7);
                        before = first.Read(static v => v[0]);
                    }

                    await Task.Yield();

                    int after;
                    {
                        using Pooled<int> second = NativePool<int>.RentShared(4, 11);
                        after = second.Read(static v => v[0]);
                    }

                    using LayoutEnvelope envelope = new(64);
                    return before + after;
                }
            }
            """;

        Assert.DoesNotContain(
            AnalyzerContractTests.Compile(source),
            static d => d.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public async Task CodeFixAddsNativeThreadConfinedAndSealedToValidHolder()
    {
        const string source = """
            using System;
            using Supprocom.NativeAllocationManagement;

            public class Holder : IDisposable
            {
                private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                public void Dispose() => _pool.Dispose();
            }
            """;

        using AdhocWorkspace workspace = new();
        Document document = CreateDocument(workspace, source);
        ImmutableArray<Diagnostic> before = await AnalyzeDocumentAsync(document);
        Diagnostic[] targets = before.Where(static d => string.Equals(d.Id, "NAM1058", StringComparison.Ordinal)).ToArray();
#pragma warning disable HLQ005
        Diagnostic defect = Assert.Single(targets);
#pragma warning restore HLQ005

        List<CodeAction> actions = [];
        await new NativeOwnershipCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, defect, (action, _) => actions.Add(action), CancellationToken.None));
#pragma warning disable HLQ005
        CodeAction fix = Assert.Single(actions);
        ApplyChangesOperation apply = Assert.Single(
            (await fix.GetOperationsAsync(CancellationToken.None)).OfType<ApplyChangesOperation>().ToArray());
#pragma warning restore HLQ005
        Document updated = apply.ChangedSolution.GetDocument(document.Id)!;
        string updatedText = (await updated.GetTextAsync(CancellationToken.None)).ToString();
        Assert.Contains("[NativeThreadConfined]", updatedText, StringComparison.Ordinal);
        Assert.Contains("sealed class Holder", updatedText, StringComparison.Ordinal);

        Compilation afterCompilation = (await updated.Project.GetCompilationAsync(CancellationToken.None))!;
        Assert.DoesNotContain(afterCompilation.GetDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(await AnalyzeDocumentAsync(updated));
    }

    [Fact]
    public async Task CodeFixDeclinesHolderWithFinalizerOrDerivedClass()
    {
        const string source = """
            using System;
            using Supprocom.NativeAllocationManagement;

            public class BaseHolder : IDisposable
            {
                private readonly NativePool<int> _pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
                ~BaseHolder() { }
                public void Dispose() => _pool.Dispose();
            }
            """;

        using AdhocWorkspace workspace = new();
        Document document = CreateDocument(workspace, source);
        ImmutableArray<Diagnostic> before = await AnalyzeDocumentAsync(document);
        Diagnostic defect = before.First(static d => string.Equals(d.Id, "NAM1058", StringComparison.Ordinal));

        List<CodeAction> actions = [];
        await new NativeOwnershipCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, defect, (action, _) => actions.Add(action), CancellationToken.None));
        Assert.Empty(actions);
    }

    private static Document CreateDocument(AdhocWorkspace workspace, string source)
    {
        string platform = Assert.IsType<string>(AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"));
        ImmutableArray<MetadataReference> references = platform
            .Split(Path.PathSeparator)
            .Append(typeof(NativePool<int>).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
        Project project = workspace.AddProject("ConfinementConsumer", LanguageNames.CSharp)
            .WithParseOptions(new CSharpParseOptions(LanguageVersion.CSharp13))
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithMetadataReferences(references);
        return project.AddDocument("Consumer.cs", SourceText.From(source));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeDocumentAsync(Document document)
    {
        Compilation compilation = (await document.Project.GetCompilationAsync(CancellationToken.None).ConfigureAwait(false))!;
        return await compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeThreadConfinementAnalyzer()))
            .GetAnalyzerDiagnosticsAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
