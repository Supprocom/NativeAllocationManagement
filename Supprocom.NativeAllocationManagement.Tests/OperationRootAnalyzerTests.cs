using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class OperationRootAnalyzerTests
{
    // One line per C# form that reaches a control-flow graph; a form without one is reported as AD0001.
    [Theory]
    [InlineData("using NativePool<int> pool = new(); Action a = () => { using NativePool<int> inner = new(); }; a();", OutputKind.ConsoleApplication)]
    [InlineData("void F() { using NativePool<int> pool = new(); } F();", OutputKind.ConsoleApplication)]
    [InlineData("class C { static bool M(NativePool<int> pool) => pool is null; }")]
    [InlineData("class C { bool P => default(NativePool<int>) is null; }")]
    [InlineData("class C { bool P { get => default(NativePool<int>) is null; set { using NativePool<int> pool = new(); } } }")]
    [InlineData("class C { bool this[NativePool<int> pool] => pool is null; }")]
    [InlineData("class C(NativePool<int> pool = null);")]
    [InlineData("class C { static bool M(NativePool<int> pool = null) => pool is null; }")]
    [InlineData("delegate void D(NativePool<int> pool = null);")]
    [InlineData("class A(bool empty) { public bool Empty => empty; } class B() : A(default(NativePool<int>) is null);")]
    [InlineData("class A(Action run) { public Action Run => run; } class B() : A(() => { using NativePool<int> pool = new(); });")]
    [InlineData("record A(bool Empty); record B() : A(default(NativePool<int>) is null);")]
    [InlineData("class A { public A(bool empty) { } } class B : A { public B() : base(default(NativePool<int>) is null) { } }")]
    [InlineData("class C { public C() => Run(() => { using NativePool<int> pool = new(); }); static void Run(Action a) => a(); }")]
    [InlineData("class C { ~C() { Action a = () => { using NativePool<int> pool = new(); }; a(); } }")]
    [InlineData("class C { public static bool operator !(C c) => default(NativePool<int>) is null; }")]
    [InlineData("class C { public static implicit operator bool(C c) => default(NativePool<int>) is null; }")]
    [InlineData("enum E { A = 1, B = A + 1 }")]
    [InlineData("class C { public event Action E = () => { using NativePool<int> pool = new(); }; }")]
    [InlineData("class C { static readonly Action A = () => { using NativePool<int> pool = new(); }; }")]
    [InlineData("class C { Action P { get; } = () => { using NativePool<int> pool = new(); }; }")]
    [InlineData("[assembly: CLSCompliant(false)] class C { }")]
    [InlineData("class C { static bool M([System.Diagnostics.CodeAnalysis.NotNull] NativePool<int> pool) => pool is null; }")]
    [InlineData("class C { void M() { Action a = () => { void F() { using NativePool<int> pool = new(); } F(); }; a(); } }")]
    [InlineData("class C { void M() { return; Action a = () => { using NativePool<int> pool = new(); }; a(); } }")]
    [InlineData("class C { object M() => from x in new[] { 1 } select default(NativePool<int>) is null; }")]
    public async Task EveryOperationRootHasAGraph(string source, OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            "using System;\nusing System.Linq;\nusing Supprocom.NativeAllocationManagement;\n" + source,
            outputKind,
            treatWarningsAsErrors: true);
        Assert.DoesNotContain(
            diagnostics,
            static d => d.Id == "AD0001"
                || d.Id.StartsWith("NAM", StringComparison.Ordinal)
                || d.Id.StartsWith("CS", StringComparison.Ordinal) && d.DefaultSeverity == DiagnosticSeverity.Error);
    }
}
