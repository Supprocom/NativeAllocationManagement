#pragma warning disable CA1303, CA5394, HLQ012, HLQ013 // Deterministic seeded stress test, plain loops, and summary output.
using System.Runtime.InteropServices;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(ProcessCounterGroup.Name)]
public sealed unsafe class NativeBlockPoolCoreTests
{
    private static void Settle()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        NativeEndedThreads.ReleaseEndedForTest();
    }

    // Short by default; NAM_POOL_STRESS=20 gives the multi-million-step runs.
    private static readonly int Scale = int.TryParse(Environment.GetEnvironmentVariable("NAM_POOL_STRESS"), System.Globalization.CultureInfo.InvariantCulture, out int v) && v > 0 ? v : 1;

    private sealed class Entry
    {
        public NativeBlockLease Lease;
        public byte Seed;
    }

    private static byte Pattern(byte seed, int i) => (byte)(seed + i * 31 + (i >> 8));

    private static void Fill(NativeBlockLease lease, byte seed)
    {
        byte* p = (byte*)lease.Pointer;
        int n = lease.Bytes;
        if (n <= 4096)
        {
            for (int i = 0; i < n; i++)
            {
                p[i] = Pattern(seed, i);
            }

            return;
        }

        foreach (int i in Probe(n))
        {
            p[i] = Pattern(seed, i);
        }
    }

    private static IEnumerable<int> Probe(int n)
    {
        for (int i = 0; i < 64; i++)
        {
            yield return i;
            yield return n - 1 - i;
        }

        for (int i = 64; i < n - 64; i += 509)
        {
            yield return i;
        }
    }

    private static void Verify(NativeBlockLease lease, byte seed)
    {
        byte* p = (byte*)lease.Pointer;
        int n = lease.Bytes;
        if (n <= 4096)
        {
            for (int i = 0; i < n; i++)
            {
                Assert.Equal(Pattern(seed, i), p[i]);
            }

            return;
        }

        foreach (int i in Probe(n))
        {
            Assert.Equal(Pattern(seed, i), p[i]);
        }
    }

    private static int RandomBytes(Random rng)
    {
        int roll = rng.Next(100);
        int cls = roll < 80 ? rng.Next(0, 9) : roll < 95 ? rng.Next(9, 15) : rng.Next(15, 19);
        int hi = 64 << cls;
        int lo = cls == 0 ? 1 : (hi >> 1) + 1;
        return rng.Next(lo, hi + 1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void RandomRentAndReturnMatchesTheReferenceModel(int seed)
    {
        Settle();
        long baseline = NativeMemoryAccounting.Snapshot().OutstandingNativeBytes;
        NativeBlockPoolCore pool = new();
        Random rng = new(seed * 7919);
        List<Entry> live = [];
        HashSet<nint> livePointers = [];
        try
        {
            for (int step = 0; step < 20_000 * Scale; step++)
            {
                bool rent = live.Count == 0 || (live.Count < 400 && rng.Next(100) < 52);
                if (rent)
                {
                    int bytes = rng.Next(64) == 0 ? 0 : RandomBytes(rng);
                    NativeBlockLease lease = pool.Rent(bytes);
                    if (bytes > 0)
                    {
                        Assert.Equal(0, (int)(lease.Pointer & 63));
                        Assert.True(livePointers.Add(lease.Pointer), "a live block was handed out again");
                        Assert.Equal(1u, lease.Gen & 1u);
                    }

                    Entry e = new() { Lease = lease, Seed = (byte)rng.Next(256) };
                    Fill(lease, e.Seed);
                    live.Add(e);
                }
                else
                {
                    int index = rng.Next(live.Count);
                    Entry e = live[index];
                    live[index] = live[^1];
                    live.RemoveAt(live.Count - 1);
                    Verify(e.Lease, e.Seed);
                    livePointers.Remove(e.Lease.Pointer);
                    pool.Return(e.Lease);
                }

                if (step % 5_000 == 0)
                {
                    Assert.Equal(live.Count(x => x.Lease.Bytes > 0), pool.LiveBlocks());
                }
            }

            foreach (Entry e in live)
            {
                Verify(e.Lease, e.Seed);
                pool.Return(e.Lease);
            }

            Assert.Equal(0, pool.LiveBlocks());
            Assert.True(pool.ChunkCount > 0 && pool.LargeCount > 0);
        }
        finally
        {
            pool.FreeAll();
        }

        Assert.Equal(baseline, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(16384)]
    [InlineData(16385)]
    [InlineData(300000)]
    public void DoubleReturnThrows(int bytes)
    {
        NativeBlockPoolCore pool = new();
        try
        {
            NativeBlockLease lease = pool.Rent(bytes);
            pool.Return(lease);
            Assert.Throws<InvalidOperationException>(() => pool.Return(lease));
            Assert.Equal(0, pool.LiveBlocks());
        }
        finally
        {
            pool.FreeAll();
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(16384)]
    [InlineData(16385)]
    [InlineData(300000)]
    public void StaleCopyAfterRerentThrowsAndLeavesTheNewLeaseValid(int bytes)
    {
        NativeBlockPoolCore pool = new();
        try
        {
            NativeBlockLease first = pool.Rent(bytes);
            NativeBlockLease stale = first;
            pool.Return(first);
            NativeBlockLease second = pool.Rent(bytes);
            Assert.Equal(first.Pointer, second.Pointer);
            Assert.NotEqual(first.Gen, second.Gen);
            Assert.Throws<InvalidOperationException>(() => pool.Return(stale));
            Fill(second, 9);
            Verify(second, 9);
            pool.Return(second);
            Assert.Equal(0, pool.LiveBlocks());
        }
        finally
        {
            pool.FreeAll();
        }
    }

    [Theory]
    [InlineData(100)]
    [InlineData(16384)]
    [InlineData(300000)]
    public void BlockNearGenWrapIsRetiredOnReturn(int bytes)
    {
        bool large = bytes > 16384;
        NativeBlockPoolCore pool = new();
        try
        {
            NativeBlockLease a = pool.Rent(bytes);
            NativeBlockLease b = pool.ForceGenForTest(a, 0xFFFFFFFBu);
            pool.Return(b);
            Assert.Equal(0, pool.RetiredBlocks);
            NativeBlockLease c = pool.Rent(bytes);
            Assert.Equal(a.Pointer, c.Pointer);
            Assert.Equal(0xFFFFFFFDu, c.Gen);
            // Its return would make the next rent wrap: retired instead of pushed.
            pool.Return(c);
            Assert.Equal(1, pool.RetiredBlocks);
            if (large)
            {
                // A retired large block is freed at once, so its lease is no longer checkable.
                Assert.Equal(1, pool.LargeFrees);
                Assert.Equal(0, pool.LargeCount);
                return;
            }

            Assert.Throws<InvalidOperationException>(() => pool.Return(c));
            Assert.Throws<InvalidOperationException>(() => pool.Return(a));
            List<NativeBlockLease> held = [];
            for (int i = 0; i < 2000; i++)
            {
                NativeBlockLease l = pool.Rent(bytes);
                Assert.NotEqual(a.Pointer, l.Pointer);
                held.Add(l);
            }

            foreach (NativeBlockLease l in held)
            {
                pool.Return(l);
            }

            Assert.Equal(0, pool.LiveBlocks());
        }
        finally
        {
            pool.FreeAll();
        }
    }

    private static int BlockCost(int bytes) =>
        bytes == 0 ? 0 : bytes <= 16384 ? 1 << NativeBlockPoolCore.ClassOf(bytes) : (1 << NativeBlockPoolCore.ClassOf(bytes)) + 64;

    [Fact]
    public void HotLoopWithRetiringBlocksKeepsRetainedBytesFlat()
    {
        Settle();
        long baseline = NativeMemoryAccounting.Snapshot().OutstandingNativeBytes;
        NativeBlockPoolCore pool = new() { InitialGenForTest = 0xFFFFFFFAu };
        int maxChunks = 0;
        try
        {
            for (int i = 0; i < 150_000 * Scale; i++)
            {
                NativeBlockLease l = pool.Rent(100);
                ((byte*)l.Pointer)[99] = 1;
                pool.Return(l);
                maxChunks = Math.Max(maxChunks, pool.ChunkCount);
                if (i % 10_000 == 0)
                {
                    Assert.Equal(baseline + pool.AllocatedBytes, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
                }
            }

            Assert.True(maxChunks <= 2, "chunks held: " + maxChunks);
            Assert.True(pool.ChunkFrees > 50 * Scale, "chunk frees: " + pool.ChunkFrees);
            Assert.Equal(0, pool.LiveBlocks());
        }
        finally
        {
            pool.FreeAll();
        }

        Assert.Equal(baseline, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(12)]
    public void MixedWorkloadWithRetiringBlocksStaysBoundedAndFreesRetiredChunks(int seed)
    {
        Settle();
        long baseline = NativeMemoryAccounting.Snapshot().OutstandingNativeBytes;
        NativeBlockPoolCore pool = new() { InitialGenForTest = 0xFFFFFFFAu };
        Random rng = new(seed);
        List<Entry> live = [];
        long maxRetained = 0;
        int maxChunksOfClass = 0;
        Span<int> liveByClass = stackalloc int[32];
        Span<int> peakLiveByClass = stackalloc int[32];
        int steps = 30_000 * Scale;
        try
        {
            for (int step = 0; step < steps; step++)
            {
                if (live.Count == 0 || (live.Count < 300 && rng.Next(100) < 50))
                {
                    int bytes = RandomBytes(rng);
                    NativeBlockLease lease = pool.Rent(bytes);
                    Entry e = new() { Lease = lease, Seed = (byte)rng.Next(256) };
                    Fill(lease, e.Seed);
                    live.Add(e);
                    int cls = NativeBlockPoolCore.ClassOf(bytes);
                    int curLive = ++liveByClass[cls];
                    if (curLive > peakLiveByClass[cls])
                    {
                        peakLiveByClass[cls] = curLive;
                    }
                }
                else
                {
                    int index = rng.Next(live.Count);
                    Entry e = live[index];
                    live[index] = live[^1];
                    live.RemoveAt(live.Count - 1);
                    Verify(e.Lease, e.Seed);
                    pool.Return(e.Lease);
                    liveByClass[NativeBlockPoolCore.ClassOf(e.Lease.Bytes)]--;
                }

                long retained = pool.AllocatedBytes;
                maxRetained = Math.Max(maxRetained, retained);

                if (step % 5_000 == 0)
                {
                    Assert.Equal(baseline + retained, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
                    long largeBytesBound = 0;
                    for (int c = NativeBlockPoolCore.LargeClass; c < 32; c++)
                    {
                        largeBytesBound += (long)peakLiveByClass[c] * ((1L << c) + 64);
                    }

                    long actualLargeBytes = retained - (long)pool.ChunkCount * NativeBlockPoolCore.ChunkBytes;
                    Assert.True(actualLargeBytes <= largeBytesBound, $"large {actualLargeBytes} > bound {largeBytesBound}");
                    for (int c = 6; c <= 14; c++)
                    {
                        int perChunk = Math.Max(1, (NativeBlockPoolCore.ChunkBytes - 128) >> c);
                        int maxExpectedChunks = ((peakLiveByClass[c] + perChunk - 1) / perChunk) * 2 + 2;
                        int actualChunks = pool.ChunksOfClass(c);
                        Assert.True(actualChunks <= maxExpectedChunks, $"class {c}: chunks {actualChunks} > bound {maxExpectedChunks}");
                        maxChunksOfClass = Math.Max(maxChunksOfClass, actualChunks);
                    }
                }
            }

            long liveBytes = live.Sum(x => (long)BlockCost(x.Lease.Bytes));
            Assert.True(pool.ChunkFrees > 1 && pool.LargeFrees > 1, $"chunk frees {pool.ChunkFrees}, large frees {pool.LargeFrees}");
            foreach (Entry e in live)
            {
                pool.Return(e.Lease);
            }

            Assert.Equal(0, pool.LiveBlocks());
            Assert.True(liveBytes >= 0);
            Console.WriteLine($"retire stress seed {seed}: max retained {maxRetained} B, max chunks per class {maxChunksOfClass}, chunk frees {pool.ChunkFrees}, large frees {pool.LargeFrees}");
        }
        finally
        {
            pool.FreeAll();
        }

        Assert.Equal(baseline, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
    }

    [Fact]
    public void ZeroLengthLeaseReturnsAsNoOpAndNegativeIsRejected()
    {
        NativeBlockPoolCore pool = new();
        try
        {
            NativeBlockLease z = pool.Rent(0);
            pool.Return(z);
            pool.Return(z);
            Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1));
            Assert.Equal(0, pool.ChunkCount + pool.LargeCount);
        }
        finally
        {
            pool.FreeAll();
        }
    }

    [Fact]
    public void FreeAllLeavesAccountingAtBaselineAndPoolUsableAgain()
    {
        Settle();
        long baseline = NativeMemoryAccounting.Snapshot().OutstandingNativeBytes;
        NativeBlockPoolCore pool = new();
        for (int round = 0; round < 2; round++)
        {
            List<NativeBlockLease> held = [];
            for (int c = 0; c < 19; c++)
            {
                held.Add(pool.Rent(64 << c));
            }

            long during = NativeMemoryAccounting.Snapshot().OutstandingNativeBytes;
            Assert.Equal(baseline + pool.AllocatedBytes, during);
            Assert.True(pool.AllocatedBytes > 0);
            foreach (NativeBlockLease l in held)
            {
                pool.Return(l);
            }

            pool.FreeAll();
            Assert.Equal(0, pool.AllocatedBytes);
            Assert.Equal(baseline, NativeMemoryAccounting.Snapshot().OutstandingNativeBytes);
        }
    }

    [Fact]
    public void ChunkBlocksSitInTheirOwnClassWithoutOverlap()
    {
        NativeBlockPoolCore pool = new();
        try
        {
            List<(nint Pointer, int Size)> all = [];
            List<NativeBlockLease> held = [];
            for (int c = 0; c <= 8; c++)
            {
                int bytes = 64 << c;
                for (int i = 0; i < 300; i++)
                {
                    NativeBlockLease l = pool.Rent(bytes);
                    held.Add(l);
                    all.Add((l.Pointer, bytes));
                }
            }

            all.Sort((x, y) => x.Pointer.CompareTo(y.Pointer));
            for (int i = 1; i < all.Count; i++)
            {
                Assert.True(all[i - 1].Pointer + all[i - 1].Size <= all[i].Pointer);
            }

            foreach (NativeBlockLease l in held)
            {
                pool.Return(l);
            }
        }
        finally
        {
            pool.FreeAll();
        }
    }

    [Fact]
    public void ResolveChecksTheTableEpochBeforeTouchingChunkMemory()
    {
        NativeBlockPoolCore pool = new() { InitialGenForTest = 0xFFFFFFFAu, ReadLogForTest = [] };
        List<nint> log = pool.ReadLogForTest!;
        pool.BeforeChunkFreeForTest = chunk =>
        {
            // Make the dead chunk look valid: matching id, epoch and gens.
            NativeBlockChunkHeader* h = (NativeBlockChunkHeader*)chunk;
            uint* gens = (uint*)(h + 1);
            for (int i = 0; i < h->BlockCount; i++)
            {
                gens[i] = 0xFFFFFFFBu;
            }
        };
        try
        {
            NativeBlockLease first = pool.Rent(100);
            Assert.True(pool.DescribeForTest(first, out uint id, out uint epoch, out uint slot));
            Assert.Equal(0xFFFFFFFBu, first.Gen);
            Assert.True(pool.TryResolve(id, epoch, slot, first.Gen, out nint p));
            Assert.Equal(first.Pointer, p);
            Assert.NotEmpty(log);
            Assert.False(pool.TryResolve(id, epoch, slot, first.Gen + 2, out _));
            Assert.False(pool.TryResolve(id, epoch + 1, slot, first.Gen, out _));
            Assert.False(pool.TryResolve(id + 5000, epoch, slot, first.Gen, out _));
            pool.Return(first);
            Assert.False(pool.TryResolve(id, epoch, slot, first.Gen, out _));

            // Retire every block of the chunk so it is freed.
            while (pool.ChunkFrees == 0)
            {
                NativeBlockLease l = pool.Rent(100);
                pool.Return(l);
            }

            log.Clear();
            Assert.False(pool.TryResolve(id, epoch, slot, 0xFFFFFFFBu, out _));
            Assert.Empty(log);

            // The entry is reused for the next chunk with a later epoch; the stale handle still fails.
            NativeBlockLease next = pool.Rent(100);
            Assert.True(pool.DescribeForTest(next, out uint id2, out uint epoch2, out uint slot2));
            Assert.Equal(id, id2);
            Assert.True(epoch2 > epoch);
            log.Clear();
            Assert.False(pool.TryResolve(id, epoch, slot, 0xFFFFFFFBu, out _));
            Assert.Empty(log);
            Assert.True(pool.TryResolve(id2, epoch2, slot2, next.Gen, out nint p2));
            Assert.Equal(next.Pointer, p2);
            pool.Return(next);

            pool.FreeAll();
            log.Clear();
            Assert.False(pool.TryResolve(id2, epoch2, slot2, next.Gen, out _));
            NativeBlockLease again = pool.Rent(100);
            Assert.True(pool.DescribeForTest(again, out uint id3, out uint epoch3, out _));
            Assert.True(id3 != id2 || epoch3 > epoch2);
            log.Clear();
            Assert.False(pool.TryResolve(id2, epoch2, slot2, next.Gen, out _));
            Assert.Empty(log);
            pool.Return(again);
        }
        finally
        {
            pool.FreeAll();
        }
    }
}
