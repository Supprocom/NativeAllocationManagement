#pragma warning disable CA1051, CA5394, HLQ005, HLQ012, HLQ013
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;

namespace Supprocom.NativeAllocationManagement.Tests;

[StructLayout(LayoutKind.Sequential)]
internal struct MapTestQuote
{
    public long OrderId;
    public long BidTicks;
    public long AskTicks;
    public int Quantity;
}

[StructLayout(LayoutKind.Sequential)]
internal struct CompositeKey24 : IEquatable<CompositeKey24>
{
    public long PartA;
    public long PartB;
    public long PartC;

    public readonly bool Equals(CompositeKey24 other) =>
        PartA == other.PartA && PartB == other.PartB && PartC == other.PartC;

    public override readonly bool Equals(object? obj) => obj is CompositeKey24 other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(PartA, PartB, PartC);
}

[Collection(EndedThreadGroup.Name)]
public sealed class NativeMapTests
{
    [Fact]
    public void StandaloneAndBudgetedMapSupportsInPlaceRefsAndReleasesAllNativeBytes()
    {
        DrainPendingFinalizers();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        NativeMemoryBudget budget = new(16 * 1024 * 1024);

        using (NativeMap<long, MapTestQuote> quotes = new(budget, capacity: 16))
        {
            Assert.Equal(0, quotes.Count);
            Assert.True(quotes.Capacity >= 16);
            Assert.False(quotes.IsDisposed);
            Assert.Null(quotes.Utf8Keys);
            Assert.True(budget.CaptureStatistics().CommittedBytes > 0);

            for (long i = 1; i <= 200; i++)
            {
                quotes[i] = new MapTestQuote
                {
                    OrderId = i,
                    BidTicks = i * 100,
                    AskTicks = i * 100 + 5,
                    Quantity = (int)i,
                };
            }

            Assert.Equal(200, quotes.Count);
            ref MapTestQuote q = ref quotes.GetValueRef(42, out bool found);
            Assert.True(found);
            Assert.False(Unsafe.IsNullRef(ref q));
            q.BidTicks += 7;
            q.Quantity = 999;

            Assert.True(quotes.TryGetValue(42, out MapTestQuote updated));
            Assert.Equal(4207, updated.BidTicks);
            Assert.Equal(999, updated.Quantity);

            ref MapTestQuote missing = ref quotes.GetValueRef(-1, out bool missingFound);
            Assert.False(missingFound);
            Assert.True(Unsafe.IsNullRef(ref missing));

            ref MapTestQuote added = ref quotes.GetValueRefOrAddDefault(500, out bool existed);
            Assert.False(existed);
            added = new MapTestQuote { OrderId = 500, BidTicks = 50_000, AskTicks = 50_001, Quantity = 5 };
            ref MapTestQuote same = ref quotes.GetValueRefOrAddDefault(500, out bool existedSecond);
            Assert.True(existedSecond);
            Assert.Equal(50_000, same.BidTicks);

            Assert.False(quotes.TryAdd(500, default));
            Assert.True(quotes.TryAdd(501, new MapTestQuote { OrderId = 501, Quantity = 1 }));
            Assert.Throws<ArgumentException>(() => quotes.Add(501, default));
            Assert.Throws<KeyNotFoundException>(() => _ = quotes[999_999]);

            Assert.True(quotes.Remove(501, out MapTestQuote removed));
            Assert.Equal(501, removed.OrderId);
            Assert.False(quotes.ContainsKey(501));
            Assert.False(quotes.Remove(501));

            quotes.Clear();
            Assert.Equal(0, quotes.Count);
            Assert.False(quotes.ContainsKey(42));
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void BudgetExhaustionThrowsWithoutLeakingNativeBytes()
    {
        DrainPendingFinalizers();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        NativeMemoryBudget tinyBudget = new(256);

        Assert.Throws<NativeMemoryBudgetExceededException>(() =>
        {
            using NativeMap<long, long> map = new(tinyBudget, capacity: 64);
        });

        Assert.Equal(0, tinyBudget.CaptureStatistics().CommittedBytes);
        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void ArenaAndPoolBackedMapsFollowAllocatorLifecycle()
    {
        DrainPendingFinalizers();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;

        using (NativeArena arena = new(preAllocateBytes: 64 * 1024, NativeMemoryReturn.Free))
        {
            using NativeMap<int, long> scratch = new(arena, capacity: 8);
            for (int i = 0; i < 300; i++)
            {
                scratch[i] = i * 3L;
            }

            Assert.Equal(300, scratch.Count);
            Assert.Equal(297L, scratch[99]);

            arena.Reset();
            Assert.Throws<NativeAllocationReturnedException>(() => _ = scratch.Count);
            Assert.Throws<NativeAllocationReturnedException>(() => _ = scratch.TryGetValue(1, out _));
        }

        NativePool<byte> pool = new(preLease: 0, returnMemoryOnDispose: NativeMemoryReturn.Free);
        using (NativeMap<int, long> emptyBeforePoolDispose = new(pool))
        {
            using (NativeMap<int, long> pooled = new(pool, capacity: 8))
            {
                for (int i = 0; i < 500; i++)
                {
                    pooled.Add(i, i * 10L);
                }

                Assert.Equal(500, pooled.Count);
                Assert.Equal(4990L, pooled[499]);
                Assert.Throws<InvalidOperationException>(pool.Dispose);
            }

            pool.Dispose();
            Assert.Throws<NativeAllocationDisposedException>(() => emptyBeforePoolDispose[1] = 10);
        }

        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void Utf8TableBackedMapSupportsZeroStringByteSpanOperationsAndEpochValidation()
    {
        using NativeUtf8Table symbols = new();
        using NativeMap<NativeUtf8Id, int> counts = new(symbols);
        Assert.Same(symbols, counts.Utf8Keys);

        Assert.Equal(1, counts.Increment("BTCUSDT"u8));
        Assert.Equal(2, counts.Increment("BTCUSDT"u8));
        Assert.Equal(12, counts.Increment("BTCUSDT"u8, 10));
        Assert.Equal(5, counts.Increment("ETHUSDT"u8, 5));

        counts.Set("SOLUSDT"u8, 42);
        Assert.True(counts.ContainsKey("BTCUSDT"u8));
        Assert.False(counts.ContainsKey("XRPUSDT"u8));
        Assert.True(counts.TryGetValue("SOLUSDT"u8, out int sol));
        Assert.Equal(42, sol);
        Assert.False(counts.TryGetValue("XRPUSDT"u8, out _));

        ref int btcRef = ref counts.GetValueRef("BTCUSDT"u8, out bool btcFound);
        Assert.True(btcFound);
        btcRef += 8;
        Assert.True(counts.TryGetValue("BTCUSDT"u8, out int btcAfter));
        Assert.Equal(20, btcAfter);

        ref int adaRef = ref counts.GetValueRefOrAddDefault("ADAUSDT"u8, out bool adaExisted);
        Assert.False(adaExisted);
        adaRef = 77;
        Assert.True(counts.TryGetValue("ADAUSDT"u8, out int adaVal));
        Assert.Equal(77, adaVal);

        Assert.True(counts.Remove("ETHUSDT"u8));
        Assert.False(counts.ContainsKey("ETHUSDT"u8));
        Assert.False(counts.Remove("ETHUSDT"u8));

        using NativeMap<NativeUtf8Id, long> volume = new(symbols);
        Assert.Equal(1L, volume.Increment("BTCUSDT"u8));
        Assert.Equal(101L, volume.Increment("BTCUSDT"u8, 100L));

        // Detached NativeMap<NativeUtf8Id, int> without a NativeUtf8Table rejects UTF-8 span helpers.
        using NativeMap<NativeUtf8Id, int> detached = new();
        Assert.Throws<InvalidOperationException>(() => detached.Increment("BTCUSDT"u8));

        // Resetting the symbol table invalidates stale NativeUtf8Ids on the map.
        Assert.True(symbols.TryGetId("BTCUSDT"u8, out NativeUtf8Id staleId));
        symbols.Reset();
        Assert.ThrowsAny<NativeAllocationStateException>(() => _ = counts.TryGetValue(staleId, out _));
    }

    [Fact]
    public void KeySpecializationsHandleAllPrimitiveSizesGuidCompositeFloatDoubleAndDecimal()
    {
        using NativeMap<byte, int> byteMap = new();
        byteMap[0] = 10;
        byteMap[255] = 20;
        Assert.Equal(20, byteMap[255]);

        using NativeMap<ushort, int> shortMap = new();
        shortMap[0] = 1;
        shortMap[65535] = 2;
        Assert.Equal(2, shortMap[65535]);

        using NativeMap<Guid, int> guidMap = new();
        Guid g1 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        Guid g2 = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        guidMap[g1] = 101;
        guidMap[g2] = 202;
        Assert.Equal(101, guidMap[g1]);
        Assert.Equal(202, guidMap[g2]);

        using NativeMap<CompositeKey24, int> wideMap = new();
        CompositeKey24 k1 = new() { PartA = 1, PartB = 2, PartC = 3 };
        CompositeKey24 k2 = new() { PartA = 1, PartB = 2, PartC = 4 };
        wideMap[k1] = 11;
        wideMap[k2] = 22;
        Assert.Equal(11, wideMap[k1]);
        Assert.Equal(22, wideMap[k2]);

        using NativeMap<double, int> doubleMap = new();
        double posZero = 0.0;
        double negZero = BitConverter.Int64BitsToDouble(unchecked((long)0x8000_0000_0000_0000UL));
        doubleMap[posZero] = 7;
        doubleMap[negZero] = 9;
        Assert.Equal(1, doubleMap.Count);
        Assert.Equal(9, doubleMap[posZero]);
        doubleMap[double.NaN] = 123;
        Assert.Equal(123, doubleMap[double.NaN]);

        using NativeMap<float, int> floatMap = new();
        float fPosZero = 0.0f;
        float fNegZero = BitConverter.Int32BitsToSingle(unchecked((int)0x8000_0000u));
        floatMap[fPosZero] = 3;
        floatMap[fNegZero] = 4;
        Assert.Equal(1, floatMap.Count);
        Assert.Equal(4, floatMap[fPosZero]);

        using NativeMap<decimal, int> decimalMap = new();
        decimalMap[1.0m] = 55;
        decimalMap[1.000m] = 66;
        Assert.Equal(1, decimalMap.Count);
        Assert.Equal(66, decimalMap[1m]);
    }

    [Fact]
    public void RandomizedInsertOverwriteAndBackwardShiftDeleteMatchesDictionaryOracle()
    {
        for (int seed = 1; seed <= 5; seed++)
        {
            Random rng = new(seed * 1337);
            Dictionary<int, long> oracle = [];
            using NativeMap<int, long> map = new(capacity: 4);

            for (int step = 0; step < 15_000; step++)
            {
                int key = rng.Next(0, 600);
                int op = rng.Next(100);
                if (op < 45)
                {
                    long val = ((long)step << 16) ^ key;
                    oracle[key] = val;
                    map[key] = val;
                }
                else if (op < 80)
                {
                    bool expectedRemoved = oracle.Remove(key, out long expectedVal);
                    bool actualRemoved = map.Remove(key, out long actualVal);
                    Assert.Equal(expectedRemoved, actualRemoved);
                    if (expectedRemoved)
                    {
                        Assert.Equal(expectedVal, actualVal);
                    }
                }
                else if (op < 99)
                {
                    bool expectedFound = oracle.TryGetValue(key, out long expectedVal);
                    bool actualFound = map.TryGetValue(key, out long actualVal);
                    Assert.Equal(expectedFound, actualFound);
                    if (expectedFound)
                    {
                        Assert.Equal(expectedVal, actualVal);
                    }
                }
                else
                {
                    oracle.Clear();
                    map.Clear();
                }
            }

            Assert.Equal(oracle.Count, map.Count);
            int enumerated = 0;
            foreach (KeyValuePair<int, long> kv in map)
            {
                Assert.True(oracle.TryGetValue(kv.Key, out long expected));
                Assert.Equal(expected, kv.Value);
                enumerated++;
            }

            Assert.Equal(oracle.Count, enumerated);
        }
    }

    [Fact]
    public void AccessValueBorrowGuardAndEnumeratorVersionChecksBlockConcurrentMutation()
    {
        using NativeMap<int, long> map = new();
        map[10] = 100;
        map[20] = 200;

        map.AccessValue(10, map, static (ref long value, NativeMap<int, long> target) =>
        {
            value += 50;
            Assert.Throws<NativeAllocationInUseException>(() => target[30] = 300);
            Assert.Throws<NativeAllocationInUseException>(() => target.Add(30, 300));
            Assert.Throws<NativeAllocationInUseException>(() => target.Remove(20));
            Assert.Throws<NativeAllocationInUseException>(() => target.Clear());
            Assert.Throws<NativeAllocationInUseException>(target.Dispose);
        });

        Assert.Equal(150, map[10]);
        map[30] = 300;
        Assert.Equal(3, map.Count);

        Assert.Throws<InvalidOperationException>(() =>
        {
            NativeMapEnumerator<int, long> e = map.GetEnumerator();
            Assert.True(e.MoveNext());
            map[40] = 400;
            _ = e.MoveNext();
        });
    }

    [Theory]
    [InlineData(
        """
        NativeMap<long, int> m = new();
        m[1] = 10;
        """,
        "NAM1003")]
    [InlineData(
        """
        using NativeUtf8Table t = new();
        NativeMap<NativeUtf8Id, int> m = new(t);
        _ = m.Increment("BTC"u8);
        """,
        "NAM1003")]
    [InlineData(
        """
        NativeMap<long, int> m = new();
        m[1] = 10;
        m.Dispose();
        _ = m[1];
        """,
        "NAM1009")]
    [InlineData(
        """
        using NativeUtf8Table t = new();
        NativeMap<NativeUtf8Id, int> m = new(t);
        m.Dispose();
        _ = m.Increment("BTC"u8);
        """,
        "NAM1009")]
    [InlineData(
        """
        using NativeMap<long, int> m = new();
        m[1] = 10;
        ref int r = ref m.GetValueRef(1, out _);
        m[2] = 20;
        r = 30;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeMap<long, int> m = new();
        m[1] = 10;
        ref int r = ref m.GetValueRef(1, out _);
        m.Add(2, 20);
        _ = r;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeMap<long, int> m = new();
        m[1] = 10;
        m[2] = 20;
        ref int r = ref m.GetValueRef(1, out _);
        m.Remove(2);
        _ = r;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeMap<long, int> m = new();
        m[1] = 10;
        ref int r = ref m.GetValueRef(1, out _);
        m.Clear();
        _ = r;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeMap<long, int> m = new();
        ref int r1 = ref m.GetValueRefOrAddDefault(1, out _);
        ref int r2 = ref m.GetValueRefOrAddDefault(2, out _);
        r2 = 20;
        r1 = 10;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeUtf8Table t = new();
        using NativeMap<NativeUtf8Id, int> m = new(t);
        m.Set("BTC"u8, 1);
        ref int r = ref m.GetValueRef("BTC"u8, out _);
        m.Increment("ETH"u8);
        _ = r;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeArena arena = new(4096);
        NativeMap<long, int> m = new(arena);
        m[1] = 10;
        ref int r = ref m.GetValueRef(1, out _);
        arena.Reset();
        _ = r;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeUtf8Table t1 = new();
        using NativeUtf8Table t2 = new();
        using NativeMap<NativeUtf8Id, int> m = new(t2);
        NativeUtf8Id id1 = t1.Add("BTC"u8);
        m[id1] = 1;
        """,
        "NAM1057")]
    [InlineData(
        """
        using NativeUtf8Table t1 = new();
        using NativeUtf8Table t2 = new();
        using NativeMap<NativeUtf8Id, int> m = new(t2);
        NativeUtf8Id id1 = t1.Add("BTC"u8);
        _ = m.TryGetValue(id1, out _);
        """,
        "NAM1057")]
    public async Task AnalyzerRejectsNativeMapMisuse(string body, string expectedId)
    {
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(body).ConfigureAwait(true);
        Assert.Contains(diags, d => string.Equals(d.Id, expectedId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnalyzerAllowsCleanNativeMapUsageAcrossBackingsAndHelpers()
    {
        const string Body =
            """
            using NativeMap<long, int> quotes = new(capacity: 32);
            quotes[1] = 10;
            ref int q = ref quotes.GetValueRef(1, out bool found);
            if (found)
            {
                q += 5;
            }
            quotes[2] = q + 1;

            ref int second = ref quotes.GetValueRefOrAddDefault(3, out _);
            second = 99;

            using NativeUtf8Table symbols = new();
            using NativeMap<NativeUtf8Id, int> counts = new(symbols);
            RecordSymbol(counts, "BTCUSDT"u8);

            using NativeArena arena = new(8192);
            NativeMap<int, int> scratch = new(arena, 16);
            scratch[7] = 42;
            _ = scratch[7];
            arena.Reset();
            """;
        const string Helper =
            """
            private static void RecordSymbol(NativeMap<NativeUtf8Id, int> map, ReadOnlySpan<byte> utf8)
            {
                map.Increment(utf8);
            }
            """;
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(Body, Helper).ConfigureAwait(true);
        Assert.Empty(diags.Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    private static void DrainPendingFinalizers()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string body, string helper = "")
    {
        string source =
            $$"""
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Host
            {
                public static void Run()
                {
                    {{body}}
                }
                {{helper}}
            }
            """;

        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        CSharpCompilation compilation = CSharpCompilation.Create(
            "NativeMapAnalyzerTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            [.. AnalyzerContractTests.GetTrustedPlatformReferences(), MetadataReference.CreateFromFile(typeof(NativeMap<,>).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false, nullableContextOptions: NullableContextOptions.Enable));

        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeBuilderWriteAnalyzer(),
                new NativeLeaseStateAnalyzer(),
                new NativeSpanLifetimeAnalyzer(),
                new NativeObjectUsageAnalyzer()));
        return await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(false);
    }
}
