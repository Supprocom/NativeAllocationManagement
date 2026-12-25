using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[ParallelTests]
public sealed class NativeSpanLifetimeOwnerCallTests
{
    private const string C = "Ctx c = new(); ";
    private const string V = "Span<int> s = c.GetArena().Scratch<int>(4, 1).AsSpan(); ";
    private const string Use = " s[0] = 99;";

    public static IEnumerable<object[]> Rejected() => Label(
        C + V + "c.ResetAll();" + Use,
        C + "Span<int> s = c.Field.Scratch<int>(4, 1).AsSpan(); c.ResetField();" + Use,
        C + "Span<int> s = c.ArenaProp.Scratch<int>(4, 1).AsSpan(); c.ResetAll();" + Use,
        C + "Span<int> s = c.LazyArena.Scratch<int>(4, 1).AsSpan(); c.ResetLazy();" + Use,
        C + V + "c.Deeper();" + Use,
        C + "Span<int> s = c.PartArena.Scratch<int>(4, 1).AsSpan(); c.ResetPart();" + Use,
        C + "Span<int> s = c.Field.Scratch<int>(4, 1).AsSpan(); U.ResetAll(c.Field);" + Use,
        C + V + "U.Flip(c);" + Use,
        C + V + "var d = c; d.ResetAll();" + Use,
        C + V + "c.Dispose();" + Use,
        C + "Span<int> s = c.GetArena().ScratchScoped<int>(4, 1).AsSpan(); c.Recycle();" + Use,
        C + V + "c.Maybe(condition);" + Use,
        C + "IFrames i = c; Span<int> s = i.Frames.Scratch<int>(4, 1).AsSpan(); i.Clear();" + Use,
        "Span<int> s = Shared.Frames.Scratch<int>(4, 1).AsSpan(); Shared.Clear();" + Use,
        C + V + "c.Again(3);" + Use,
        C + V + "void Restart() => c.ResetAll(); Restart();" + Use,
        C + "ArenaLease<int> lease = c.GetArena().Scratch<int>(4, 1); scoped Span<int> s = default; using (c) { s = lease.AsSpan(); }" + Use);

    public static IEnumerable<object[]> Accepted() => Label(
        "Ctx front = new(); Ctx back = new(); Span<int> s = back.GetArena().Scratch<int>(4, 1).AsSpan(); front.ResetAll();" + Use,
        C + "Span<int> s = c.Back.Scratch<int>(4, 1).AsSpan(); c.ResetFront();" + Use,
        C + V + "c.Recycle();" + Use,
        C + V + "c.ResetOther();" + Use,
        C + V + "c.Idle();" + Use,
        C + V + "c.ResetAll(); s = c.GetArena().Scratch<int>(4, 2).AsSpan();" + Use,
        C + V + "Action later = c.Later();" + Use,
        C + V + "c.Own();" + Use,
        C + "c.Prepare(); " + V + Use,
        C + "for (int i = 0; i < 3; i++) { c.ResetAll(); " + V + "s[0] = i; }",
        C + V + "GC.KeepAlive(c);" + Use);

    // The view and the reset are both inside the class.
    public static IEnumerable<object[]> InsideRejected() => Label(
        """
        public sealed class Frame
        {
            private readonly NativeArena _arena = new();
            public void ResetFrame() => _arena.Reset();
            public void Run()
            {
                Span<int> s = _arena.Scratch<int>(4, 1).AsSpan();
                ResetFrame();
                s[0] = 99;
            }
        }
        """);

    public static IEnumerable<object[]> InsideAccepted() => Label(
        """
        public sealed class Frames
        {
            private readonly NativeArena _front = new();
            private readonly NativeArena _back = new();
            public void ResetFront() => _front.Reset();
            public void Run()
            {
                Span<int> s = _back.Scratch<int>(4, 1).AsSpan();
                ResetFront();
                s[0] = 99;
            }
        }
        """);

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task ViewsOfAnArenaResetInsideACalledMethodAreRejected(string body)
    {
        string[] ids = await NativeIdsAsync(body, string.Empty);
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Accepted))]
    public async Task CallsThatLeaveTheViewedArenaCurrentAreAccepted(string body)
    {
        string[] ids = await NativeIdsAsync(body, string.Empty);
        Assert.DoesNotContain("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InsideRejected))]
    public async Task ViewsOfAnArenaResetByACallOnThisAreRejected(string type)
    {
        string[] ids = await NativeIdsAsync(string.Empty, type);
        Assert.Contains("NAM1051", ids, StringComparer.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InsideAccepted))]
    public async Task CallsOnThisThatResetAnotherArenaAreAccepted(string type)
    {
        string[] ids = await NativeIdsAsync(string.Empty, type);
        Assert.DoesNotContain("NAM1051", ids, StringComparer.Ordinal);
    }

    // A wrapper cannot hand out an arena lease, so there is no owner to follow through one.
    [Fact]
    public async Task AMethodThatHandsOutAnArenaLeaseIsRejected()
    {
        string[] ids = await NativeIdsAsync(
            string.Empty,
            "public sealed class Source { private readonly NativeArena _arena = new(); public ArenaLease<int> Take(int length) => _arena.Scratch<int>(length, 0); }");
        Assert.Contains("NAM1013", ids, StringComparer.Ordinal);
    }

    private static IEnumerable<object[]> Label(params string[] bodies) => bodies.Select(body => (object[])[body]);

    private const string Members = """
        public interface IFrames { NativeArena Frames { get; } void Clear(); }
        public sealed class Part
        {
            private readonly NativeArena _arena = new();
            public NativeArena Arena => _arena;
            public void ResetAll() => _arena.Reset();
        }
        public sealed class Ctx : IFrames, IDisposable
        {
            public readonly NativeArena Field = new();
            private readonly NativeArena _arena = new();
            private readonly NativeArena _other = new();
            private readonly NativeArena _front = new();
            private readonly NativeArena _back = new();
            private readonly Part _part = new();
            private NativeArena? _lazy;
            public NativeArena GetArena() => _arena;
            public NativeArena ArenaProp => _arena;
            public NativeArena LazyArena => _lazy ??= new();
            public NativeArena Frames => _arena;
            public NativeArena Back => _back;
            public NativeArena PartArena => _part.Arena;
            public void ResetAll() => _arena.Reset();
            public void ResetField() => Field.Reset();
            public void ResetLazy() => _lazy?.Reset();
            public void ResetPart() => _part.ResetAll();
            public void ResetFront() => _front.Reset();
            public void ResetOther() => _other.Reset();
            public void Deep() => ResetAll();
            public void Deeper() { this.Deep(); }
            public void Clear() => _arena.Reset();
            public void Prepare() { _arena.Reset(); }
            public void Recycle() => _arena.RecycleScoped();
            public void Maybe(bool reset) { if (reset) { _arena.Reset(); } }
            public void Again(int times) { if (times > 0) { Again(times - 1); return; } _arena.Reset(); }
            public void Idle() { }
            public void Own() { using NativeArena temporary = new(); temporary.Reset(); }
            public Action Later() => () => _arena.Reset();
            public void Dispose() => _arena.Dispose();
        }
        public static class U
        {
            public static void ResetAll(NativeArena arena) => arena.Reset();
            public static void Flip(Ctx context) => context.ResetAll();
        }
        public static class Shared
        {
            public static readonly NativeArena Frames = new();
            public static void Clear() => Frames.Reset();
        }
        """;

    private static async Task<string[]> NativeIdsAsync(string body, string types)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            #nullable enable
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run(bool condition)
                {
                    {{body}}
                }

                {{Members}}
                {{types}}
            }
            """,
            treatWarningsAsErrors: true).ConfigureAwait(false);
        // Treating warnings as errors brings the compiler's diagnostics too: the sample must compile.
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Id.StartsWith("AD", StringComparison.Ordinal)
            || (diagnostic.Id.StartsWith("CS", StringComparison.Ordinal) && diagnostic.DefaultSeverity == DiagnosticSeverity.Error));
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
