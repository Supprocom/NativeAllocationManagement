using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeTransferCreateTests
{
    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "One-shot expected arrays stay local to the assertions.")]
    public void CreateCopiesOrFillsAndDisposesExactlyOnce()
    {
        NativeMemoryTestHooks.Reset();
        NativeTransfer<int> copied = NativeTransfer<int>.Create([3, 1, 4]);
        NativeTransfer<int> filled = NativeTransfer<int>.Create(5, 9);
        Assert.Equal(new[] { 3, 1, 4 }, copied.Read(static view => view.AsSpan().ToArray()));
        Assert.Equal(3, copied.Length);
        Assert.Equal(new[] { 9, 9, 9, 9, 9 }, filled.Read(static view => view.AsSpan().ToArray()));
        Assert.NotEqual(copied.Id, filled.Id);
        copied.Dispose();
        filled.Dispose();
        Assert.ThrowsAny<InvalidOperationException>(copied.Dispose);
        Assert.ThrowsAny<InvalidOperationException>(() => filled.Read(static view => view[0]));
        // Disposal parks both blocks for the next transfers or frees them; a
        // parked block stays outstanding and records no free.
        KeptStorage.AssertBalanced<int>(NativeMemoryTestHooks.Snapshot());
    }

    [Fact]
    public void EmptyAndNegativeLengths()
    {
        NativeTransfer<int> empty = NativeTransfer<int>.Create([]);
        Assert.Equal(0, empty.Length);
        empty.Dispose();
        Assert.Throws<ArgumentOutOfRangeException>(static () => NativeTransfer<int>.Create(-1, 0));

        NativeMemoryBudget budget = new(64);
        Assert.Throws<ArgumentNullException>(static () => NativeTransfer<int>.Create(null!, [1, 2]));
        Assert.Throws<ArgumentNullException>(static () => NativeTransfer<int>.Create(null!, 4, 0));
        Assert.Throws<ArgumentNullException>(static () => NativeTransfer<int>.CreateUninitialized(null!, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeTransfer<int>.Create(budget, -1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeTransfer<int>.CreateUninitialized(budget, -1));

        NativeTransfer<int> budgetedEmptySpan = NativeTransfer<int>.Create(budget, []);
        NativeTransfer<int> budgetedEmptyFill = NativeTransfer<int>.Create(budget, 0, 1);
        NativeTransfer<int> budgetedEmptyUninit = NativeTransfer<int>.CreateUninitialized(budget, 0);
        Assert.Equal(0, budgetedEmptySpan.Length);
        Assert.Equal(0, budgetedEmptyFill.Length);
        Assert.Equal(0, budgetedEmptyUninit.Length);
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        budgetedEmptySpan.Dispose();
        budgetedEmptyFill.Dispose();
        budgetedEmptyUninit.Dispose();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "One-shot expected arrays stay local to the assertions.")]
    public void BudgetedCreateCopiesFillsAndEnforcesCeiling()
    {
        NativeMemoryBudget budget = new(32);
        NativeTransfer<int> copied = NativeTransfer<int>.Create(budget, [3, 1, 4, 1]);
        NativeTransfer<int> uninit = NativeTransfer<int>.CreateUninitialized(budget, 4);
        uninit.Access(static view => view.AsSpan().Fill(7));
        Assert.Equal(32, budget.CaptureStatistics().CommittedBytes);
        Assert.Throws<NativeMemoryBudgetExceededException>(() => NativeTransfer<int>.Create(budget, 1, 5));
        Assert.Throws<NativeMemoryBudgetExceededException>(() => NativeTransfer<int>.Create(budget, [5]));
        Assert.Throws<NativeMemoryBudgetExceededException>(() => NativeTransfer<int>.CreateUninitialized(budget, 1));
        Assert.Equal(new[] { 3, 1, 4, 1 }, copied.Read(static view => view.AsSpan().ToArray()));
        Assert.Equal(new[] { 7, 7, 7, 7 }, uninit.Read(static view => view.AsSpan().ToArray()));
        copied.Dispose();
        uninit.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void ReturnedTransferStorageServesTheNextCreate()
    {
        NativeTransfer<long> first = NativeTransfer<long>.Create(8, 1);
        object control = first.ControlForTest()!;
        first.Dispose();
        NativeTransfer<long> second = NativeTransfer<long>.Create(8, 2);
        Assert.Same(control, second.ControlForTest());
        Assert.Equal(16, second.Read(static view => view[0] + view[7] + 12));
        second.Dispose();
    }

    [Fact]
    public async Task CreatedTransferMovesToAnotherThreadAndReturnsThere()
    {
        NativeTransfer<int>? source = NativeTransfer<int>.Create([5, 6, 7]);
        NativeTransfer<int> moved = NativeTransfer<int>.Move(ref source);
        int sum = await Task.Run(() =>
        {
            try
            {
                return moved.Read(static view => view[0] + view[1] + view[2]);
            }
            finally
            {
                moved.Dispose();
            }
        });
        Assert.Equal(18, sum);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1861", Justification = "One-shot expected arrays stay local to the assertions.")]
    public void DirectSpansReadAndWriteActiveTransferAndRejectStaleOrDefaultBindings()
    {
        NativeTransfer<int> uninitialized = default;
        Assert.Throws<NativeAllocationUninitializedException>(() => _ = uninitialized.AsSpan().Length);
        Assert.Throws<NativeAllocationUninitializedException>(() => _ = uninitialized.AsReadOnlySpan().Length);

        using (NativeTransfer<int> empty = NativeTransfer<int>.Create([]))
        {
            Assert.True(empty.AsSpan().IsEmpty);
            Assert.True(empty.AsReadOnlySpan().IsEmpty);
        }

        NativeTransfer<int>? source = NativeTransfer<int>.CreateUninitialized(4);
        NativeTransfer<int> stale = source.Value;
        Span<int> writeSpan = source.Value.AsSpan();
        writeSpan[0] = 10;
        writeSpan[1] = 20;
        writeSpan[2] = 30;
        writeSpan[3] = 40;
        Assert.Equal(new[] { 10, 20, 30, 40 }, source.Value.AsReadOnlySpan().ToArray());

        NativeTransfer<int> moved = NativeTransfer<int>.Move(ref source);
        Assert.Throws<InvalidOperationException>(() => _ = stale.AsSpan().Length);
        Assert.Throws<InvalidOperationException>(() => _ = stale.AsReadOnlySpan().Length);
        Assert.Equal(new[] { 10, 20, 30, 40 }, moved.AsReadOnlySpan().ToArray());

        moved.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = moved.AsSpan().Length);
        Assert.Throws<ObjectDisposedException>(() => _ = moved.AsReadOnlySpan().Length);
    }

    [Theory]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.Create(4, 0);", "NAM1025")]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.CreateUninitialized(4);", "NAM1025")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.Create(b, [1, 2]);", "NAM1025")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.Create(b, 4, 0);", "NAM1025")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.CreateUninitialized(b, 4);", "NAM1025")]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.Create(4, 0); NativeTransfer<int> u = t; u.Dispose();", "NAM1021")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.CreateUninitialized(b, 4); NativeTransfer<int> u = t; u.Dispose();", "NAM1021")]
    [InlineData("_ = NativeTransfer<int>.Create(4, 0);", "NAM1026")]
    [InlineData("_ = NativeTransfer<int>.CreateUninitialized(4);", "NAM1026")]
    [InlineData("NativeMemoryBudget b = new(64); _ = NativeTransfer<int>.Create(b, [1, 2]);", "NAM1026")]
    [InlineData("NativeMemoryBudget b = new(64); _ = NativeTransfer<int>.Create(b, 4, 0);", "NAM1026")]
    [InlineData("NativeMemoryBudget b = new(64); _ = NativeTransfer<int>.CreateUninitialized(b, 4);", "NAM1026")]
    public async Task AnalyzerTracksCreateLikeOtherAcquisitions(string body, string expected)
    {
        Assert.Contains(expected, await NativeIdsAsync(body), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.Create(4, 0); t.Dispose();")]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.CreateUninitialized(4); t.Dispose();")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.Create(b, [1, 2]); t.Dispose();")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.Create(b, 4, 0); t.Dispose();")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int> t = NativeTransfer<int>.CreateUninitialized(b, 4); t.Dispose();")]
    [InlineData("NativeTransfer<int> t = NativeTransfer<int>.Create([1, 2]); try { _ = t.Read(static v => v[0]); } finally { t.Dispose(); }")]
    [InlineData("NativeTransfer<int>? t = NativeTransfer<int>.Create(4, 0); NativeTransfer<int> u = NativeTransfer<int>.Move(ref t); u.Dispose();")]
    [InlineData("NativeMemoryBudget b = new(64); NativeTransfer<int>? t = NativeTransfer<int>.CreateUninitialized(b, 4); NativeTransfer<int> u = NativeTransfer<int>.Move(ref t); u.Dispose();")]
    public async Task AnalyzerAcceptsDisposedOrMovedCreate(string body)
    {
        Assert.Empty(await NativeIdsAsync(body));
    }

    private static async Task<string[]> NativeIdsAsync(string body)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    {{body}}
                }
            }
            """).ConfigureAwait(false);
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Id.StartsWith("CS", StringComparison.Ordinal) && diagnostic.Severity == DiagnosticSeverity.Error);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
