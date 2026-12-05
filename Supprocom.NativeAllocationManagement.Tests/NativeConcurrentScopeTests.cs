using System.Buffers;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeConcurrentScopeTests
{
    [Fact]
    public void ASecondOpenScopeIsRefusedAndTheFirstKeepsWorking()
    {
        using NativeConcurrentPool<int> pool = new();
        using NativeConcurrentScope<int> first = pool.BeginScope();

        NativeAllocationInUseException refused = Assert.Throws<NativeAllocationInUseException>(() => _ = pool.BeginScope());

        Assert.Contains("Another scope of this pool is still open; dispose it first. No scope was started.", refused.Message, StringComparison.Ordinal);
        ConcurrentPooled<int> lease = first.Lease(2, static writer => writer.Fill(7));
        Assert.Equal(7, lease.Read(static view => view[0]));
    }

    [Fact]
    public void AScopeWhoseThreadEndedIsRecycledByAPoolWideCallAndByBeginScope()
    {
        using NativeConcurrentPool<int> pool = new();
        Thread first = new(() => _ = pool.BeginScope());
        first.Start();
        Assert.True(first.Join(TimeSpan.FromSeconds(10)));
        pool.ReleaseLeasesToNativeMemory();

        Thread second = new(() => _ = pool.BeginScope());
        second.Start();
        Assert.True(second.Join(TimeSpan.FromSeconds(10)));
        using NativeConcurrentScope<int> scope = pool.BeginScope();
        Assert.Equal(7, scope.Lease(2, static writer => writer.Fill(7)).Read(static view => view[0]));
    }

    [Fact]
    public void AScopeOpenOnALiveThreadStillRefusesPoolWideCalls()
    {
        using NativeConcurrentPool<int> pool = new();
        using ManualResetEventSlim opened = new(false);
        using ManualResetEventSlim exit = new(false);
        Thread owner = new(() =>
        {
            _ = pool.BeginScope();
            opened.Set();
            Assert.True(exit.Wait(TimeSpan.FromSeconds(10)));
        });
        owner.Start();
        Assert.True(opened.Wait(TimeSpan.FromSeconds(10)));

        NativeAllocationInUseException refused = Assert.Throws<NativeAllocationInUseException>(pool.ReleaseLeasesToNativeMemory);
        Assert.Contains("A scope of this pool is still open; dispose it first. No lease generation was invalidated or reset.", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Another scope of this pool is still open; dispose it first. No scope was started.", Assert.Throws<NativeAllocationInUseException>(() => _ = pool.BeginScope()).Message, StringComparison.Ordinal);
        exit.Set();
        Assert.True(owner.Join(TimeSpan.FromSeconds(10)));

        pool.ReleaseLeasesToNativeMemory();
    }

    [Fact]
    public void DisposingTheScopeEndsItsLeasesAndReopensThePoolForANewScope()
    {
        using NativeConcurrentPool<int> pool = new();
        NativeConcurrentScope<int> first = pool.BeginScope();
        ConcurrentPooled<int> stale = first.Lease(2, static writer => writer.Fill(7));
        Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);
        first.Dispose();
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);

        // A ref struct lease cannot be captured by Assert.Throws.
        try
        {
            _ = stale.Read(static view => view[0]);
            Assert.Fail("A scoped lease must be stale after its scope is disposed.");
        }
        catch (NativeAllocationException)
        {
        }

        using NativeConcurrentScope<int> second = pool.BeginScope();
        ConcurrentPooled<int> fresh = second.Lease(2, static writer => writer.Fill(9));
        Assert.Equal(9, fresh.Read(static view => view[0]));
    }

    [Fact]
    public void AScopeEndsWhileAnotherThreadsOperationRunsAndThePoolReopens()
    {
        using NativeConcurrentPool<int> pool = new();
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        Thread other = new(() => pool.Process(4, 3, 0, (span, _) =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30)));
            return span[0];
        }));
        other.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
        using (NativeConcurrentScope<int> scope = pool.BeginScope())
        {
            Assert.Equal(7, scope.Lease(2, static writer => writer.Fill(7)).Read(static view => view[0]));
        }

        using (NativeConcurrentScope<int> next = pool.BeginScope())
        {
            Assert.Equal(8, next.Lease(2, static writer => writer.Fill(8)).Read(static view => view[0]));
        }

        release.Set();
        Assert.True(other.Join(TimeSpan.FromSeconds(30)));
        pool.ReleaseLeasesToNativeMemory();
    }

    [Fact]
    public void APinnedScopedLeaseKeepsItsScopeOpenUntilTheUnpin()
    {
        using NativeConcurrentPool<int> pool = new();
        NativeConcurrentScope<int> scope = pool.BeginScope();
        MemoryHandle pin = scope.Lease(2, static writer => writer.Fill(7)).AsMemory().Pin();
        bool refused = false;
        try
        {
            scope.Dispose();
        }
        catch (NativeAllocationInUseException)
        {
            refused = true;
        }

        Assert.True(refused);
        Assert.Throws<NativeAllocationInUseException>(pool.ReleaseLeasesToNativeMemory);
        pin.Dispose();
        scope.Dispose();
        pool.ReleaseLeasesToNativeMemory();
    }

    [Fact]
    public void ALeaseDisposedEarlyIsSkippedWhenTheScopeEnds()
    {
        using NativeConcurrentPool<int> pool = new();
        using (NativeConcurrentScope<int> scope = pool.BeginScope())
        {
            ConcurrentPooled<int> early = scope.Lease(2, static writer => writer.Fill(1));
            ConcurrentPooled<int> kept = scope.Lease(2, static writer => writer.Fill(2));
            early.Dispose();
            Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);
            Assert.Equal(2, kept.Read(static view => view[0]));
        }

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
    }

    [Theory]
    [InlineData("using NativeConcurrentPool<int> pool = new(); NativeConcurrentScope<int> scope = pool.BeginScope(); ConcurrentPooled<int> lease = scope.Lease(1, static w => w.Fill(0));", "NAM1006")]
    [InlineData("using NativeConcurrentPool<int> pool = new(); using NativeConcurrentScope<int> scope = pool.BeginScope(); scope.Dispose();", "NAM1005")]
    [InlineData("using NativeConcurrentPool<int> pool = new(); using NativeConcurrentScope<int> scope = pool.BeginScope(); NativeConcurrentScope<int> alias = scope; ConcurrentPooled<int> lease = alias.Lease(1, static w => w.Fill(0));", "NAM1001")]
    [InlineData("using NativeConcurrentPool<int> pool = new(); using NativeConcurrentScope<int> scope = pool.BeginScope(); ConcurrentPooled<int> lease = scope.Lease(1, static w => w.Fill(0)); Span<int> s = default; s = lease.AsSpan(); scope.Dispose(); s[0] = 1;", "NAM1051")]
    public async Task ScopeMisuseIsReportedByTheAnalyzer(string body, string expectedId)
    {
        string[] ids = await NativeIdsAsync(body);
        Assert.Contains(expectedId, ids, StringComparer.Ordinal);
    }

    [Fact]
    public async Task AReturnedScopeLeaseIsReportedAsALocalEscape()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static ConcurrentPooled<int> Run(NativeConcurrentPool<int> pool)
                {
                    using NativeConcurrentScope<int> scope = pool.BeginScope();
                    return scope.Lease(1, static w => w.Fill(0));
                }
            }
            """);
        Assert.Contains("NAM1012", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("using NativeConcurrentPool<int> pool = new(); using NativeConcurrentScope<int> scope = pool.BeginScope(); ConcurrentPooled<int> a = scope.Lease(1, static w => w.Fill(0)); ConcurrentPooled<int> b = scope.Lease(1, static w => w.Fill(1)); a.Clear(); b.Clear();")]
    [InlineData("using NativeConcurrentPool<int> pool = new(); { using NativeConcurrentScope<int> scope = pool.BeginScope(); ConcurrentPooled<int> a = scope.Lease(1, static w => w.Fill(0)); Span<int> s = a.AsSpan(); s[0] = 1; } { using NativeConcurrentScope<int> scope = pool.BeginScope(); ConcurrentPooled<int> a = scope.Lease(1, static w => w.Fill(0)); a.Clear(); }")]
    public async Task ProperScopeUseIsAccepted(string body)
    {
        string[] ids = await NativeIdsAsync(body);
        Assert.DoesNotContain(ids, static id => id is "NAM1001" or "NAM1003" or "NAM1005" or "NAM1006" or "NAM1012" or "NAM1051");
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
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
