#pragma warning disable HLQ005 // Xunit.Assert.Single enforces required cardinality; First would hide duplicate outputs.
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Supprocom.NativeAllocationManagement.Generators;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeObjectGeneratorTests
{
    private const string Sample = """
        using Supprocom.NativeAllocationManagement;

        namespace Sample;

        [NativeObject]
        public partial class Order
        {
            public int Id;
            public long Total;
            public System.DayOfWeek Day;
            public static int Count;
            public const int Limit = 3;
        }
        """;

    [Fact]
    public void ValueFieldsEmitSafeDataViewExtensionsAndConversionsInDeclarationOrder()
    {
        (ImmutableArray<GeneratedSourceResult> sources, ImmutableArray<Diagnostic> diagnostics) = Run(Sample);

        Assert.Empty(diagnostics);
        GeneratedSourceResult generated = Assert.Single(sources);
        Assert.Equal("Sample.Order.NativeObject.g.cs", generated.HintName);
        string text = generated.SourceText.ToString();
        Assert.DoesNotContain("unsafe", text, StringComparison.Ordinal);
        Assert.Contains("public partial class Order : global::Supprocom.NativeAllocationManagement.INativeObject<global::Sample.Order>", text, StringComparison.Ordinal);
        Assert.Contains("public struct OrderData", text, StringComparison.Ordinal);
        Assert.Contains("public int @Id;\n    /// <summary>The value of <see cref=\"Order.@Total\"/>.</summary>\n    public long @Total;\n    /// <summary>The value of <see cref=\"Order.@Day\"/>.</summary>\n    public global::System.DayOfWeek @Day;", text, StringComparison.Ordinal);
        Assert.Contains("public readonly ref struct OrderView", text, StringComparison.Ordinal);
        Assert.Contains("public global::Sample.Order ToObject()", text, StringComparison.Ordinal);
        Assert.Contains("public static class OrderNativeObjectExtensions", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalNamespaceInternalClassEmitsInternalTypes()
    {
        (ImmutableArray<GeneratedSourceResult> sources, _) = Run(
            "using Supprocom.NativeAllocationManagement; [NativeObject] internal partial class Cell { public byte Value; }");

        string text = Assert.Single(sources).SourceText.ToString();
        Assert.Equal("Cell.NativeObject.g.cs", sources[0].HintName);
        Assert.DoesNotContain("namespace ", text, StringComparison.Ordinal);
        Assert.Contains("internal struct CellData", text, StringComparison.Ordinal);
        Assert.Contains("internal readonly ref struct CellView", text, StringComparison.Ordinal);
        Assert.Contains("internal static class CellNativeObjectExtensions", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratedCodeCompilesWithoutAnyDiagnosticsEvenWithoutAllowUnsafe()
    {
        string complex = """
            using System.Collections.Generic;
            using Supprocom.NativeAllocationManagement;

            namespace Sample;

            [NativeObject]
            public partial class Customer
            {
                public long Id;
                [NativeText(16)]
                public string Code = "";
                public string Name = "";
            }

            [NativeObject]
            public partial class Order
            {
                public long Id;
                [NativeText(12)]
                public string Symbol = "";
                public Customer? Owner;
                public Order? Next;
                public List<int> Quantities = new();
                public List<Customer> Watchers = new();
            }
            """;
        (_, ImmutableArray<Diagnostic> generatorDiagnostics, Compilation output) = RunWithCompilation(complex, allowUnsafe: false);

        Assert.Empty(generatorDiagnostics);
        Assert.DoesNotContain(output.GetDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error
            || d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void GeneratedViewReadsWritesBorrowsAndConvertsOnPoolArenaAndRegion()
    {
        using NativePool<NativeObjectFixtureData> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeRef<NativeObjectFixture> handle = pool.New();
        NativeObjectFixtureView view = pool.Get(handle);

        view.Id = 7;
        view.Total = 1L << 40;
        view.Weight = 2.5;
        view.Kind = NativeObjectFixtureKind.Second;
        view.Access(3, static (ref NativeObjectFixtureData d, int add) => d.Id += add);

        Assert.Equal(10, view.Id);
        Assert.Equal(1L << 40, view.Total);
        Assert.Equal(2.5, view.Weight);
        Assert.Equal(NativeObjectFixtureKind.Second, view.Kind);
        Assert.Throws<ArgumentNullException>(() => pool.Get(handle).Access(0, null!));

        NativeObjectFixture copy = view.ToObject();
        Assert.Equal(10, copy.Id);
        Assert.Equal(1L << 40, copy.Total);
        Assert.Equal(2.5, copy.Weight);
        Assert.Equal(NativeObjectFixtureKind.Second, copy.Kind);
        pool.Free(handle);
    }

    [Fact]
    public void FailedPoolConversionReturnsWhatItTook()
    {
        using NativePool<NativeObjectTextFixtureData> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        using NativePool<byte> bytes = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        NativeObjectTextFixture source = new() { Name = "taken first", Code = "too long" };

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = pool.From(source, bytes); });

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, bytes.CurrentAllocationRecordCountForTest);
    }

    [Theory]
    [InlineData("public object Box;", "NAM1054")]
    [InlineData("public dynamic Dyn;", "NAM1054")]
    [InlineData("public int[] Items;", "NAM1054")]
    [InlineData("public System.IDisposable Service;", "NAM1054")]
    [InlineData("public System.Collections.Generic.List<object> Items;", "NAM1054")]
    [InlineData("public System.Collections.Generic.Dictionary<int, int> Map;", "NAM1054")]
    [InlineData("public System.Action Callback;", "NAM1054")]
    [InlineData("public event System.Action Fired;", "NAM1054")]
    [InlineData("public Unmarked Next;", "NAM1054")]
    [InlineData("public System.ValueTuple<int, string> Pair;", "NAM1054")]
    [InlineData("[NativeText(0)] public string Empty;", "NAM1054")]
    [InlineData("[NativeText(-4)] public string Neg;", "NAM1054")]
    [InlineData("[NativeText(8)] public int NotAString;", "NAM1054")]
    public void FieldsTheGeneratorCannotHoldAreErrors(string field, string id)
    {
        (ImmutableArray<GeneratedSourceResult> sources, ImmutableArray<Diagnostic> diagnostics) = Run(
            "using Supprocom.NativeAllocationManagement; public class Unmarked { } [NativeObject] public partial class Order { public int Id; " + field + " }");

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.DoesNotContain(sources, static s => s.HintName.Contains("Order", StringComparison.Ordinal) || s.HintName.Contains("Derived", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[NativeObject] public class Order { public int Id; }")]
    [InlineData("[NativeObject] public partial class Order<T> { public int Id; }")]
    [InlineData("public static partial class Outer { [NativeObject] public partial class Order { public int Id; } }")]
    [InlineData("[NativeObject] public abstract partial class Order { public int Id; }")]
    [InlineData("public class Base { } [NativeObject] public partial class Order : Base { public int Id; }")]
    [InlineData("[NativeObject] public partial class Base { public int A; } [NativeObject] public partial class Derived : Base { public int B; }")]
    [InlineData("[NativeObject] public partial class Order : System.IDisposable { public int Id; public void Dispose() { } }")]
    [InlineData("[NativeObject] public partial class Order { public int Id; public virtual int Compute() => Id; }")]
    [InlineData("[NativeObject] public partial class Order { public int Id; public override string ToString() => string.Empty; }")]
    public void UnsupportedClassShapesAreErrors(string declaration)
    {
        (ImmutableArray<GeneratedSourceResult> sources, ImmutableArray<Diagnostic> diagnostics) = Run(
            "using Supprocom.NativeAllocationManagement; " + declaration);

        Assert.Equal("NAM1055", Assert.Single(diagnostics).Id);
        Assert.DoesNotContain(sources, static s => s.HintName.Contains("Order", StringComparison.Ordinal) || s.HintName.Contains("Derived", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryUnsupportedFieldIsReported()
    {
        (_, ImmutableArray<Diagnostic> diagnostics) = Run(
            "using Supprocom.NativeAllocationManagement; [NativeObject] public partial class Order { public int[] A; public int Ok; public object B; }");

        Assert.Equal(["NAM1054", "NAM1054"], diagnostics.Select(static d => d.Id), StringComparer.Ordinal);
    }

    [Fact]
    public void TwoRunsEmitIdenticalOutput()
    {
        (ImmutableArray<GeneratedSourceResult> first, _) = Run(Sample);
        (ImmutableArray<GeneratedSourceResult> second, _) = Run(Sample);

        Assert.Equal(first.Select(static s => (s.HintName, Text: s.SourceText.ToString())), second.Select(static s => (s.HintName, Text: s.SourceText.ToString())));
        Assert.Equal((IEnumerable<byte>)first[0].SourceText.GetChecksum(), (IEnumerable<byte>)second[0].SourceText.GetChecksum());
    }

    private static (ImmutableArray<GeneratedSourceResult> Sources, ImmutableArray<Diagnostic> Diagnostics) Run(string source)
    {
        (ImmutableArray<GeneratedSourceResult> sources, ImmutableArray<Diagnostic> diagnostics, _) = RunWithCompilation(source);
        return (sources, diagnostics);
    }

    internal static (ImmutableArray<GeneratedSourceResult> Sources, ImmutableArray<Diagnostic> Diagnostics, Compilation Output) RunWithCompilation(string source, bool allowUnsafe = true)
    {
        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13, DocumentationMode.Diagnose);
        CSharpCompilation compilation = CSharpCompilation.Create(
            "NativeObjectGeneratorContract",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            [.. AnalyzerContractTests.GetTrustedPlatformReferences(), MetadataReference.CreateFromFile(typeof(NativeObjectAttribute).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: allowUnsafe, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriverRunResult result = CSharpGeneratorDriver
            .Create([new NativeObjectGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out _)
            .GetRunResult();
        return (result.Results[0].GeneratedSources, result.Diagnostics, output);
    }
}
