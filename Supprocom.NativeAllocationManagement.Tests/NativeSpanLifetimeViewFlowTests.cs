using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class NativeSpanLifetimeViewFlowTests
{
    // `s` views a lease; `own` views a managed array.
    private const string S = "using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); Span<int> own = new int[4]; ";
    private const string B = "using NativePool<byte> pool = new(4); Pooled<byte> lease = pool.Rent(4, (byte)0); Utf8JsonReader r = new(lease.AsSpan()); ";
    private const string End = "lease.Dispose(); ";

    private const string Types = """
        public static Span<int> First(Span<int> a, Span<int> b) => a;
        public static Span<int> Second(Span<int> a, Span<int> b) => b;
        public static Span<int> Locals(Span<int> a, Span<int> b) { Span<int> x = b; Span<int> y = x; return y; }
        public static Span<int> Field(Span<int> a, Span<int> b) { Box h = default; h.View = b; return h.View; }
        public static Span<int> Nested(Span<int> a, Span<int> b) => Second(b, First(b, a));
        public static Span<int> NestedFirst(Span<int> a, Span<int> b) => First(First(a, b), b);
        public static ref int RefOfFirst(Span<int> a, Span<int> b) => ref a[0];
        public static ref int RefOfSecond(Span<int> a, Span<int> b) => ref b[0];
        public static Span<int> Either(bool c, Span<int> a, Span<int> b) => c ? a : b;
        public static Span<int> Switched(int c, Span<int> a, Span<int> b) => c switch { 0 => a[1..], _ => b };
        public static Span<int> Spin(int n, Span<int> a, Span<int> b) => n == 0 ? a : Spin(n - 1, a, b);
        public static Span<int> Swap(int n, Span<int> a, Span<int> b) => n == 0 ? a : Swap(n - 1, b, a);
        public static Span<int> Ping(int n, Span<int> a, Span<int> b) => n == 0 ? a : Pong(n - 1, a, b);
        public static Span<int> Pong(int n, Span<int> a, Span<int> b) => n == 0 ? b : Ping(n - 1, a, b);
        public static void OutOfFirst(Span<int> a, Span<int> b, out Span<int> d) => d = a;
        public static void OutOfSecond(Span<int> a, Span<int> b, out Span<int> d) => d = b;
        public static void RefOfB(ref Span<int> d, Span<int> a, Span<int> b) { if (a.Length > 0) d = b; }
        public static void RefOfA(ref Span<int> d, Span<int> a, scoped Span<int> b) => d = a;
        public static void PutFirst(ref Box h, Span<int> a, Span<int> b) => h.View = a;
        public static void PutSecond(ref Box h, Span<int> a, Span<int> b) => h.View = b;
        public static void PutThroughRef(ref Box h, Span<int> a, Span<int> b) { ref Box r = ref h; r.View = b; }
        public static void PutThroughReturn(ref Box h, Span<int> a, Span<int> b) => Same(ref h).View = b;
        public static ref Box Same(ref Box h) => ref h;
        public static void PutEitherRef(bool c, ref Span<int> x, ref Span<int> y, Span<int> b) { ref Span<int> t = ref (c ? ref x : ref y); t = b; }
        public static Span<int> ByDeconstruction(Span<int> a, Span<int> b) { Box h = default; (h.View, _) = new Pair { View = b }; return h.View; }
        public ref struct Pair { public Span<int> View; public void Deconstruct(out Span<int> view, out int count) { view = View; count = 0; } }
        public static unsafe Span<int> ByPointer(Span<int> a, Span<int> b) { fixed (int* p = b) { return new Span<int>(p, b.Length); } }
        public static Span<int> ByLocalFunction(Span<int> a, Span<int> b) { return Inner(b, a); static Span<int> Inner(Span<int> x, Span<int> y) => x; }
        public static Span<int> Extend(this Span<int> a, Span<int> b) => a;
        public static Span<int> ExtendOther(this Span<int> a, Span<int> b) => b;
        public ref struct Box
        {
            public Span<int> View;
            public void KeepFirst(Span<int> a, Span<int> b) => View = a;
            public void KeepSecond(Span<int> a, Span<int> b) => this.View = b;
            public void Replace(Span<int> a, Span<int> b) => this = new Box { View = b };
            public void Forward(Span<int> a, Span<int> b) => KeepSecond(a, b);
            public readonly Span<int> Mine(Span<int> a) => View;
            public readonly Span<int> Theirs(Span<int> a) => a;
        }
        private interface ISafe { Span<int> Pick(Span<int> a, Span<int> b); }
        private sealed class Safe : ISafe { public Span<int> Pick(Span<int> a, Span<int> b) => a; }
        private interface IMixed { Span<int> Pick(Span<int> a, Span<int> b); }
        private sealed class MixedA : IMixed { public Span<int> Pick(Span<int> a, Span<int> b) => a; }
        private sealed class MixedB : IMixed { public Span<int> Pick(Span<int> a, Span<int> b) => b; }
        public interface IPublic { Span<int> Pick(Span<int> a, Span<int> b); }
        public sealed class Public : IPublic { public Span<int> Pick(Span<int> a, Span<int> b) => a; }
        private class Base { public virtual Span<int> Pick(Span<int> a, Span<int> b) => a; }
        private sealed class Derived : Base { public override Span<int> Pick(Span<int> a, Span<int> b) => b; }
        private static ISafe MakeSafe() => new Safe();
        private static IMixed MakeMixed() => new MixedA();
        public static IPublic MakePublic() => new Public();
        private static Base MakeBase() => new Base();

        public static int Sum(Span<int> v) => v.Length;

        // Each stores a view, then leaves by a throw before the store that would replace it.
        public static void ThrowRef(ref Span<int> d, Span<int> s, bool c) { d = s; if (c) throw new InvalidOperationException(); d = default; }
        public static void ThrowOut(out Span<int> d, Span<int> s, bool c) { d = s; if (c) throw new InvalidOperationException(); d = default; }
        public static void AlwaysThrows(ref Span<int> d, Span<int> s) { d = s; throw new InvalidOperationException(); }
        public static void ThrowThroughAlias(ref Span<int> d, Span<int> s) { ref Span<int> t = ref d; t = s; throw new InvalidOperationException(); }
        public static void ThrowNested(ref Span<int> d, Span<int> s) => AlwaysThrows(ref d, s);
        public ref struct Thrower
        {
            public Span<int> View;
            public void Keep(Span<int> s, bool c) { View = s; if (c) throw new InvalidOperationException(); View = default; }
            public void KeepAlways(Span<int> s) { this = new Thrower { View = s }; throw new InvalidOperationException(); }
        }

        // Getters that reach the elements, or memory, through a field that is no span.
        public struct Raw { public nint Address; }
        public struct Wrapped { public Raw Inner; }
        public ref struct Leased
        {
            private Span<int> _view;
            private Pooled<int> _lease;
            public Leased(Span<int> v, Pooled<int> lease) { _view = v; _lease = lease; }
            public int Head => _lease.AsSpan()[0];
        }
        public ref struct Holding
        {
            private Span<int> _view;
            private Raw _raw;
            private Wrapped _wrapped;
            private NativeArena _arena;
            public Holding(Span<int> v) { _view = v; _raw = default; _wrapped = default; _arena = null!; }
            public int Raw => (int)_raw.Address;
            public int Deep => (int)_wrapped.Inner.Address;
            public bool Arena => _arena is null;
        }
        public ref struct Itemed<T>
        {
            private Span<int> _view;
            private T _item;
            public Itemed(Span<int> v, T item) { _view = v; _item = item; }
            public int Item => _item!.GetHashCode();
        }

        // Getters that ask only for what reads no elements.
        public ref struct Sized
        {
            private Span<int> _view;
            private ReadOnlySpan<int> _other;
            private Utf8JsonReader _reader;
            public Sized(Span<int> v) { _view = v; _other = v; _reader = default; }
            public int Length => _view.Length;
            public bool Empty => _other.IsEmpty;
            public int Both => Length + _other.Length;
            public long Consumed => _reader.BytesConsumed;
        }
        public ref struct Wrapper
        {
            private Sized _inner;
            public Wrapper(Span<int> v) => _inner = new Sized(v);
            public int Length => _inner.Length;
            public int First => _inner.Length == 0 ? 0 : 1;
        }

        public ref struct State
        {
            private Span<int> _view;
            private int _count;
            private nint _address;
            public State(Span<int> v) { _view = v; _count = 1; _address = 0; }
            public int Count => _count;
            public bool Any { get { return Count > 0; } }
            public int Head => _view[0];
            public int Size => _view.Length;
            public int Call => Read();
            public int Address => (int)_address;
            public Span<int> View => _view;
            public ref int Slot => ref _view[0];
            private int Read() => _view[0];
        }
        """;

    // An extension block stands at the top level, outside the sample class.
    private const string Extensions = """
        public static class Extended
        {
            extension(Span<int> s)
            {
                public Span<int> Mid() => s[1..3];
            }
        }
        """;

    public static IEnumerable<object[]> Accepted() => Label(
        S + "Span<int> t = First(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = NestedFirst(own, s); " + End + "t[0] = 1;",
        S + "ref int t = ref RefOfFirst(own, s); " + End + "t = 1;",
        S + "Span<int> t = Spin(3, own, s); " + End + "t[0] = 1;",
        S + "OutOfFirst(own, s, out Span<int> t); " + End + "t[0] = 1;",
        S + "scoped Span<int> t = new int[4]; RefOfA(ref t, own, s); " + End + "t[0] = 1;",
        S + "scoped Box h = default; PutFirst(ref h, own, s); " + End + "h.View[0] = 1;",
        S + "scoped Box h = default; h.KeepFirst(own, s); " + End + "h.View[0] = 1;",
        S + "Box h = new() { View = s }; Span<int> t = h.Theirs(own); " + End + "t[0] = 1;",
        S + "Span<int> t = own.Extend(s); " + End + "t[0] = 1;",
        S + "Span<int> t = MakeSafe().Pick(own, s); " + End + "t[0] = 1;",
        S + "static Span<int> Keep(Span<int> a, Span<int> b) => a; Span<int> t = Keep(own, s); " + End + "t[0] = 1;",
        // Getters that read no elements.
        S + End + "_ = s.Length;",
        S + End + "_ = s.IsEmpty;",
        S + "ReadOnlySpan<int> t = s; " + End + "_ = t.Length + (t.IsEmpty ? 1 : 0);",
        S + "Box h = new() { View = s }; " + End + "_ = h.View.Length;",
        S + "State h = new(s); " + End + "_ = h.Count; _ = h.Any;",
        S + "State h = new(s); " + End + "_ = h.Size;",
        S + "Sized h = new(s); " + End + "_ = h.Length; _ = h.Empty; _ = h.Both; _ = h.Consumed;",
        S + "Wrapper h = new(s); " + End + "_ = h.Length; _ = h.First;",
        B + End + "_ = r.BytesConsumed + r.TokenStartIndex + r.CurrentDepth; _ = r.TokenType; _ = r.IsFinalBlock; _ = r.HasValueSequence; _ = r.ValueIsEscaped; _ = r.CurrentState;");

    public static IEnumerable<object[]> Rejected() => Label(
        S + "Span<int> t = s.Mid(); " + End + "t[0] = 1;",
        S + "Span<int> t = First(s, own); " + End + "t[0] = 1;",
        S + "Span<int> t = Second(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Locals(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Field(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Nested(own, s); " + End + "t[0] = 1;",
        S + "ref int t = ref RefOfSecond(own, s); " + End + "t = 1;",
        S + "Span<int> t = Either(condition, s, own); " + End + "t[0] = 1;",
        S + "Span<int> t = Either(condition, own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Switched(1, s, own); " + End + "t[0] = 1;",
        S + "Span<int> t = Switched(0, own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Swap(1, own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = Ping(1, own, s); " + End + "t[0] = 1;",
        S + "OutOfSecond(own, s, out Span<int> t); " + End + "t[0] = 1;",
        S + "scoped Span<int> t = new int[4]; RefOfB(ref t, own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = s; RefOfA(ref t, own, own); " + End + "t[0] = 1;",
        S + "scoped Box h = default; PutSecond(ref h, own, s); " + End + "h.View[0] = 1;",
        S + "scoped Box h = default; PutThroughRef(ref h, own, s); " + End + "h.View[0] = 1;",
        S + "scoped Box h = default; PutThroughReturn(ref h, own, s); " + End + "h.View[0] = 1;",
        S + "scoped Span<int> x = new int[4]; scoped Span<int> y = new int[4]; PutEitherRef(condition, ref x, ref y, s); " + End + "x[0] = 1;",
        S + "scoped Box h = default; h.KeepSecond(own, s); " + End + "h.View[0] = 1;",
        S + "scoped Box h = default; h.Replace(own, s); " + End + "h.View[0] = 1;",
        S + "scoped Box h = default; h.Forward(own, s); " + End + "h.View[0] = 1;",
        S + "Box h = new() { View = s }; Span<int> t = h.Mine(own); " + End + "t[0] = 1;",
        S + "Span<int> t = ByDeconstruction(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = ByPointer(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = ByLocalFunction(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = own.ExtendOther(s); " + End + "t[0] = 1;",
        S + "Span<int> t = MakeMixed().Pick(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = MakePublic().Pick(own, s); " + End + "t[0] = 1;",
        S + "Span<int> t = MakeBase().Pick(own, s); " + End + "t[0] = 1;",
        S + "static Span<int> Keep(Span<int> a, Span<int> b) => b; Span<int> t = Keep(own, s); " + End + "t[0] = 1;",
        S + End + "_ = s[0];",
        S + End + "_ = s.Slice(1).Length;",
        S + End + "_ = First(s, own).Length;",
        S + End + "_ = s.ToArray().Length;",
        S + End + "_ = Sum(s);",
        S + "State h = new(s); " + End + "_ = h.Head;",
        S + "State h = new(s); " + End + "_ = h.Call;",
        S + "State h = new(s); " + End + "_ = h.Address;",
        S + "State h = new(s); " + End + "_ = h.View.Length;",
        S + "State h = new(s); " + End + "_ = h.Slot;",
        S + "Leased h = new(s, lease); " + End + "_ = h.Head;",
        S + "Holding h = new(s); " + End + "_ = h.Raw;",
        S + "Holding h = new(s); " + End + "_ = h.Deep;",
        S + "Holding h = new(s); " + End + "_ = h.Arena;",
        S + "Itemed<int> h = new(s, 1); " + End + "_ = h.Item;",
        S + "scoped Span<int> d = new int[4]; try { ThrowRef(ref d, s, condition); } catch (InvalidOperationException) { } " + End + "d[0] = 1;",
        S + "scoped Span<int> d = new int[4]; try { ThrowOut(out d, s, condition); } catch (InvalidOperationException) { } " + End + "d[0] = 1;",
        S + "scoped Span<int> d = new int[4]; try { AlwaysThrows(ref d, s); } catch (InvalidOperationException) { } " + End + "d[0] = 1;",
        S + "scoped Span<int> d = new int[4]; try { ThrowThroughAlias(ref d, s); } catch (InvalidOperationException) { } " + End + "d[0] = 1;",
        S + "scoped Span<int> d = new int[4]; try { ThrowNested(ref d, s); } catch (InvalidOperationException) { } " + End + "d[0] = 1;",
        S + "scoped Thrower h = default; try { h.Keep(s, condition); } catch (InvalidOperationException) { } " + End + "h.View[0] = 1;",
        S + "scoped Thrower h = default; try { h.KeepAlways(s); } catch (InvalidOperationException) { } " + End + "h.View[0] = 1;",
        B + End + "_ = r.ValueSpan.Length;",
        B + End + "_ = r.Read();");

    private const string Library = """
        using System;
        public ref struct One { public Span<int> View { get; set; } public One(Span<int> v) { View = v; } }
        public ref struct Two
        {
            public Span<int> View { get; set; }
            public Span<int> Other { get; set; }
            public int Count { get; set; }
            public Two(Span<int> v) { View = v; Other = v; Count = 1; }
            public int Sum() => View[0] + Other[0];
        }
        public ref struct Hidden
        {
            private Span<int> _other;
            public Span<int> View { get; set; }
            public Hidden(Span<int> v) { View = v; _other = v; }
            public int Sum() => _other[0];
        }
        public ref struct Mixed
        {
            private Span<int> _other;
            public Span<int> View { get => _other; set; }
            public Mixed(Span<int> v) { _other = v; View = v; }
        }
        public ref struct Manual
        {
            private Span<int> _view;
            public Span<int> View { get => _view; set => _view = value; }
            public int Count => _view.Length;
            public Manual(Span<int> v) { _view = v; }
        }
        public ref struct Generic<T> { public Span<T> View { get; set; } public Generic(Span<T> v) { View = v; } }
        public static class Outer { public ref struct Nested { public Span<int> View { get; set; } public Nested(Span<int> v) { View = v; } } }
        """;

    public static IEnumerable<object[]> LibraryAccepted() => Label(
        S + "One h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "One h = new(s); h.View = own; " + End + "One copy = h; copy.View[0] = 1;",
        S + "Two h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "Two h = new(s); h.View = own; h.Other = own; " + End + "_ = h.Sum();",
        S + "Two h = new(s); " + End + "_ = h.Count;",
        S + "Generic<int> h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "Outer.Nested h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "Hidden h = new(s); h.View = own; " + End + "h.View[0] = 1;");

    public static IEnumerable<object[]> LibraryRejected() => Label(
        S + "One h = new(s); " + End + "h.View[0] = 1;",
        S + "scoped One h = new(own); h.View = s; " + End + "h.View[0] = 1;",
        S + "One h = new(s); if (condition) { h.View = own; } " + End + "h.View[0] = 1;",
        S + "Two h = new(s); h.View = own; " + End + "h.Other[0] = 1;",
        S + "Two h = new(s); h.View = own; " + End + "_ = h.Sum();",
        S + "Hidden h = new(s); h.View = own; " + End + "_ = h.Sum();",
        S + "Mixed h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "Manual h = new(s); h.View = own; " + End + "h.View[0] = 1;",
        S + "Manual h = new(s); " + End + "_ = h.Count;");

    [Theory]
    [MemberData(nameof(Accepted))]
    public async Task ViewsAHelperDoesNotPassOnAndReadsOfNoElementsAreAccepted(string body) =>
        Assert.DoesNotContain("NAM1051", await IdsAsync(body, null).ConfigureAwait(true), StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task ViewsAHelperPassesOnAndReadsOfElementsAreRejected(string body) =>
        Assert.Contains("NAM1051", await IdsAsync(body, null).ConfigureAwait(true), StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(LibraryAccepted))]
    public async Task AutoPropertiesOfAnotherAssemblysRefStructReplaceTheirOwnView(string body) =>
        Assert.DoesNotContain("NAM1051", await IdsAsync(body, AnalyzerContractTests.Library(Library)).ConfigureAwait(true), StringComparer.Ordinal);

    [Theory]
    [MemberData(nameof(LibraryRejected))]
    public async Task ViewsKeptByAnotherAssemblysRefStructAreRejected(string body) =>
        Assert.Contains("NAM1051", await IdsAsync(body, AnalyzerContractTests.Library(Library)).ConfigureAwait(true), StringComparer.Ordinal);

    private static IEnumerable<object[]> Label(params string[] bodies) => bodies.Select(body => (object[])[body]);

    private static async Task<string[]> IdsAsync(string body, MetadataReference? library)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using System.Text.Json;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool condition)
                {
                    {{body}}
                }

                {{Types}}
            }

            {{Extensions}}
            """,
            treatWarningsAsErrors: true,
            library: library,
            languageVersion: LanguageVersion.Preview).ConfigureAwait(false);
        // Treating warnings as errors brings the compiler's diagnostics too: the sample must compile.
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Id.StartsWith("AD", StringComparison.Ordinal)
            || (diagnostic.Id.StartsWith("CS", StringComparison.Ordinal) && diagnostic.DefaultSeverity == DiagnosticSeverity.Error));
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
