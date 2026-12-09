using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativePoolProcessTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public void FilledScopePublishesExactPrefixAndReturnsAfterResult(int length)
    {
        using NativePool<int> pool = new(8, NativeMemoryReturn.Free);
        int result = pool.Process(length, 42, 11, (values, state) =>
        {
            Assert.Equal(length, values.Length);
            Assert.Equal(-1, values.IndexOfAnyExcept(42));
            Assert.Equal(1, pool.CurrentAllocationRecordCountForTest);
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
            Assert.Equal(0, pool.CurrentInitializationCountForTest);
            Assert.Equal(length * 4, pool.GetStatistics().RequestedBytes);
            values.Fill(state);
            return state + values.Length;
        });
        Assert.Equal(length + 11, result);
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
        using Pooled<int> reused = pool.Rent(length, 7);
        Assert.Equal(-1, reused.Read(static view => view.AsSpan().IndexOfAnyExcept(7)));
    }

    [Fact]
    public void FailureReturnsTheScopeAfterNestedGrowthReplacesTheMetadataBank()
    {
        using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
        OperationCanceledException expected = new("processor failure");
        OperationCanceledException actual = Assert.Throws<OperationCanceledException>(() =>
            pool.Process<int, int>(2, 7, 0, (values, _) =>
            {
                using Pooled<int> first = pool.Rent(2, 11);
                using Pooled<int> second = pool.Rent(2, 13);
                using Pooled<int> third = pool.Rent(2, 17);
                using Pooled<int> fourth = pool.Rent(2, 19);
                Assert.True(pool.CurrentBankCapacitiesForTest().Slabs > 4);
                Assert.Equal(5, pool.CurrentAllocationRecordCountForTest);
                Assert.Equal(40, pool.GetStatistics().RequestedBytes);
                Assert.Equal(-1, values.IndexOfAnyExcept(7));
                throw expected;
            }));
        Assert.Same(expected, actual);
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
        using Pooled<int> reused = pool.Rent(2, 23);
        Assert.Equal(46, reused.Read(static view => view[0] + view[1]));
    }

    [Fact]
    public void NestedScopesRemainActiveAcrossInnerSuccessAndFailure()
    {
        using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
        int result = pool.Process(2, 7, 0, (outer, _) =>
        {
            Assert.Equal(22, pool.Process(2, 11, 0, (inner, _) =>
            {
                Assert.Equal(2, pool.CurrentGenerationActiveOperationsForTest);
                return inner[0] + inner[1];
            }));
            Assert.Throws<OperationCanceledException>(() => pool.Process<int, int>(2, 13, 0,
                static (_, _) => throw new OperationCanceledException()));
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
            Assert.Throws<InvalidOperationException>(pool.Dispose);
            Assert.Throws<InvalidOperationException>(pool.Retire);
            Assert.Equal((nuint)NativePool<int>.ChunkBytes, pool.TrimRetainedMemory());
            Assert.Equal(8, pool.GetStatistics().RequestedBytes);
            return outer[0] + outer[1];
        });
        Assert.Equal(14, result);
        Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
        Assert.Equal(NativeAlignedAllocation.GetBackingByteLength(8), pool.TrimRetainedMemory());
    }

    [Fact]
    public void OldTokensCannotBorrowOrReturnThePrivateRental()
    {
        using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
        nint ptr;
        uint staleGen;
        using (Pooled<int> old = pool.Rent(2, 5))
        {
            ptr = old.PointerForTest();
            staleGen = old.GenForTest();
        }
        uint guessedGen = staleGen + 2;
        Assert.Equal(14, pool.Process(2, 7, 0, (values, _) =>
        {
            NativeAllocationReturnedException stale = Assert.Throws<NativeAllocationReturnedException>(() => pool.EnterBorrow(ptr, staleGen, "stale"));
            Assert.Equal(1, stale.ActiveOperationCount);
            Assert.Throws<NativeAllocationReturnedException>(() => pool.Return(ptr, staleGen, 2));
            Assert.Throws<NativeAllocationReturnedException>(() => pool.Move(ptr, staleGen, 2));
            NativeAllocationReturnedException guessed = Assert.Throws<NativeAllocationReturnedException>(() => pool.EnterBorrow(ptr, guessedGen, "guessed"));
            Assert.Equal(1, guessed.ActiveOperationCount);
            Assert.Throws<NativeAllocationReturnedException>(() => pool.Return(ptr, guessedGen, 2));
            Assert.Throws<NativeAllocationReturnedException>(() => pool.Move(ptr, guessedGen, 2));
            Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);
            return values[0] + values[1];
        }));
    }

    [Fact]
    public void RejectedEntryNeverInvokesProcessorOrClaimsASlab()
    {
        // Exactly one two-element slab fits.
        NativeMemoryBudget budget = new((long)NativeAlignedAllocation.GetBackingByteLength(8));
        using NativePool<int> pool = new(budget, 2, 0, NativeMemoryReturn.Free);
        int calls = 0;
        int CountCall(scoped Span<int> _, int __) => ++calls;
        Assert.Throws<ArgumentNullException>(() => pool.Process<int, int>(2, 7, 0, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Process(-1, 7, 0, CountCall));
        using (Pooled<int> existing = pool.Rent(2, 11))
        {
            Assert.Throws<NativeMemoryBudgetExceededException>(() => pool.Process(2, 7, 0, CountCall));
            Assert.Equal(22, existing.Read(static view => view[0] + view[1]));
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public void PrivateScopesDoNotConsumeOrDependOnPublicLeaseTokens()
    {
        using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
        Assert.Equal(14, pool.Process(2, 7, 0, static (values, _) => values[0] + values[1]));
        Assert.Throws<OperationCanceledException>(() => pool.Process<int, int>(2, 11, 0,
            static (_, _) => throw new OperationCanceledException()));
        Assert.Equal(0u, pool.FirstStandaloneRawGenForTest());
        using (Pooled<int> lease = pool.Rent(2, 13))
        {
            Assert.Equal(1u, pool.FirstStandaloneRawGenForTest());
            Assert.Equal(26, lease.Read(static view => view[0] + view[1]));
        }
        Assert.Equal(2u, pool.FirstStandaloneRawGenForTest());
        pool.SetGenFloorForTest(NativePool<int>.RetireGen - 2);
        Assert.Equal(34, pool.Process(2, 17, 0, static (values, _) => values[0] + values[1]));
        Assert.Equal(NativePool<int>.RetireGen - 2, pool.FirstStandaloneRawGenForTest());
        Pooled<int> finalLease = pool.Rent(2, 19);
        bool moveRefused = false;
        try { _ = Pooled<int>.Move(ref finalLease); }
        catch (InvalidOperationException) { moveRefused = true; }
        Assert.True(moveRefused);
        finalLease.Dispose();
    }

    [Fact]
    public void FailedBackingAdmissionRollsBackBeforeProcessorEntry()
    {
        NativeMemoryBudget budget = new(128);
        using NativePool<int> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
        NativeMemoryTestHooks.FailNextAllocation();
        Assert.Throws<NativeAllocationFailedException>(() => pool.Process(2, 7, 0, static (_, _) => 1));
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(22, pool.Process(2, 11, 0, static (values, _) => values[0] + values[1]));
    }

    [Fact]
    public void WrongThreadAndDisposedOwnerCannotEnterAProcessor()
    {
        using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
        Exception? failure = null;
        Thread worker = new(() => failure = Record.Exception(() => pool.Process(2, 7, 0, static (_, _) => 1)));
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
        Assert.IsType<NativeAllocationStateException>(failure);
        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        pool.Dispose();
        Assert.Throws<NativeAllocationDisposedException>(() => pool.Process(2, 7, 0, static (_, _) => 1));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("pool.Dispose();", "NAM1005")]
    [InlineData("pool.Retire();", "NAM1009")]
    public async Task AnalyzerTracksScopeOwnerAndSourceVisibleHelper(string before, string? expected)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static int Run()
                {
                    using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
                    {{before}}
                    int direct = pool.Process(2, 7, 0, static (values, state) => values[0] + values[1] + state);
                    return direct + Helper(pool);
                }
                private static int Helper(NativePool<int> pool) =>
                    pool.Process(processor: static (values, state) => values[0] + state, state: 0, value: 11, length: 2);
            }
            """;
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        Assert.DoesNotContain(diagnostics, static item => string.Equals(item.Id, "AD0001", StringComparison.Ordinal));
        if (expected is not null)
            Assert.Contains(expected, AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
        else
            Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Theory]
    [InlineData("pool.Dispose();")]
    [InlineData("pool.Retire();")]
    [InlineData("_ = pool.Process(1, 11, 0, static (inner, _) => inner[0]); pool.Retire();")]
    public async Task AnalyzerRejectsLifecycleChangesInsideTheOwningScope(string change)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static int Run()
                {
                    NativePool<int> pool = new(2, NativeMemoryReturn.Free);
                    try
                    {
                        return pool.Process(2, 7, 0, (values, _) =>
                        {
                            {{change}}
                            return values[0];
                        });
                    }
                    finally { pool.Dispose(); }
                }
            }
            """;
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        Assert.DoesNotContain(diagnostics, static item => string.Equals(item.Id, "AD0001", StringComparison.Ordinal));
        Assert.Contains("NAM1007", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ConfinedResetDiagnosticsRemainConservativeInsideCallback()
    {
        const string source = """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeArena arena = new();
                    ArenaLease<int> values = arena.Scratch<int>(1, static writer => writer.Fill(7));
                    values.Access(_ =>
                    {
                        arena.Reset();
                    });
                }
            }
            """;
        Assert.DoesNotContain(AnalyzerContractTests.Compile(source), static item => item.Severity == DiagnosticSeverity.Error);
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source);
        Assert.DoesNotContain(diagnostics, static item => string.Equals(item.Id, "AD0001", StringComparison.Ordinal));
        Assert.Equal(["NAM1007"], AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    [Theory]
    [InlineData("NativeConcurrentPool<int>")]
    [InlineData("NativeConcurrentArena")]
    public void RemovedSynchronizedOwnersReportCompilerErrorObsoleteDiagnostic(string ownerType)
    {
        string source = $$"""
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Accept({{ownerType}} owner) { }
            }
            """;
        Assert.Contains(AnalyzerContractTests.Compile(source), static item =>
            item.Severity == DiagnosticSeverity.Error && string.Equals(item.Id, "CS0619", StringComparison.Ordinal));
    }

    [Fact]
    public void ScopedSpanCannotEscapeThroughAProcessorResult()
    {
        const string source = """
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static Span<int> Run()
                {
                    using NativePool<int> pool = new(2, NativeMemoryReturn.Free);
                    return pool.Process(2, 7, 0, static (values, _) => values);
                }
            }
            """;
        Assert.Contains(AnalyzerContractTests.Compile(source), static item =>
            item.Severity == DiagnosticSeverity.Error && string.Equals(item.Id, "CS9244", StringComparison.Ordinal));
    }
}
