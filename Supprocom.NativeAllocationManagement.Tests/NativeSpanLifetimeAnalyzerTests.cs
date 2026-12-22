using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeSpanLifetimeAnalyzerTests
{
    [Theory]
    [InlineData("using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); lease.Dispose(); s[0] = 1;")]
    [InlineData("using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); Pooled<int> moved = Pooled<int>.Move(ref lease); s[0] = 1; moved.Dispose();")]
    [InlineData("using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); Span<int> t = s.Slice(1); lease.Dispose(); t[0] = 1;")]
    [InlineData("using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); ReadOnlySpan<int> s = lease.AsSpan(); lease.Dispose(); _ = s[0];")]
    [InlineData("using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); if (condition) { lease.Dispose(); } s[0] = 1; if (!condition) { lease.Dispose(); }")]
    [InlineData("using NativeArena arena = new(); ArenaLease<int> a = arena.Scratch<int>(4, 0); Span<int> s = a.AsSpan(); arena.Reset(); s[0] = 1;")]
    [InlineData("using NativeArena arena = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); arena.Reset(); s[0] = 1;")]
    [InlineData("NativeArena arena = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); arena.Dispose(); s.Clear();")]
    [InlineData("using NativeArena arena = new(); Span<int> s = arena.ScratchScoped<int>(4, 0).AsSpan(); arena.RecycleScoped(); s[0] = 1;")]
    [InlineData("Span<int> s = default; using (NativeRegion region = new(64, NativeMemoryReturn.Free)) { Local<int> local = region.Lease<int>(4, 0); s = local.AsSpan(); } s[0] = 1;")]
    public async Task SpanUseAfterItsLeaseEndsIsRejected(string body)
    {
        string[] ids = await NativeIdsAsync(body);
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("using NativePool<int> pool = new(4); using Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); s[0] = 1; s.Clear();")]
    [InlineData("using NativePool<int> pool = new(4); for (int i = 0; i < 3; i++) { using Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); s[0] = i; }")]
    [InlineData("using NativePool<int> pool = new(4); Span<int> s; Pooled<int> first = pool.Rent(4, 0); s = first.AsSpan(); s[0] = 1; first.Dispose(); Pooled<int> second = pool.Rent(4, 0); s = second.AsSpan(); s[0] = 2; second.Dispose();")]
    [InlineData("using NativeArena arena = new(); ArenaLease<int> a = arena.Scratch<int>(4, 0); Span<int> s = a.AsSpan(); s[0] = 1; arena.Reset();")]
    [InlineData("using NativeArena arena = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); arena.RecycleScoped(); s[0] = 1; arena.Reset();")]
    [InlineData("using NativeArena arena = new(); for (int i = 0; i < 3; i++) { Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); s[0] = i; arena.Reset(); }")]
    [InlineData("using (NativeRegion region = new(64, NativeMemoryReturn.Free)) { Local<int> local = region.Lease<int>(4, 0); Span<int> s = local.AsSpan(); s[0] = 1; }")]
    public async Task SpanUseWhileItsLeaseIsCurrentIsAccepted(string body)
    {
        string[] ids = await NativeIdsAsync(body);
        Assert.DoesNotContain("NAM1051", ids, StringComparer.Ordinal);
    }

    private const string P = "using NativePool<int> pool = new(4); Pooled<int> lease = pool.Rent(4, 0); ";
    private const string Two = "using NativePool<int> pool = new(4); Pooled<int> a = pool.Rent(4, 0); Pooled<int> b = pool.Rent(4, 0); ";
    private const string S = "Span<int> s = lease.AsSpan(); ";
    private const string Arena = "using NativeArena arena = new(); ";

    // setup, view, end, use: rejected = setup + view + end + use; accepted = setup + view + use + end.
    public static IEnumerable<object[]> ViewCases() => LabelRows(
    [
        [P, "Span<int> t = lease.AsSpan().Slice(0, 4);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = s[..4];", "lease.Dispose();", "t[0] = 1;"],
        [P, "Span<int> t = lease.AsSpan()[1..];", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = s.Slice(0, 3).Slice(0, 2);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "ref int r = ref s[0];", "lease.Dispose();", "r = 1;"],
        [P, S + "ref readonly int r = ref s[0];", "lease.Dispose();", "_ = r;"],
        [P, S + "ref int r = ref s[^1];", "lease.Dispose();", "r = 1;"],
        [P, S + "foreach (ref int x in s) { x = 1; ", "lease.Dispose();", " }"],
        [P, S + "ref int r = ref MemoryMarshal.GetReference(s);", "lease.Dispose();", "r = 1;"],
        [P, S + "ref int r = ref s[0]; ref int q = ref Unsafe.Add(ref r, 1);", "lease.Dispose();", "q = 1;"],
        ["using NativePool<Point> pool = new(4); Pooled<Point> lease = pool.Rent(4, default); ", "Span<Point> s = lease.AsSpan(); ref int r = ref s[0].X;", "lease.Dispose();", "r = 1;"],
        [P, S + "Span<byte> t = MemoryMarshal.AsBytes(s);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<uint> t = MemoryMarshal.Cast<int, uint>(s);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = MemoryMarshal.CreateSpan(ref s[0], 4);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "ReadOnlySpan<int> t = MemoryMarshal.CreateReadOnlySpan(in s[0], 4);", "lease.Dispose();", "_ = t[0];"],
        [P, S + "ref int r = ref Unsafe.AsRef(in s[0]);", "lease.Dispose();", "r = 1;"],
        [P, S + "Span<int> t = new Span<int>(ref s[0]);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Holder h = new Holder(s);", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "Primary h = new Primary(s);", "lease.Dispose();", "h.Get()[0] = 1;"],
        [P, S + "Holder h = new Holder { View = s };", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "Holder h = default; h.View = s;", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "Holder h = default; h.Prop = s;", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "Holder h = default; h.Put(s);", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "RefHolder h = new RefHolder(ref s[0]);", "lease.Dispose();", "h.R = 1;"],
        [P, S + "Holder h = new Holder(s); Holder h2 = h;", "lease.Dispose();", "h2.View[0] = 1;"],
        [P, S + "Holder h = MakeHolder(s);", "lease.Dispose();", "h.View[0] = 1;"],
        [P, S + "var e = s.GetEnumerator();", "lease.Dispose();", "e.MoveNext();"],
        [P, S + "Span<int> t = Same(s);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = s.Extended();", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = Pass(s);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "OutSpan(s, out Span<int> t);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Span<int> t = default; RefSpan(s, ref t);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "Getter g = static v => v; Span<int> t = g(s);", "lease.Dispose();", "t[0] = 1;"],
        [P, S + "ref int r = ref RefAt(s);", "lease.Dispose();", "r = 1;"],
        [P, S + "Span<int> t = s.TrimEnd(0);", "lease.Dispose();", "t[0] = 1;"],
        ["using NativePool<char> pool = new(4); Pooled<char> lease = pool.Rent(4, 'a'); ", "ReadOnlySpan<char> text = lease.AsSpan(); var parts = text.Split(',');", "lease.Dispose();", "parts.MoveNext();"],
        [P, "Span<int> t = UnscopedRef(ref lease);", "lease.Dispose();", "t[0] = 1;"],
        [P, "Span<int> t = UnscopedIn(in lease);", "lease.Dispose();", "t[0] = 1;"],
        [P, "Span<int> s = condition ? lease.AsSpan() : default;", "lease.Dispose();", "s[0] = 1;"],
        [P, "Span<int> s = condition switch { true => lease.AsSpan(), false => default };", "lease.Dispose();", "s[0] = 1;"],
        [Two, "Span<int> s; if (condition) { s = a.AsSpan(); } else { s = b.AsSpan(); }", "b.Dispose();", "s[0] = 1;"],
        [Two, "Span<int> s = condition ? a.AsSpan() : b.AsSpan();", "b.Dispose();", "s[0] = 1;"],
        [P, "Holder h = new Holder(lease.AsSpan());", "lease.Dispose();", "h.View[0] = 1;"],
        [P, "Holder h = new Holder(lease.AsSpan().Slice(1));", "lease.Dispose();", "h.View[0] = 1;"],
    ]);

    // One slice and one holder for each owner kind and each way its storage ends.
    public static IEnumerable<object[]> OwnerCases()
    {
        const string prepared = "using NativePreparedPool<int> pool = new(new NativePoolPreparation(3, 1, 1), budget: null); PreparedPooled<int> lease = pool.Rent(4, 0); ";
        List<object[]> rows = [];
        foreach ((string setup, string end) in new[]
        {
            (prepared, "lease.Dispose();"),
            (Arena + "ArenaLease<int> lease = arena.Scratch<int>(4, 0); ", "arena.Reset();"),
            (Arena + "ArenaLease<int> lease = arena.Scratch<int>(4, 0); ", "arena.Dispose();"),
            (Arena + "ArenaLease<int> lease = arena.ScratchScoped<int>(4, 0); ", "arena.RecycleScoped();"),
        })
        {
            rows.Add([setup, "Span<int> t = lease.AsSpan().Slice(1);", end, "t[0] = 1;"]);
            rows.Add([setup, "Holder h = new Holder(lease.AsSpan());", end, "h.View[0] = 1;"]);
        }

        return LabelRows(rows);
    }

    public static IEnumerable<object[]> EndCases() => Label(
        "Span<int> s = default; Holder h = default; using (NativeRegion region = new(64, NativeMemoryReturn.Free)) { Local<int> local = region.Lease<int>(4, 0); s = local.AsSpan().Slice(1); } s[0] = 1;",
        "Span<int> s = default; Holder h = default; using (NativeRegion region = new(64, NativeMemoryReturn.Free)) { Local<int> local = region.Lease<int>(4, 0); h = new Holder(local.AsSpan()); } h.View[0] = 1;",
        "NativeArena arena = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); arena?.Reset(); s[0] = 1;",
        "using NativeArena arena = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); ((IDisposable)arena).Dispose(); s[0] = 1;",
        "using NativeArena arena = new(); ArenaLease<int> a = Make(arena); Span<int> s = a.AsSpan(); arena.Reset(); s[0] = 1;",
        "using NativeArena arena = new(); using NativeArena other = new(); Span<int> s = arena.Scratch<int>(4, 0).AsSpan(); (condition ? arena : other).Reset(); s[0] = 1;",
        P + S + "try { lease.Dispose(); Touch(); } catch (InvalidOperationException) { s.Clear(); }",
        P + S + "try { lease.Dispose(); Touch(); } finally { s.Clear(); }",
        P + S + "try { Touch(); } finally { if (condition) { lease.Dispose(); } s[0] = 1; }",
        P + S + "try { Touch(); } finally { if (condition) { lease.Dispose(); } } s[0] = 1;");

    public static IEnumerable<object[]> AcceptedCases() => Label(
        P + S + "int[] copy = s.ToArray(); lease.Dispose(); copy[0] = 1;",
        P + S + "string t = s.ToString(); lease.Dispose(); _ = t.Length;",
        P + S + "ReadOnlySpan<char> t = s.ToString(); lease.Dispose(); _ = t[0];",
        P + S + "int v = s[0]; lease.Dispose(); _ = v;",
        P + S + "int n = s.Length; lease.Dispose(); _ = n;",
        P + S + "Span<int> t = ScopedValue(s); lease.Dispose(); t[0] = 1;",
        P + S + "Span<int> t = ScopedRef(ref s[0]); lease.Dispose(); t[0] = 1;",
        P + S + "Span<int> t = s; lease.Dispose(); Pooled<int> second = pool.Rent(4, 0); t = second.AsSpan(); t[0] = 1; second.Dispose();",
        P + S + "ref int r = ref s[0]; lease.Dispose(); Pooled<int> second = pool.Rent(4, 0); Span<int> u = second.AsSpan(); r = ref u[0]; r = 1; second.Dispose();",
        P + S + "Holder h = new Holder(s); lease.Dispose(); Pooled<int> second = pool.Rent(4, 0); h = new Holder(second.AsSpan()); h.View[0] = 1; second.Dispose();",
        P + S + "Holder h = new Holder(s); lease.Dispose(); Pooled<int> second = pool.Rent(4, 0); h.View = second.AsSpan(); h.View[0] = 1; second.Dispose();",
        P + S + "TwoViews t = default; t.A = s; t.B = s; lease.Dispose(); Pooled<int> second = pool.Rent(4, 0); t.A = second.AsSpan(); t.A[0] = 1; second.Dispose();",
        P + S + "Holder h = new Holder(s); lease.Dispose(); h.Count = 2; _ = h.Count;",
        P + S + "Span<int> own = stackalloc int[s.Length]; s.CopyTo(own); lease.Dispose(); own[0] = 1;",
        P + S + "Span<int> c = [.. s]; lease.Dispose(); c[0] = 1;",
        P + S + "try { if (condition) { lease.Dispose(); return; } } finally { Touch(); } s[0] = 1; lease.Dispose();",
        P + S + "try { lease.Dispose(); } catch (InvalidOperationException) { s.Clear(); throw; }",
        "using NativePool<int> pool = new(4); for (int i = 0; i < 3; i++) { Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); Span<int> t = s.Slice(1); Holder h = new Holder(t); t[0] = i; h.View[0] = i; lease.Dispose(); }",
        P + S + "foreach (ref int x in s) { x = 1; } lease.Dispose();",
        Two + "Span<int> s = a.AsSpan(); Holder h = new Holder(a.AsSpan().Slice(1)); b.Dispose(); s[0] = 1; h.View[0] = 1; a.Dispose();",
        P + S + "int n = Sum(s); lease.Dispose(); _ = n;",
        P + S + "Writer w = default; w.Write(s); lease.Dispose(); w.Write(default); _ = w.Count;");

    private const string Arenas = "using NativeArena x = new(); using NativeArena y = new(); ";
    private const string Bytes = "using NativePool<byte> pool = new(4); Pooled<byte> lease = pool.Rent(4, (byte)0); ";
    private const string Chars = "using NativePool<char> pool = new(4); Pooled<char> lease = pool.Rent(4, 'a'); ";

    // Round 2: joins of entries, finally to catch, several owners, captured receivers and arguments, auto-properties, patterns.
    public static IEnumerable<object[]> Round2Rejected() => Label(
        P + "Pooled<int> o = pool.Rent(4, 0); Holder h = new Holder(lease.AsSpan()); if (condition) { h.View = o.AsSpan(); } lease.Dispose(); h.View[0] = 1; o.Dispose();",
        P + "Pooled<int> o = pool.Rent(4, 0); Holder h = default; h.View = o.AsSpan(); h.Put(lease.AsSpan()); lease.Dispose(); h.View[0] = 1; o.Dispose();",
        P + S + "try { try { Touch(); } finally { lease.Dispose(); } } catch (InvalidOperationException) { s[0] = 1; }",
        Arenas + "ArenaLease<int> a = condition ? x.Scratch<int>(4, 0) : y.Scratch<int>(4, 0); Span<int> s = a.AsSpan(); y.Reset(); s[0] = 1;",
        Arenas + "ArenaLease<int> a = condition ? x.Scratch<int>(4, 0) : y.Scratch<int>(4, 0); Span<int> s = a.AsSpan(); x.Reset(); s[0] = 1;",
        Arenas + "ArenaLease<int> a; if (condition) { a = x.Scratch<int>(4, 0); } else { a = y.Scratch<int>(4, 0); } Span<int> s = a.AsSpan(); y.Reset(); s[0] = 1;",
        Arenas + "ArenaLease<int> a; if (condition) { a = x.Scratch<int>(4, 0); } else { a = y.Scratch<int>(4, 0); } Span<int> s = a.AsSpan(); x.Reset(); s[0] = 1;",
        P + "Holder h = default; h.Put(condition ? lease.AsSpan() : default); lease.Dispose(); h.View[0] = 1;",
        P + "Span<int> t = default; RefFirst(ref t, condition ? lease.AsSpan() : default); lease.Dispose(); t[0] = 1;",
        P + "Span<int> t = default; OutFirst(out t, condition ? lease.AsSpan() : default); lease.Dispose(); t[0] = 1;",
        P + "OutSpan(condition ? lease.AsSpan() : default, out Span<int> t); lease.Dispose(); t[0] = 1;",
        P + "Span<int> t = default; RefSpan(condition ? lease.AsSpan() : default, ref t); lease.Dispose(); t[0] = 1;",
        P + "Holder h = default; h.View = condition ? lease.AsSpan() : default; lease.Dispose(); h.View[0] = 1;",
        P + "HolderP h = default; h.View = lease.AsSpan(); lease.Dispose(); h.View[0] = 1;",
        P + S + "if (s is [_, .. var rest]) { lease.Dispose(); rest[0] = 1; }",
        P + S + "if (s is var t) { lease.Dispose(); t[0] = 1; }",
        P + S + "Holder h = new Holder(s); if (h is { View: var v }) { lease.Dispose(); v[0] = 1; }",
        P + S + "switch (s) { case [_, .. var rest]: lease.Dispose(); rest[0] = 1; break; }",
        P + S + "Span<int> outer = default; _ = s switch { [_, .. var rest] => (outer = rest).Length, _ => 0 }; lease.Dispose(); outer[0] = 1;",
        P + S + "DHolder h = new DHolder(s); var (a, b) = h; lease.Dispose(); a[0] = 1;",
        P + S + "DHolder h = new DHolder(s); Span<int> a = default; Span<int> b = default; (a, b) = h; lease.Dispose(); b[0] = 1;");

    public static IEnumerable<object[]> Round2Accepted() => Label(
        P + "Holder h = new Holder(lease.AsSpan()); lease.Dispose(); Pooled<int> fresh = pool.Rent(4, 0); h.View = condition ? fresh.AsSpan() : default; h.View[0] = 1; fresh.Dispose();",
        P + S + "lease.Dispose(); Pooled<int> fresh = pool.Rent(4, 0); OutSpan(condition ? fresh.AsSpan() : default, out s); s[0] = 1; fresh.Dispose();",
        P + "HolderP h = new HolderP(); h.View = lease.AsSpan(); lease.Dispose(); Pooled<int> fresh = pool.Rent(4, 0); h.View = fresh.AsSpan(); h.View[0] = 1; fresh.Dispose();",
        P + "HolderP h = default; h.View = lease.AsSpan(); h.Count = 3; lease.Dispose(); _ = h.Count;",
        P + S + "int v = s[0] + (condition ? Finish(Pooled<int>.Move(ref lease)) : 0); _ = v;",
        P + S + "if (s is [_, .. var rest]) { rest[0] = 1; lease.Dispose(); }",
        P + S + "if (s is [var first, ..]) { lease.Dispose(); _ = first; }",
        P + S + "DHolder h = new DHolder(s); var (a, b) = h; a[0] = 1; b[0] = 1; lease.Dispose();");

    // Further forms: run to see what the rule says; each is correct or wrong code on its own.
    public static IEnumerable<object[]> ExtraRejected() => Label(
        Bytes + "Utf8JsonReader r = new Utf8JsonReader(lease.AsSpan()); ReadOnlySpan<byte> v = r.ValueSpan; lease.Dispose(); _ = v.Length;",
        P + S + "Holder h0 = default; Holder h = h0 with { View = s }; lease.Dispose(); h.View[0] = 1;",
        P + "scoped Span<int> t = lease.AsSpan(); lease.Dispose(); t[0] = 1;",
        P + "using DisposableHolder h = new DisposableHolder(lease.AsSpan()); lease.Dispose();");

    public static IEnumerable<object[]> ExtraAccepted() => Label(
        P + S + "lease.Dispose(); string n = nameof(s); _ = n;",
        Chars + "ReadOnlySpan<char> text = lease.AsSpan(); string str = $\"{text}\"; lease.Dispose(); _ = str.Length;",
        Chars + "ReadOnlySpan<char> text = lease.AsSpan(); DefaultInterpolatedStringHandler h = new(0, 1); h.AppendFormatted(text); string str = h.ToStringAndClear(); lease.Dispose(); _ = str.Length;",
        Bytes + "Utf8JsonReader r = new Utf8JsonReader(lease.AsSpan()); string t = r.GetString(); lease.Dispose(); _ = t;",
        P + S + "int i = s.IndexOf(1); lease.Dispose(); _ = i;");

    [Theory]
    [MemberData(nameof(ViewCases))]
    [MemberData(nameof(OwnerCases))]
    public async Task DerivedViewUsedAfterItsStorageEndedIsRejected(string label, string setup, string view, string end, string use)
    {
        Assert.NotEmpty(label);
        string[] ids = await NativeIdsAsync(setup + view + " " + end + " " + use);
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(ViewCases))]
    [MemberData(nameof(OwnerCases))]
    public async Task DerivedViewUsedBeforeItsStorageEndsIsAccepted(string label, string setup, string view, string end, string use)
    {
        Assert.NotEmpty(label);
        string[] ids = await NativeIdsAsync(setup + view + " " + use + " " + end);
        Assert.DoesNotContain("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EndCases))]
    [MemberData(nameof(Round2Rejected))]
    [MemberData(nameof(ExtraRejected))]
    public async Task EndsAndControlFlowFormsAreRejected(string label, string body)
    {
        Assert.NotEmpty(label);
        string[] ids = await NativeIdsAsync(body);
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AcceptedCases))]
    [MemberData(nameof(Round2Accepted))]
    [MemberData(nameof(ExtraAccepted))]
    public async Task ValuesCopiesRefreshedViewsAndScopedHelpersAreAccepted(string label, string body)
    {
        Assert.NotEmpty(label);
        string[] ids = await NativeIdsAsync(body);
        Assert.DoesNotContain("NAM1051", ids, StringComparer.Ordinal);
    }

    // The view reaches the last variable only after one loop iteration per link: a pass budget would give up first.
    [Fact]
    public async Task LargeMethodWithLongDependenceChainIsNotAbandoned()
    {
        const int Count = 200;
        StringBuilder body = new(P + S + "Span<int> v1 = s; ");
        for (int i = 2; i <= Count; i++)
        {
            body.Append(CultureInfo.InvariantCulture, $"Span<int> v{i} = default; ");
        }

        body.Append("while (condition) { ");
        for (int i = Count; i >= 2; i--)
        {
            body.Append(CultureInfo.InvariantCulture, $"v{i} = v{i - 1}; ");
        }

        body.Append(CultureInfo.InvariantCulture, $"}} lease.Dispose(); v{Count}[0] = 1;");
        string[] ids = await NativeIdsAsync(body.ToString());
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    private static IEnumerable<object[]> LabelRows(IEnumerable<object[]> rows) =>
        rows.Select(row => (object[])[((string)row[2] + " " + (string)row[1]).Replace(S, string.Empty, StringComparison.Ordinal), .. row]);

    private static IEnumerable<object[]> Label(params string[] bodies) =>
        bodies.Select(body => (object[])[body.Replace(P, string.Empty, StringComparison.Ordinal).Replace(S, string.Empty, StringComparison.Ordinal), body]);

    private const string Members = """
        public struct Point { public int X; public int Y; }
        public ref struct Holder
        {
            public Span<int> View;
            public int Count;
            public Holder(Span<int> view) { View = view; Count = 1; }
            public void Put(Span<int> v) { View = v; }
            public Span<int> Prop { get => View; set => View = value; }
        }
        public ref struct Primary(Span<int> view) { public Span<int> Get() => view; }
        public ref struct RefHolder { public ref int R; public RefHolder(ref int r) { R = ref r; } }
        public ref struct TwoViews { public Span<int> A; public Span<int> B; }
        public ref struct Writer { public int Count; public void Write(scoped Span<int> src) { Count += src.Length; } }
        public delegate Span<int> Getter(Span<int> v);
        public static Holder MakeHolder(Span<int> v) => new Holder(v);
        public static Span<int> Same(Span<int> v) => v;
        public static Span<int> Extended(this Span<int> v) => v;
        public static T Pass<T>(T v) where T : allows ref struct => v;
        public static void OutSpan(Span<int> src, out Span<int> dst) => dst = src;
        public static void RefSpan(Span<int> src, ref Span<int> dst) => dst = src;
        public static ref int RefAt(Span<int> v) => ref v[0];
        public static Span<int> UnscopedRef([UnscopedRef] ref Pooled<int> l) => l.AsSpan();
        public static Span<int> UnscopedIn([UnscopedRef] in Pooled<int> l) => l.AsSpan();
        public static Span<int> ScopedValue(scoped Span<int> v) => new int[4];
        public static Span<int> ScopedRef(scoped ref int x) => new int[4];
        public static int Sum(Span<int> v) => v.Length;
        public static ArenaLease<int> Make(NativeArena arena) => arena.Scratch<int>(4, 0);
        public ref struct HolderP { public Span<int> View { get; set; } public int Count { get; set; } }
        public ref struct DHolder
        {
            private Span<int> _a;
            private Span<int> _b;
            public DHolder(Span<int> s) { _a = s; _b = s; }
            public void Deconstruct(out Span<int> a, out Span<int> b) { a = _a; b = _b; }
        }
        public ref struct DisposableHolder { public Span<int> View; public DisposableHolder(Span<int> v) { View = v; } public void Dispose() { View.Clear(); } }
        public static void RefFirst(ref Span<int> dst, Span<int> src) => dst = src;
        public static void OutFirst(out Span<int> dst, Span<int> src) => dst = src;
        public static int Finish(Pooled<int> l) => 0;
        public static void Touch() { }
        """;

    private static async Task<string[]> NativeIdsAsync(string body)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using System.Diagnostics.CodeAnalysis;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            using System.Text.Json;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool condition)
                {
                    {{body}}
                }

                {{Members}}
            }
            """).ConfigureAwait(false);
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Id.StartsWith("CS", StringComparison.Ordinal) && diagnostic.Severity == DiagnosticSeverity.Error);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
