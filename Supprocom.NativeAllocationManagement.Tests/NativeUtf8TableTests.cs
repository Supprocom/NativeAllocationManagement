#pragma warning disable CA1051, CA5394, HLQ005, HLQ012, HLQ013
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;
using Supprocom.NativeAllocationManagement.Generators;

namespace Supprocom.NativeAllocationManagement.Tests;

[NativeObject]
internal sealed partial class Utf8TaggedQuote
{
    public long Timestamp;
    public NativeUtf8Id Symbol;
    public NativeUtf8Id Venue;
    public double Price;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Utf8TransferRow
{
    public long RowId;
    public NativeUtf8Id Symbol;
    public NativeUtf8Id Tag;
}

[Collection(EndedThreadGroup.Name)]
public sealed class NativeUtf8TableTests
{
    [Fact]
    public void NativeUtf8IdIsCompactEightByteUnmanagedHandle()
    {
        Assert.Equal(8, Unsafe.SizeOf<NativeUtf8Id>());
        Assert.True(NativeUtf8Id.Null.IsNull);
        Assert.Equal(default, NativeUtf8Id.Null);
        Assert.Equal("NativeUtf8Id(Null)", NativeUtf8Id.Null.ToString());
    }

    [Fact]
    public void InternsAllLengthTiersAndStoresIdsInPooledAndNativeObject()
    {
        using Pooled<Utf8TransferRow> table = NativePool<Utf8TransferRow>.Shared.RentUninitialized(2);
        DrainPendingFinalizers();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;

        using (NativeUtf8Table names = new())
        {
            Assert.Equal(0, names.Count);
            Assert.Equal(0, names.TotalUtf8Bytes);
            Assert.False(names.IsDisposed);

            string[] samples =
            [
                "",
                "A",
                "OK",
                "USD",
                "AAPL",
                "NVDAX",
                "BINANC",
                "BTCUSDT",
                "ETH-PERP",
                "COINBASE-SPOT",
                "ORDER-GROUP-0012",
                "LONGER-IDENTIFIER-WITH-UTF8-λ-🚀-日本語-END",
                new string('X', 4096) + "-TAIL-4096",
                new string('Z', 1_200_000) + "-OVERSIZED",
            ];

            NativeUtf8Id[] ids = new NativeUtf8Id[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(samples[i]);
                ids[i] = names.Add(utf8);
                Assert.False(ids[i].IsNull);
                Assert.Equal(ids[i], names.Add(utf8));
                Assert.Equal(ids[i], names.Add(samples[i].AsSpan()));
                Assert.True(names.Contains(utf8));
                Assert.True(names.TryGetId(utf8, out NativeUtf8Id byBytes));
                Assert.Equal(ids[i], byBytes);
                Assert.True(names.TryGetId(samples[i].AsSpan(), out NativeUtf8Id byChars));
                Assert.Equal(ids[i], byChars);
                Assert.True(names.Equals(ids[i], utf8));
                Assert.False(names.Equals(ids[i], "DIFFERENT-BYTES"u8));
                Assert.True(names[ids[i]].SequenceEqual(utf8));
                Assert.Equal(samples[i], names.ToString(ids[i]));
            }

            Assert.Equal(samples.Length, names.Count);
            Assert.False(names.Contains("NEVER-ADDED"u8));
            Assert.False(names.TryGetId("NEVER-ADDED"u8, out NativeUtf8Id missing));
            Assert.True(missing.IsNull);

            // Store NativeUtf8Id inside Pooled<Row> and [NativeObject].
            Span<Utf8TransferRow> rows = table.AsSpan();
            rows[0] = new Utf8TransferRow { RowId = 1, Symbol = ids[7], Tag = ids[11] };
            rows[1] = new Utf8TransferRow { RowId = 2, Symbol = ids[4], Tag = ids[0] };
            Assert.True(names.Equals(rows[0].Symbol, "BTCUSDT"u8));
            Assert.Equal(samples[11], names.ToString(rows[0].Tag));
            Assert.True(names[rows[1].Tag].IsEmpty);

            using NativeArena arena = new(preAllocateBytes: 4096, NativeMemoryReturn.Free);
            NativeRef<Utf8TaggedQuote> qRef = arena.New<Utf8TaggedQuote>();
            Utf8TaggedQuoteView q = arena.Get(qRef);
            q.Timestamp = 1_733_670_000L;
            q.Symbol = ids[7];
            q.Venue = ids[9];
            q.Price = 101_250.5;
            Assert.True(names.Equals(q.Symbol, "BTCUSDT"u8));
            Assert.True(names.Equals(q.Venue, "COINBASE-SPOT"u8));
        }

        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void ResetInvalidatesPriorIdsAndReusesRetainedPagesWithoutReallocating()
    {
        using NativeUtf8Table names = new(initialCapacity: 256);
        NativeUtf8Id btc1 = names.Add("BTCUSDT"u8);
        NativeUtf8Id eth1 = names.Add("ETHUSDT"u8);
        for (int i = 0; i < 200; i++)
        {
            _ = names.Add(Encoding.UTF8.GetBytes($"SYMBOL-{i:D4}"));
        }

        long retainedAfterFirstBatch = names.RetainedBytes;
        Assert.True(retainedAfterFirstBatch > 0);

        names.Reset();
        Assert.Equal(0, names.Count);
        Assert.Equal(0, names.TotalUtf8Bytes);
        Assert.Equal(retainedAfterFirstBatch, names.RetainedBytes);

        Assert.Throws<NativeAllocationStateException>(() => _ = names[btc1]);
        Assert.Throws<NativeAllocationStateException>(() => names.Equals(eth1, "ETHUSDT"u8));
        Assert.Throws<NativeAllocationStateException>(() => names.ToString(btc1));

        NativeUtf8Id btc2 = names.Add("BTCUSDT"u8);
        Assert.NotEqual(btc1, btc2);
        Assert.True(names.Equals(btc2, "BTCUSDT"u8));
        for (int i = 0; i < 200; i++)
        {
            _ = names.Add(Encoding.UTF8.GetBytes($"SYMBOL-{i:D4}"));
        }

        Assert.Equal(retainedAfterFirstBatch, names.RetainedBytes);
    }

    [Fact]
    public void RejectsNullCrossTableDisposedAndWrongThreadAccessAndHonorsBudget()
    {
        using (NativeUtf8Table a = new())
        using (NativeUtf8Table b = new())
        {
            NativeUtf8Id aId = a.Add("BTCUSDT"u8);
            _ = b.Add("BTCUSDT"u8);

            Assert.Throws<NativeAllocationUninitializedException>(() => _ = a[NativeUtf8Id.Null]);
            Assert.Throws<NativeAllocationUninitializedException>(() => a.ToString(NativeUtf8Id.Null));
            Assert.Throws<NativeAllocationStateException>(() => _ = b[aId]);
            Assert.Throws<NativeAllocationStateException>(() => b.Equals(aId, "BTCUSDT"u8));
            Assert.Throws<NativeAllocationStateException>(() => b.ToString(aId));

            NativeAllocationStateException? threadEx = null;
            Thread other = new(() =>
            {
                try
                {
                    a.Dispose();
                }
                catch (NativeAllocationStateException ex)
                {
                    threadEx = ex;
                }
            });
            other.Start();
            other.Join();
            Assert.NotNull(threadEx);
        }

        NativeUtf8Table disposed = new();
        NativeUtf8Id oldId = disposed.Add("AAPL"u8);
        disposed.Dispose();
        Assert.True(disposed.IsDisposed);
        disposed.Dispose(); // Idempotent second dispose.
        Assert.Throws<NativeAllocationDisposedException>(() => _ = disposed[oldId]);
        Assert.Throws<NativeAllocationDisposedException>(() => disposed.Add("MSFT"u8));
        Assert.Throws<NativeAllocationDisposedException>(() => disposed.Reset());

        NativeMemoryBudget budget = new(64 * 1024);
        using (NativeUtf8Table budgeted = new(budget, initialCapacity: 32))
        {
            _ = budgeted.Add("BTCUSDT"u8);
            Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
            Assert.Throws<NativeMemoryBudgetExceededException>(() => budgeted.Add(new byte[128 * 1024]));
            // Earlier entries remain intact after mid-growth budget refusal.
            Assert.True(budgeted.Contains("BTCUSDT"u8));
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void RefusedPagesDoNotGrowTheNextPageRequest()
    {
        NativeMemoryBudget budget = new(64 * 1024);
        using NativeUtf8Table table = new(budget);
        _ = table.Add(new byte[16_000]); // Most of the first 16 KiB page.

        byte[] tooLarge = new byte[128 * 1024];
        for (int i = 0; i < 8; i++)
        {
            Assert.Throws<NativeMemoryBudgetExceededException>(() => table.Add(tooLarge));
        }

        // Needs a second page; the 32 KiB one that was due still fits the budget.
        byte[] next = new byte[1_000];
        next[0] = 1;
        _ = table.Add(next);
        Assert.Equal(2, table.Count);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(202)]
    [InlineData(303)]
    public void RandomizedInternLookupAndResetMatchManagedDictionaryOracle(int seed)
    {
        Random rng = new(seed);
        Dictionary<string, NativeUtf8Id> oracle = new(StringComparer.Ordinal);
        List<NativeUtf8Id> staleFromPriorEpochs = [];

        using NativeUtf8Table table = new();
        for (int step = 0; step < 15_000; step++)
        {
            int op = rng.Next(100);
            if (op < 55)
            {
                int len = rng.Next(0, 48);
                string s = CreateRandomString(rng, len);
                NativeUtf8Id id = (step & 1) == 0
                    ? table.Add(Encoding.UTF8.GetBytes(s))
                    : table.Add(s.AsSpan());
                if (oracle.TryGetValue(s, out NativeUtf8Id existing))
                {
                    Assert.Equal(existing, id);
                }
                else
                {
                    oracle[s] = id;
                }

                Assert.Equal(oracle.Count, table.Count);
            }
            else if (op < 80 && oracle.Count > 0)
            {
                foreach (KeyValuePair<string, NativeUtf8Id> kv in oracle)
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(kv.Key);
                    Assert.True(table.TryGetId(utf8, out NativeUtf8Id found));
                    Assert.Equal(kv.Value, found);
                    Assert.True(table.Equals(kv.Value, utf8));
                    Assert.Equal(kv.Key, table.ToString(kv.Value));
                    break;
                }
            }
            else if (op < 95)
            {
                string probe = "MISSING-" + rng.Next(1_000_000, 9_999_999);
                Assert.False(table.Contains(Encoding.UTF8.GetBytes(probe)));
            }
            else
            {
                foreach (NativeUtf8Id old in oracle.Values.Take(4))
                {
                    staleFromPriorEpochs.Add(old);
                }

                table.Reset();
                oracle.Clear();
                Assert.Equal(0, table.Count);

                foreach (NativeUtf8Id stale in staleFromPriorEpochs.TakeLast(4))
                {
                    Assert.Throws<NativeAllocationStateException>(() => _ = table[stale]);
                }
            }
        }
    }

    [Theory]
    [InlineData(
        """
        NativeUtf8Table t = new();
        _ = t.Add("BTC"u8);
        """,
        "NAM1003")]
    [InlineData(
        """
        NativeUtf8Table t = new();
        NativeUtf8Id id = t.Add("BTC"u8);
        t.Dispose();
        _ = t.ToString(id);
        """,
        "NAM1009")]
    [InlineData(
        """
        using NativeUtf8Table t = new();
        NativeUtf8Id id = t.Add("BTC"u8);
        ReadOnlySpan<byte> span = t[id];
        t.Reset();
        _ = span.Length;
        """,
        "NAM1051")]
    [InlineData(
        """
        ReadOnlySpan<byte> span;
        using (NativeUtf8Table t = new())
        {
            NativeUtf8Id id = t.Add("BTC"u8);
            span = t[id];
        }
        _ = span.Length;
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeUtf8Table t = new();
        NativeUtf8Id id = t.Add("BTC"u8);
        object boxed = id;
        _ = boxed;
        """,
        "NAM1056")]
    [InlineData(
        """
        using NativeUtf8Table t1 = new();
        using NativeUtf8Table t2 = new();
        NativeUtf8Id id = t1.Add("BTC"u8);
        _ = t2[id];
        """,
        "NAM1057")]
    [InlineData(
        """
        using NativeUtf8Table t1 = new();
        using NativeUtf8Table t2 = new();
        NativeUtf8Id id = t1.Add("BTC"u8);
        _ = t2.ToString(id);
        """,
        "NAM1057")]
    public async Task AnalyzerRejectsUtf8TableAndIdMisuse(string body, string expectedId)
    {
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(body).ConfigureAwait(true);
        Assert.Contains(diags, d => string.Equals(d.Id, expectedId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnalyzerAllowsCleanUtf8TableUsageAndHelperBorrows()
    {
        const string Body =
            """
            using NativeUtf8Table t = new();
            NativeUtf8Id id = AddHelper(t, "BTCUSDT"u8);
            ReadOnlySpan<byte> bytes = t[id];
            _ = bytes.Length;
            t.Reset();
            NativeUtf8Id id2 = t.Add("ETHUSDT"u8);
            _ = t.Equals(id2, "ETHUSDT"u8);
            """;
        const string Helper =
            """
            private static NativeUtf8Id AddHelper(NativeUtf8Table table, ReadOnlySpan<byte> utf8) => table.Add(utf8);
            """;
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(Body, Helper).ConfigureAwait(true);
        Assert.Empty(diags.Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    private static string CreateRandomString(Random rng, int charCount)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_λ";
        return string.Create(charCount, rng, static (dst, r) =>
        {
            for (int i = 0; i < dst.Length; i++)
            {
                dst[i] = Alphabet[r.Next(Alphabet.Length)];
            }
        });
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
            "NativeUtf8AnalyzerTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            [.. AnalyzerContractTests.GetTrustedPlatformReferences(), MetadataReference.CreateFromFile(typeof(NativeUtf8Table).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false, nullableContextOptions: NullableContextOptions.Enable));

        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeSpanLifetimeAnalyzer(),
                new NativeObjectUsageAnalyzer()));
        return await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(false);
    }
}
