using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativePoolSharedTests
{
    [Fact]
    public void SharedIsOneActivePoolPerThread()
    {
        NativePool<int> first = NativePool<int>.Shared;
        Assert.Same(first, NativePool<int>.Shared);
        Assert.NotSame(first, NativePool<long>.Shared);

        NativePool<int>? other = null;
        Thread thread = new(() => other = NativePool<int>.Shared);
        thread.Start();
        thread.Join();
        Assert.NotNull(other);
        Assert.NotSame(first, other);
        first.Dispose();
    }

    [Fact]
    public void DisposedSharedPoolIsReplacedOnNextAccess()
    {
        NativePool<int> first = NativePool<int>.Shared;
        first.Dispose();
        NativePool<int> second = NativePool<int>.Shared;
        Assert.NotSame(first, second);

        using (Pooled<int> lease = second.Rent(16, 7))
        {
            Assert.Equal(7, lease.AsSpan()[15]);
        }

        second.Dispose();
    }

    [Fact]
    public void SharedRentalsReuseRetainedStorage()
    {
        NativePool<int> pool = NativePool<int>.Shared;
        using (Pooled<int> lease = NativePool<int>.Shared.Rent(32, 0))
        {
            lease.AsSpan()[0] = 1;
        }

        long allocations = NativeMemoryTestHooks.Snapshot().AllocationCount;
        using (Pooled<int> lease = NativePool<int>.Shared.Rent(32, 0))
        {
            Assert.Equal(0, lease.AsSpan()[0]);
        }

        Assert.Equal(allocations, NativeMemoryTestHooks.Snapshot().AllocationCount);
        Assert.Equal(16, NativePool<int>.Shared.Process(16, 0, 0, static (values, _) => values.Length));
        pool.Dispose();
    }

    [Theory]
    [InlineData("using Pooled<int> lease = NativePool<int>.Shared.Rent(16, 0); lease.AsSpan()[0] = 1;")]
    [InlineData("NativePool<int> pool = NativePool<int>.Shared; using Pooled<int> lease = pool.Rent(16, 0); lease.AsSpan()[0] = 1;")]
    [InlineData("var pool = NativePool<int>.Shared; using Pooled<int> lease = pool.Rent(16, 0); lease.AsSpan()[0] = 1;")]
    [InlineData("NativePool<int> pool; pool = NativePool<int>.Shared; using Pooled<int> lease = pool.Rent(16, 0);")]
    public async Task SharedPoolNeedsNoDisposalOfItsOwn(string body)
    {
        Assert.Empty(await NativeIdsAsync(body));
    }

    [Theory]
    [InlineData("NativePool<int> pool = NativePool<int>.Shared; Pooled<int> lease = pool.Rent(16, 0); lease.AsSpan()[0] = 1;", "NAM1003")]
    [InlineData("var pool = NativePool<int>.Shared; using Pooled<int> lease = pool.Rent(4, 0); Span<int> s = lease.AsSpan(); lease.Dispose(); s[0] = 1;", "NAM1051")]
    [InlineData("using NativePool<int> owned = new(4); NativePool<int> alias = owned;", "NAM1001")]
    public async Task LeasesFromTheSharedPoolStayTracked(string body, string expected)
    {
        Assert.Contains(expected, await NativeIdsAsync(body), StringComparer.Ordinal);
    }

    [Theory]
    [InlineData("_ = System.Threading.Channels.Channel.CreateUnbounded<Pooled<byte>>();", "CS9244")]
    [InlineData("using Pooled<byte> lease = NativePool<byte>.Shared.Rent(64, 0); _ = System.Threading.Tasks.Task.Run(() => lease.Dispose());", "CS8175")]
    [InlineData("NativePool<byte> pool = NativePool<byte>.Shared; _ = System.Threading.Tasks.Task.Run(() => { using Pooled<byte> l = pool.Rent(64, 0); });", "NAM1059")]
    public async Task SharedPoolAndLeaseCannotCrossThreadsAtCompileTime(string body, string expected)
    {
        Assert.Contains(expected, await AllErrorsAsync(body), StringComparer.Ordinal);
    }

    [Fact]
    public async Task SharedPoolLeaseCannotBeReturnedToAnotherThreadPoolAndDisposesOnOwnerThreadExit()
    {
        const int standaloneLength = 131_072;
        NativePool<byte>? sharedA = null;
        nint leasedPtr = 0;
        uint leasedGen = 0;
        using ManualResetEventSlim rented = new(false);
        using ManualResetEventSlim inspected = new(false);

        Thread ownerThread = new(() =>
        {
            sharedA = NativePool<byte>.Shared;
            using Pooled<byte> lease = sharedA.Rent(standaloneLength, 0x2A);
            leasedPtr = lease._pointer;
            leasedGen = lease._gen;
            rented.Set();
            inspected.Wait();
        });
        ownerThread.Start();
        rented.Wait();

        Assert.NotNull(sharedA);
        try
        {
            await Task.Run(() =>
            {
                NativePool<byte> sharedB = NativePool<byte>.Shared;
                Assert.NotSame(sharedA, sharedB);
                Assert.NotEqual(sharedA!.Id, sharedB.Id);
                Assert.Throws<NativeAllocationReturnedException>(() => sharedB.Return(leasedPtr, leasedGen, standaloneLength));
                Assert.Throws<NativeAllocationStateException>(() => sharedA.GetStatistics());
                Assert.Throws<NativeAllocationStateException>(() => sharedA.TrimRetainedMemory());
                sharedB.Dispose();
            }).ConfigureAwait(true);
        }
        finally
        {
            inspected.Set();
            ownerThread.Join();
        }

        NativeEndedThreads.ReleaseEndedForTest();
        Assert.Throws<NativeAllocationDisposedException>(() => sharedA!.Rent(64, 0));
        Assert.Throws<NativeAllocationDisposedException>(() => sharedA!.Return(leasedPtr, leasedGen, standaloneLength));
    }

    private static async Task<string[]> AllErrorsAsync(string body)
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
            """,
            treatWarningsAsErrors: true).ConfigureAwait(false);
        return diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)
            .ToArray();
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
            """,
            treatWarningsAsErrors: true).ConfigureAwait(false);
        Assert.DoesNotContain(diagnostics, static diagnostic => diagnostic.Id.StartsWith("CS", StringComparison.Ordinal) && diagnostic.Severity == DiagnosticSeverity.Error);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
