using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class SpanEndRowTests
{
    private const string Usings =
        "using System; using System.Threading; using System.Collections.Generic; using System.Collections.Concurrent; using Supprocom.NativeAllocationManagement;";

    [Theory]
    [InlineData(
        "ArenaResetInLambda",
        """
        using NativeArena arena = new(); Action reset = () => arena.Reset();
        Span<int> s = arena.Scratch<int>(4, 0).AsSpan();
        reset();
        s[0] = 1;
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetThroughDelegateField",
        """
        sealed class O : IDisposable { public void Dispose() => _arena.Dispose(); private readonly NativeArena _arena = new(); private readonly Action _reset; public O() { _reset = _arena.Reset; } public void F() {
        Span<int> s = _arena.Scratch<int>(4, 0).AsSpan();
        _reset();
        s[0] = 1; } }
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetInLocalFunction",
        """
        using NativeArena arena = new(); void Reset() => arena.Reset();
        Span<int> s = arena.Scratch<int>(4, 0).AsSpan();
        Reset();
        s[0] = 1;
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetInOperator",
        """
        sealed class O : IDisposable { public void Dispose() => Arena.Dispose(); public readonly NativeArena Arena = new(); public static O operator +(O o, int n) { o.Arena.Reset(); return o; } static void F(O o) {
        Span<int> s = o.Arena.Scratch<int>(4, 0).AsSpan();
        _ = o + 1;
        s[0] = 1; } }
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetInConversion",
        """
        sealed class O : IDisposable { public void Dispose() => Arena.Dispose(); public readonly NativeArena Arena = new(); public static implicit operator int(O o) { o.Arena.Reset(); return 0; } static void F(O o) {
        Span<int> s = o.Arena.Scratch<int>(4, 0).AsSpan();
        int n = o;
        s[0] = n; } }
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetInDeconstruct",
        """
        sealed class O : IDisposable { public void Dispose() => Arena.Dispose(); public readonly NativeArena Arena = new(); public void Deconstruct(out int a, out int b) { Arena.Reset(); a = b = 0; } static void F(O o) {
        Span<int> s = o.Arena.Scratch<int>(4, 0).AsSpan();
        (int a, int b) = o;
        s[0] = a + b; } }
        """,
        "NAM1051")]
    [InlineData(
        "ArenaResetInEnumerator",
        """
        sealed class O : IDisposable { public void Dispose() => Arena.Dispose(); public readonly NativeArena Arena = new(); public IEnumerator<int> GetEnumerator() { Arena.Reset(); return new List<int>().GetEnumerator(); } static void F(O o) {
        Span<int> s = o.Arena.Scratch<int>(4, 0).AsSpan();
        foreach (int n in o) { }
        s[0] = 1; } }
        """,
        "NAM1051")]
    [InlineData(
        "RawPointerAfterDispose",
        """
        static class S { static unsafe void F() { using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0);
        int* p = (int*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref lease.AsSpan()[0]);
        lease.Dispose();
        *p = 1; } }
        """,
        "NAM1051")]
    [InlineData(
        "LengthAfterEndIsRight",
        """
        using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0);
        Span<int> s = lease.AsSpan();
        lease.Dispose();
        _ = s.Length;
        """,
        null)]
    [InlineData(
        "IsEmptyAfterEndIsRight",
        """
        using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0);
        Span<int> s = lease.AsSpan();
        lease.Dispose();
        _ = s.IsEmpty;
        """,
        null)]
    [InlineData(
        "Utf8ReaderCountAfterEndIsRight",
        """
        static class S { static long F() { using NativePool<byte> pool = new(); Pooled<byte> lease = pool.Rent(2, 48);
        System.Text.Json.Utf8JsonReader r = new(lease.AsSpan()); r.Read();
        lease.Dispose();
        return r.BytesConsumed; } }
        """,
        null)]
    [InlineData(
        "HelperReturnsFirstOfTwoIsRight",
        """
        static class S { static Span<int> First(Span<int> a, Span<int> b) => a; static void F() { using NativePool<int> pool = new(); Pooled<int> x = pool.Rent(4, 0); Pooled<int> y = pool.Rent(4, 0);
        Span<int> s = First(x.AsSpan(), y.AsSpan());
        y.Dispose();
        s[0] = 1; x.Dispose(); } }
        """,
        null)]
    [InlineData(
        "ReadAfterEnd",
        """
        using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0);
        Span<int> s = lease.AsSpan();
        lease.Dispose();
        _ = s[0];
        """,
        "NAM1051")]
    [InlineData(
        "FixedPointerAfterDispose",
        """
        static class S { static unsafe int F() { using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0); int* q;
        fixed (int* p = lease.AsSpan()) { q = p; }
        lease.Dispose();
        return *q; } }
        """,
        "NAM1051")]
    [InlineData(
        "FixedWhileAliveIsRight",
        """
        static class S { static unsafe int F() { using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, 0); int n;
        fixed (int* p = lease.AsSpan()) { n = *p; }
        lease.Dispose();
        return n; } }
        """,
        null)]
    [InlineData(
        "LambdaWithoutResetIsRight",
        """
        using NativeArena arena = new(); Action log = () => Console.WriteLine();
        Span<int> s = arena.Scratch<int>(4, 0).AsSpan();
        log();
        s[0] = 1;
        """,
        null)]
    [InlineData(
        "LambdaResetNeverCalledIsRight",
        """
        using NativeArena arena = new(); Action reset = () => arena.Reset();
        Span<int> s = arena.Scratch<int>(4, 0).AsSpan();
        s[0] = 1;
        reset();
        """,
        null)]
    [InlineData(
        "OperatorWithoutResetIsRight",
        """
        sealed class O : IDisposable { public void Dispose() => Arena.Dispose(); public readonly NativeArena Arena = new(); public static O operator +(O o, int n) => o; static void F(O o) {
        Span<int> s = o.Arena.Scratch<int>(4, 0).AsSpan();
        _ = o + 1;
        s[0] = 1; } }
        """,
        null)]
    public async Task SpanEndRowMatchesExpectation(string name, string body, string? expectedId)
    {
        ArgumentNullException.ThrowIfNull(body);
        string source = body.Contains("class ", StringComparison.Ordinal)
            ? Usings + "\n" + body
            : Usings + " static class Sample { static void Run(bool c, int n) {\n" + body + "\n} }";
        Assert.DoesNotContain(
            AnalyzerContractTests.Compile(source),
            static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        string[] found = AnalyzerContractTests.NativeDiagnostics(diagnostics);
        if (expectedId is null)
        {
            Assert.True(found.Length == 0, $"{name}: {string.Join('\n', diagnostics)}");
        }
        else
        {
            Assert.True(
                found.Contains(expectedId, StringComparer.Ordinal),
                $"{name}: expected {expectedId}, got {string.Join('\n', diagnostics)}");
        }
    }
}
