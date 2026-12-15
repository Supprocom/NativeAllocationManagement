#pragma warning disable CA5394, HLQ012, HLQ013 // Deterministic seeded stress test and plain loops.
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(ProcessCounterGroup.Name)]
public sealed class NativePoolRedesignStressTests
{
    private static void SettleProcessCounters()
    {
        NativeEndedThreads.ReleaseEndedForTest();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        NativeEndedThreads.ReleaseEndedForTest();
    }
    private static readonly int Scale =
        int.TryParse(Environment.GetEnvironmentVariable("NAM_POOL_STRESS"), System.Globalization.CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : 1;

    private struct LiveSlot
    {
        public nint Address;
        public int Length;
        public byte Seed;
        public bool Active;
    }

    private static byte Pattern(byte seed, int index) =>
        (byte)(seed + index * 31 + (index >> 7));

    private static void WritePattern(Span<byte> span, byte seed)
    {
        if (span.Length <= 1024)
        {
            for (int i = 0; i < span.Length; i++)
            {
                span[i] = Pattern(seed, i);
            }

            return;
        }

        for (int i = 0; i < 32; i++)
        {
            span[i] = Pattern(seed, i);
            int tail = span.Length - 1 - i;
            span[tail] = Pattern(seed, tail);
        }

        for (int i = 32; i < span.Length - 32; i += 251)
        {
            span[i] = Pattern(seed, i);
        }
    }

    private static void VerifyPattern(ReadOnlySpan<byte> span, byte seed)
    {
        if (span.Length <= 1024)
        {
            for (int i = 0; i < span.Length; i++)
            {
                Assert.Equal(Pattern(seed, i), span[i]);
            }

            return;
        }

        for (int i = 0; i < 32; i++)
        {
            Assert.Equal(Pattern(seed, i), span[i]);
            int tail = span.Length - 1 - i;
            Assert.Equal(Pattern(seed, tail), span[tail]);
        }

        for (int i = 32; i < span.Length - 32; i += 251)
        {
            Assert.Equal(Pattern(seed, i), span[i]);
        }
    }

    private static int NextRandomLength(Random rng)
    {
        int roll = rng.Next(100);
        if (roll < 4)
        {
            return 0;
        }

        if (roll < 80)
        {
            int cls = rng.Next(0, 9); // 1 .. 16,384 B (chunk classes)
            int hi = 64 << cls;
            int lo = cls == 0 ? 1 : (hi >> 1) + 1;
            return rng.Next(lo, hi + 1);
        }

        if (roll < 96)
        {
            return rng.Next(16_385, 65_537); // standalone medium-large
        }

        return rng.Next(65_537, 262_145); // standalone large up to 256 KiB
    }

    // Holds up to 8 ref-struct Pooled<byte> leases on the stack while driving a
    // model-based random sequence of rent, move, borrow, trim, stale-check and return.
    [Theory]
    [InlineData(101)]
    [InlineData(202)]
    [InlineData(303)]
    [InlineData(404)]
    [InlineData(505)]
    public void ModelBasedRandomPoolOperationsMatchReferenceModel(int seed)
    {
        SettleProcessCounters();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        using NativePool<byte> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        Assert.Equal(24, Unsafe.SizeOf<Pooled<byte>>());
        Assert.Equal(24, Unsafe.SizeOf<Pooled<int>>());

        Pooled<byte> s0 = default, s1 = default, s2 = default, s3 = default;
        Pooled<byte> s4 = default, s5 = default, s6 = default, s7 = default;
        Pooled<byte> stale = default;
        bool hasStale = false;
        Span<LiveSlot> model = stackalloc LiveSlot[8];
        HashSet<nint> liveAddresses = [];
        Random rng = new(seed * 7919);
        int liveCount = 0;
        long expectedRequestedBytes = 0;
        long expectedTrimCalls = 0;
        long expectedTrimmedBytes = 0;

        try
        {
            int steps = 15_000 * Scale;
            for (int step = 0; step < steps; step++)
            {
                int slot = rng.Next(8);
                int action = rng.Next(100);

                if (!model[slot].Active)
                {
                    int length = NextRandomLength(rng);
                    byte patternSeed = (byte)rng.Next(1, 255);
                    int mode = rng.Next(3);
                    Pooled<byte> rented = mode switch
                    {
                        0 => pool.Rent(length, patternSeed),
                        1 => pool.RentUninitialized(length),
                        _ => pool.Rent(length, writer => writer.Fill(patternSeed))
                    };

                    WritePattern(rented.AsSpan(), patternSeed);
                    nint addr = length == 0 ? 0 : GetStartAddress(rented.AsSpan());
                    if (length > 0)
                    {
                        Assert.Equal(0, (int)(addr & 63));
                        Assert.True(liveAddresses.Add(addr), "Live pooled block aliased another live lease.");
                        Assert.True(rented.Capacity >= length);
                    }

                    AssignSlot(slot, rented, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
                    model[slot] = new LiveSlot { Address = addr, Length = length, Seed = patternSeed, Active = true };
                    liveCount++;
                    expectedRequestedBytes += length;
                }
                else if (action < 45)
                {
                    // Verify payload, save stale copy, and return.
                    Pooled<byte> current = ReadSlot(slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7);
                    VerifyPattern(current.AsSpan(), model[slot].Seed);
                    stale = current;
                    hasStale = true;
                    current.Dispose();
                    ClearSlot(slot, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
                    if (model[slot].Length > 0)
                    {
                        Assert.True(liveAddresses.Remove(model[slot].Address));
                    }

                    liveCount--;
                    expectedRequestedBytes -= model[slot].Length;
                    model[slot] = default;

                    // Immediate double-return and stale-read rejection.
                    AssertReturned(stale);
                }
                else if (action < 65)
                {
                    // Move lease in place and verify previous copy becomes stale.
                    Pooled<byte> beforeMove = ReadSlot(slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7);
                    Pooled<byte> moved = MoveSlot(slot, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
                    AssignSlot(slot, moved, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
                    AssertReturned(beforeMove);
                    stale = beforeMove;
                    hasStale = true;
                    VerifyPattern(moved.AsSpan(), model[slot].Seed);
                }
                else if (action < 85)
                {
                    // Borrow + nested borrow; verify return and move during borrow fail closed.
                    Pooled<byte> current = ReadSlot(slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7);
                    byte expectedSeed = model[slot].Seed;
                    int expectedLen = model[slot].Length;
                    int observedLen = current.Read(view =>
                    {
                        VerifyPattern(view.AsSpan(), expectedSeed);
                        return view.Length;
                    });
                    Assert.Equal(expectedLen, observedLen);
                    AssertBorrowBlocksDisposeAndMove(pool, slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7);
                    VerifyPattern(current.AsSpan(), expectedSeed);
                }
                else if (action < 93)
                {
                    // One-shot pool.Process while other leases are live.
                    int procLen = rng.Next(0, 513);
                    byte fill = (byte)rng.Next(1, 255);
                    int result = pool.Process(procLen, fill, fill, static (span, expected) =>
                    {
                        for (int i = 0; i < span.Length; i++)
                        {
                            if (span[i] != expected)
                            {
                                return -1;
                            }
                        }

                        return span.Length;
                    });
                    Assert.Equal(procLen, result);
                }
                else
                {
                    // Explicit trim while a mix of live and idle chunks/blocks exist.
                    nuint released = rng.Next(2) == 0
                        ? pool.TrimRetainedMemory()
                        : pool.TrimRetainedMemoryByBytes(65_536);
                    expectedTrimCalls++;
                    expectedTrimmedBytes += (long)released;
                    if (hasStale)
                    {
                        // Even if the stale lease's chunk was physically freed by trim,
                        // stale operations must throw NativeAllocationReturnedException safely.
                        AssertReturned(stale);
                    }
                }

                if ((step & 1023) == 0)
                {
                    NativeOwnerStatistics stats = pool.GetStatistics();
                    Assert.Equal(expectedRequestedBytes, stats.RequestedBytes);
                    Assert.Equal(liveCount, pool.CurrentAllocationRecordCountForTest);
                    Assert.Equal(0, pool.CurrentGenerationActiveOperationsForTest);
                    Assert.Equal(expectedTrimCalls, stats.TrimCallCount);
                    Assert.Equal(expectedTrimmedBytes, stats.TrimmedBytes);
                    Assert.Equal(baseline + stats.RetainedBytes, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
                }
            }
        }
        finally
        {
            DisposeIfActive(0, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(1, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(2, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(3, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(4, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(5, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(6, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
            DisposeIfActive(7, model, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
        }

        Assert.Equal(0, pool.CurrentAllocationRecordCountForTest);
        Assert.Equal(0, pool.GetStatistics().RequestedBytes);
        pool.Dispose();
        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void GenWrapRetirementOnPooledFreesRetiredChunksAndKeepsRetainedBytesFlat()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        using NativePool<byte> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);
        pool.SetGenFloorForTest(NativePool<byte>.RetireGen - 4);

        Pooled<byte> first = pool.Rent(100, (byte)7);
        Pooled<byte> staleAtNearLimit = first;
        first.Dispose();

        // Second lease on same block hits RetireGen - 1 and retires on Dispose.
        Pooled<byte> retiring = pool.Rent(100, (byte)9);
        Pooled<byte> staleRetired = retiring;
        retiring.Dispose();

        AssertReturned(staleAtNearLimit);
        AssertReturned(staleRetired);

        long maxRetained = 0;
        for (int i = 0; i < 60_000 * Scale; i++)
        {
            using Pooled<byte> lease = pool.RentUninitialized(100);
            lease.AsSpan()[99] = 1;
            maxRetained = Math.Max(maxRetained, pool.GetStatistics().RetainedBytes);
        }

        // At most 2 chunks (128 KiB) retained at any point; retired chunks are freed automatically.
        Assert.True(maxRetained <= 2 * 65_536, $"Expected <= 131072 B retained, got {maxRetained}");
        Assert.True(pool.GetStatistics().FreshSegmentAllocationCount > 20 * Scale);
        AssertReturned(staleRetired);

        // Large standalone block (> 16 KiB) also retires and frees immediately at RetireGen - 1.
        using (Pooled<byte> large1 = pool.RentUninitialized(32_768))
        {
            large1.AsSpan()[0] = 3;
        }

        long retainedBeforeRetire = pool.GetStatistics().RetainedBytes;
        using (Pooled<byte> large2 = pool.RentUninitialized(32_768))
        {
            large2.AsSpan()[0] = 5;
        }

        Assert.True(pool.GetStatistics().RetainedBytes < retainedBeforeRetire);
        pool.Dispose();
        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void BudgetRefusalMidRunLeavesExistingLeasesAndPoolValid()
    {
        NativeMemoryBudget budget = new(65_536);
        using NativePool<byte> pool = new(budget, 0, 0, NativeMemoryReturn.Free);
        using Pooled<byte> live = pool.Rent(128, (byte)42);
        Assert.Equal(65_536, budget.CaptureStatistics().CommittedBytes);

        // A large rental requiring another allocation exceeds the 64 KiB budget and fails cleanly.
        Assert.Throws<NativeMemoryBudgetExceededException>(() => pool.Rent(40_000, (byte)1));
        Assert.Equal(0, budget.CaptureStatistics().ReservedBytes);
        Assert.Equal(65_536, budget.CaptureStatistics().CommittedBytes);

        // Another small rental from the already-allocated 64 KiB chunk still succeeds!
        using (Pooled<byte> sibling = pool.Rent(128, (byte)19))
        {
            Assert.Equal(19, sibling.AsSpan()[127]);
        }

        Assert.Equal(42, live.AsSpan()[127]);
    }

    [Fact]
    public void RentSharedAndRentSharedUninitializedReuseThreadPoolAndIsolateThreads()
    {
        NativePool<int> shared = NativePool<int>.Shared;
        nint firstAddress;
        using (Pooled<int> filled = NativePool<int>.RentShared(64, 123))
        {
            Assert.Equal(64, filled.Length);
            Assert.Equal(123, filled.AsSpan()[0]);
            Assert.Equal(123, filled.AsSpan()[63]);
            firstAddress = GetStartAddress(filled.AsSpan());
        }

        long allocationsBefore = NativeMemoryDiagnostics.Snapshot().AllocationCount;
        using (Pooled<int> uninit = NativePool<int>.RentSharedUninitialized(64))
        {
            Assert.Equal(firstAddress, GetStartAddress(uninit.AsSpan()));
            // Bytes beyond the 8-byte intrusive free-list link still hold 123; overwrite cleanly.
            Assert.Equal(123, uninit.AsSpan()[2]);
            uninit.AsSpan().Fill(77);
            Assert.Equal(77, uninit.Read(static v => v[63]));
        }

        Assert.Equal(allocationsBefore, NativeMemoryDiagnostics.Snapshot().AllocationCount);

        nint otherThreadAddress = 0;
        NativeThreadState ended = TestThread.Run(() =>
        {
            using Pooled<int> workerLease = NativePool<int>.RentShared(64, 9);
            otherThreadAddress = GetStartAddress(workerLease.AsSpan());
            Assert.Equal(9, workerLease.AsSpan()[63]);
        });
        Assert.NotEqual(firstAddress, otherThreadAddress);
        NativeEndedThreads.ReleaseEndedForTest();
        GC.KeepAlive(ended);

        // Disposing Shared causes the next RentShared to create a fresh Shared instance seamlessly.
        shared.Dispose();
        using (Pooled<int> afterDispose = NativePool<int>.RentShared(16, 55))
        {
            Assert.Equal(55, afterDispose.AsSpan()[15]);
        }

        NativePool<int>.Shared.Dispose();
    }

    [Fact]
    public void DeepStandaloneMultiClassOutOfOrderMoveProcessAndTrimPreserveInvariants()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long baseline = NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes;
        using NativePool<byte> pool = new(returnMemoryOnDispose: NativeMemoryReturn.Free);

        // Exercise deep (> 16 KiB) standalone allocations across 3 size classes (32 KiB, 64 KiB, 128 KiB),
        // out-of-order returns (breaking MRU cache to exercise _standaloneBuckets), Move, Borrow, Process,
        // 0-length interleaving, and TrimRetainedMemoryByBytes.
        Pooled<byte> a0 = pool.Rent(32_768, (byte)0x11);
        Pooled<byte> a1 = pool.RentUninitialized(32_768);
        Pooled<byte> b0 = pool.Rent(65_536, (byte)0x22);
        Pooled<byte> b1 = pool.Rent(65_536, static w => w.Fill(0x33));
        Pooled<byte> c0 = pool.Rent(131_072, (byte)0x44);
        Pooled<byte> z0 = pool.RentUninitialized(0);
        a1.AsSpan().Fill(0x12);

        Assert.Equal(0, z0.Length);
        Assert.Equal(0, z0.Capacity);
        Assert.True(a0.Capacity >= 32_768);
        Assert.True(b0.Capacity >= 65_536);
        Assert.True(c0.Capacity >= 131_072);

        // Move b1 and verify old alias becomes stale immediately via _standaloneBuckets lookup.
        Pooled<byte> b1Stale = b1;
        Pooled<byte> b1Moved = Pooled<byte>.Move(ref b1);
        AssertReturned(b1Stale);
        Assert.Equal(0x33, b1Moved.Read(static v => v[65_535]));

        // Nested Process on > 16 KiB while 6 standalone leases remain active.
        int procByte = pool.Process(65_536, (byte)0x55, 10, static (span, idx) => span[idx]);
        Assert.Equal(0x55, procByte);

        // Return in scrambled non-MRU order so both _lastStandaloneIndex and _standaloneBuckets are exercised.
        Pooled<byte> a0Stale = a0;
        b0.Dispose();
        z0.Dispose();
        a0.Dispose();
        c0.Dispose();
        a1.Dispose();
        b1Moved.Dispose();
        AssertReturned(a0Stale);

        long allocsBeforeReuse = NativeMemoryDiagnostics.Snapshot().AllocationCount;
        for (int round = 0; round < 32; round++)
        {
            using Pooled<byte> r32 = pool.RentUninitialized(32_768);
            using Pooled<byte> r64 = pool.Rent(65_536, (byte)(round & 0x7F));
            using Pooled<byte> r128 = pool.RentUninitialized(131_072);
            using Pooled<byte> rz = pool.RentUninitialized(0);
            r32.AsSpan()[32_767] = 0x7A;
            r128.AsSpan()[131_071] = 0x7B;
            Assert.Equal((byte)(round & 0x7F), r64.AsSpan()[65_535]);
            Assert.Equal(0, rz.AsSpan().Length);
        }

        Assert.Equal(allocsBeforeReuse, NativeMemoryDiagnostics.Snapshot().AllocationCount);

        nuint trimmed = pool.TrimRetainedMemoryByBytes(131_072);
        Assert.True(trimmed >= 131_072);

        // Re-renting after TrimRetainedMemory rebuilds standalone indices cleanly.
        using (Pooled<byte> afterTrim = pool.Rent(65_536, (byte)0x66))
        {
            Assert.Equal(0x66, afterTrim.AsSpan()[0]);
        }

        pool.Dispose();
        Assert.Equal(baseline, NativeMemoryDiagnostics.Snapshot().OutstandingNativeBytes);
    }

    [Theory]
    [InlineData("Pooled<int> leaked = NativePool<int>.RentShared(16, 1); leaked.AsSpan()[0] = 2;", "NAM1003")]
    [InlineData("Pooled<int> leaked = NativePool<int>.RentSharedUninitialized(16); leaked.AsSpan()[0] = 2;", "NAM1003")]
    [InlineData("Pooled<int> lease = NativePool<int>.RentShared(16, 1); lease.Dispose(); _ = lease.Length;", "NAM1004")]
    [InlineData("using Pooled<int> lease = NativePool<int>.RentShared(16, 1); Span<int> s = lease.AsSpan(); lease.Dispose(); s[0] = 1;", "NAM1051")]
    [InlineData("using Pooled<int> lease = NativePool<int>.RentSharedUninitialized(16); Span<int> s = lease.AsSpan(); lease.Dispose(); s[0] = 1;", "NAM1051")]
    public async Task RentSharedLeasesEnforceAnalyzerOwnershipAndSpanLifetimes(string body, string expectedId)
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
            """);
        Assert.DoesNotContain(
            diagnostics,
            static d => d.Id.StartsWith("CS", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(expectedId, AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    [Fact]
    public async Task ProperlyDisposedRentSharedLeasesProduceZeroDiagnostics()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static int Run()
                {
                    using Pooled<int> a = NativePool<int>.RentShared(16, 3);
                    using Pooled<int> b = NativePool<int>.RentSharedUninitialized(16);
                    b.AsSpan().Fill(4);
                    return a.AsSpan()[0] + b.AsSpan()[15];
                }
            }
            """);
        Assert.Empty(AnalyzerContractTests.NativeDiagnostics(diagnostics));
    }

    private static unsafe nint GetStartAddress<T>(Span<T> span)
        where T : unmanaged =>
        (nint)Unsafe.AsPointer(ref span[0]);

    private static void AssertReturned(scoped Pooled<byte> stale)
    {
        bool readRefused = false;
        try
        {
            _ = stale.AsSpan();
        }
        catch (NativeAllocationReturnedException)
        {
            readRefused = true;
        }

        Assert.True(readRefused);

        bool disposeRefused = false;
        try
        {
            stale.Dispose();
        }
        catch (NativeAllocationReturnedException)
        {
            disposeRefused = true;
        }

        Assert.True(disposeRefused);
    }

    private static void AssertBorrowBlocksDisposeAndMove(
        NativePool<byte> pool,
        int slot,
        scoped in Pooled<byte> s0,
        scoped in Pooled<byte> s1,
        scoped in Pooled<byte> s2,
        scoped in Pooled<byte> s3,
        scoped in Pooled<byte> s4,
        scoped in Pooled<byte> s5,
        scoped in Pooled<byte> s6,
        scoped in Pooled<byte> s7)
    {
        Pooled<byte> outer = ReadSlot(slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7);
        using PooledBorrow<byte> borrow = outer.EnterBorrow("Access");
        Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);

        // Nested borrow on the same block also succeeds and keeps borrow active until both exit.
        using (PooledBorrow<byte> nested = outer.EnterBorrow("Read"))
        {
            Assert.Equal(2, pool.CurrentGenerationActiveOperationsForTest);
            _ = nested.View.Length;
        }

        Assert.Equal(1, pool.CurrentGenerationActiveOperationsForTest);

        bool disposeBlocked = false;
        try
        {
            outer.Dispose();
        }
        catch (InvalidOperationException)
        {
            disposeBlocked = true;
        }

        Assert.True(disposeBlocked);

        Pooled<byte> copyForMove = outer;
        bool moveBlocked = false;
        try
        {
            _ = Pooled<byte>.Move(ref copyForMove);
        }
        catch (InvalidOperationException)
        {
            moveBlocked = true;
        }

        Assert.True(moveBlocked);
    }

    private static Pooled<byte> ReadSlot(
        int slot,
        scoped in Pooled<byte> s0,
        scoped in Pooled<byte> s1,
        scoped in Pooled<byte> s2,
        scoped in Pooled<byte> s3,
        scoped in Pooled<byte> s4,
        scoped in Pooled<byte> s5,
        scoped in Pooled<byte> s6,
        scoped in Pooled<byte> s7) =>
        slot switch
        {
            0 => s0,
            1 => s1,
            2 => s2,
            3 => s3,
            4 => s4,
            5 => s5,
            6 => s6,
            _ => s7
        };

    private static void AssignSlot(
        int slot,
        Pooled<byte> value,
        scoped ref Pooled<byte> s0,
        scoped ref Pooled<byte> s1,
        scoped ref Pooled<byte> s2,
        scoped ref Pooled<byte> s3,
        scoped ref Pooled<byte> s4,
        scoped ref Pooled<byte> s5,
        scoped ref Pooled<byte> s6,
        scoped ref Pooled<byte> s7)
    {
        switch (slot)
        {
            case 0: s0 = value; break;
            case 1: s1 = value; break;
            case 2: s2 = value; break;
            case 3: s3 = value; break;
            case 4: s4 = value; break;
            case 5: s5 = value; break;
            case 6: s6 = value; break;
            default: s7 = value; break;
        }
    }

    private static Pooled<byte> MoveSlot(
        int slot,
        scoped ref Pooled<byte> s0,
        scoped ref Pooled<byte> s1,
        scoped ref Pooled<byte> s2,
        scoped ref Pooled<byte> s3,
        scoped ref Pooled<byte> s4,
        scoped ref Pooled<byte> s5,
        scoped ref Pooled<byte> s6,
        scoped ref Pooled<byte> s7) =>
        slot switch
        {
            0 => Pooled<byte>.Move(ref s0),
            1 => Pooled<byte>.Move(ref s1),
            2 => Pooled<byte>.Move(ref s2),
            3 => Pooled<byte>.Move(ref s3),
            4 => Pooled<byte>.Move(ref s4),
            5 => Pooled<byte>.Move(ref s5),
            6 => Pooled<byte>.Move(ref s6),
            _ => Pooled<byte>.Move(ref s7)
        };

    private static void ClearSlot(
        int slot,
        scoped ref Pooled<byte> s0,
        scoped ref Pooled<byte> s1,
        scoped ref Pooled<byte> s2,
        scoped ref Pooled<byte> s3,
        scoped ref Pooled<byte> s4,
        scoped ref Pooled<byte> s5,
        scoped ref Pooled<byte> s6,
        scoped ref Pooled<byte> s7) =>
        AssignSlot(slot, default, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);

    private static void DisposeIfActive(
        int slot,
        scoped Span<LiveSlot> model,
        scoped ref Pooled<byte> s0,
        scoped ref Pooled<byte> s1,
        scoped ref Pooled<byte> s2,
        scoped ref Pooled<byte> s3,
        scoped ref Pooled<byte> s4,
        scoped ref Pooled<byte> s5,
        scoped ref Pooled<byte> s6,
        scoped ref Pooled<byte> s7)
    {
        if (!model[slot].Active)
        {
            return;
        }

        ReadSlot(slot, in s0, in s1, in s2, in s3, in s4, in s5, in s6, in s7).Dispose();
        ClearSlot(slot, ref s0, ref s1, ref s2, ref s3, ref s4, ref s5, ref s6, ref s7);
        model[slot] = default;
    }
}
