using System.Collections.Immutable;
using System.Threading.Channels;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeChannelTests
{
    [Fact]
    public void ConstructorValidityGuardsRejectInvalidArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new NativeChannel<byte>(null!, 8));
        Assert.Throws<ArgumentNullException>(() => new NativeChannel<byte>(null!, 8, singleWriter: true, singleReader: true, NativeMemoryReturn.Reuse));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeChannel<byte>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeChannel<byte>(-4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativeChannel<byte>(8, (NativeMemoryReturn)99));
    }

    [Fact]
    public void RentNegativeLengthThrowsArgumentOutOfRangeException()
    {
        using NativeChannel<int> channel = new(8, NativeMemoryReturn.Free);
        Assert.Throws<ArgumentOutOfRangeException>(() => channel.Rent(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => channel.RentUninitialized(-1));
    }

    [Fact]
    public void DefaultLeaseAsSpanIsEmptyAndClearAndDisposeAreNoOps()
    {
        NativeChannelLease<int> empty = default;
        Assert.Equal(0, empty.Length);
        Assert.True(empty.AsSpan().IsEmpty);
        empty.Clear();
        empty.Dispose();
    }

    [Fact]
    public async Task WriteRejectsDefaultLeaseAndForwardsCrossChannelLeasesZeroCopy()
    {
        NativeMemoryBudget budget = new(8 * 1024 * 1024);
        using (NativeChannel<byte> channelA = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free))
        using (NativeChannel<byte> channelB = new(budget, 4, singleWriter: false, singleReader: false, NativeMemoryReturn.Free))
        {
            NativeChannelLease<byte> defaultLease = default;
            Assert.Throws<InvalidOperationException>(() => channelA.TryWrite(ref defaultLease));
            Assert.Throws<InvalidOperationException>(() => channelA.Write(ref defaultLease));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await channelA.WriteAsync(defaultLease).ConfigureAwait(true));

            // Subsequent small rent remains valid and non-null (free list not poisoned by default lease).
            (nint originalPtr, NativeChannelLease<byte> middle) = ForwardSyncThroughChannelB(channelA, channelB);

            await channelA.WriteAsync(middle).ConfigureAwait(true);
            Assert.True(channelA.TryRead(out NativeChannelLease<byte> returned));
            Assert.Equal(originalPtr, returned._pointer);
            Assert.Equal(99, returned.AsSpan()[0]);
            returned.Dispose();

            // Disposing a downstream channel with unread foreign leases returns them to the origin depot.
            DisposeTransientStageWithUnreadForeignLeaseSync(budget, channelA);
            Assert.True(channelA.TrimRetainedMemory() >= 524_288u);
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    private static (nint OriginalPtr, NativeChannelLease<byte> Middle) ForwardSyncThroughChannelB(
        NativeChannel<byte> channelA,
        NativeChannel<byte> channelB)
    {
        NativeChannelLease<byte> hop = channelA.Rent(64, 7);
        nint originalPtr = hop._pointer;
        Assert.NotEqual(0, originalPtr);

        channelB.Write(ref hop);
        Assert.True(channelB.TryRead(out NativeChannelLease<byte> middle));
        Assert.Equal(originalPtr, middle._pointer);
        middle.AsSpan()[0] = 99;
        return (originalPtr, middle);
    }

    private static void DisposeTransientStageWithUnreadForeignLeaseSync(
        NativeMemoryBudget budget,
        NativeChannel<byte> channelA)
    {
        using NativeChannel<byte> transientStage = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> stranded = channelA.Rent(524_288, 11);
        transientStage.Write(ref stranded);
    }

    [Fact]
    public async Task CompletePreventsFurtherWritesAndDrainsBufferedItems()
    {
        NativeMemoryBudget budget = new(4 * 1024 * 1024);
        using NativeChannel<int> channel = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);

        NativeChannelLease<int> first = channel.Rent(8, 42);
        Assert.True(channel.TryWrite(ref first));
        Assert.False(channel.IsCompleted);

        Assert.True(channel.TryComplete());
        Assert.True(channel.IsCompleted);
        Assert.False(channel.TryComplete());
        Assert.Throws<ChannelClosedException>(() => channel.Complete());

        NativeChannelLease<int> afterClose = channel.Rent(8, 1);
        Assert.False(channel.TryWrite(ref afterClose));
        Assert.Throws<ChannelClosedException>(() => channel.Write(ref afterClose));

        NativeChannelLease<int> afterCloseAsync = channel.Rent(8, 2);
        await Assert.ThrowsAsync<ChannelClosedException>(async () => await channel.WriteAsync(afterCloseAsync).ConfigureAwait(true));

        DrainCompletedSync(channel);
        Assert.False(await channel.WaitToReadAsync().ConfigureAwait(true));
    }

    private static void DrainCompletedSync(NativeChannel<int> channel)
    {
        Assert.True(channel.WaitToRead());
        Assert.True(channel.TryRead(out NativeChannelLease<int> received));
        Assert.Equal(42, received.AsSpan()[7]);
        received.Dispose();
        Assert.False(channel.WaitToRead());
    }

    [Fact]
    public async Task DisposedChannelRejectsEveryOperation()
    {
        NativeChannel<byte> channel = new(4, NativeMemoryReturn.Free);
        NativeChannelLease<byte> beforeDispose = channel.Rent(16, 1);
        channel.Dispose();
        channel.Dispose();

        Assert.Throws<NativeAllocationDisposedException>(() => channel.Rent(16, 0));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.RentUninitialized(16));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.TryWrite(ref beforeDispose));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.Write(ref beforeDispose));
        await Assert.ThrowsAsync<NativeAllocationDisposedException>(async () => await channel.WriteAsync(beforeDispose).ConfigureAwait(true));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.TryRead(out _));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.WaitToRead());
        await Assert.ThrowsAsync<NativeAllocationDisposedException>(async () => _ = await channel.WaitToReadAsync().ConfigureAwait(true));
        Assert.Throws<NativeAllocationDisposedException>(() => channel.TryComplete());
        Assert.Throws<NativeAllocationDisposedException>(() => channel.Complete());
        Assert.Throws<NativeAllocationDisposedException>(() => channel.TrimRetainedMemory());
        Assert.Throws<NativeAllocationDisposedException>(() => channel.TrimRetainedMemoryByBytes(64));
    }

    [Fact]
    public void ZeroLengthLeaseRoundTripsWithoutAllocatingSlabs()
    {
        NativeMemoryBudget budget = new(1024);
        using NativeChannel<long> channel = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);

        NativeChannelLease<long> empty = channel.Rent(0, 99L);
        Assert.Equal(0, empty.Length);
        Assert.True(empty.AsSpan().IsEmpty);
        empty.Clear();
        channel.Write(ref empty);

        Assert.True(channel.TryRead(out NativeChannelLease<long> read));
        Assert.Equal(0, read.Length);
        Assert.True(read.AsSpan().IsEmpty);
        read.Dispose();

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        Assert.Equal(0, budget.CaptureStatistics().AllocationCount);
    }

    [Theory]
    [InlineData(64, 512)]
    [InlineData(4096, 256)]
    [InlineData(131072, 64)]
    [InlineData(1048576, 12)]
    public async Task SyncSpscPipelineStreamsSmallMediumAndLargeBuffersWithReuse(int byteSize, int itemCount)
    {
        NativeMemoryBudget budget = new(64L * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 8, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        Assert.Equal(8, channel.Capacity);
        Assert.True(channel.Id > 0);

        Task producer = Task.Run(() =>
        {
            for (int i = 0; i < itemCount; i++)
            {
                NativeChannelLease<byte> lease = channel.RentUninitialized(byteSize);
                Span<byte> span = lease.AsSpan();
                span[0] = (byte)(i & 0xFF);
                span[byteSize - 1] = (byte)((i * 7) & 0xFF);
                channel.Write(ref lease);
            }

            channel.Complete();
        });

        int receivedCount = 0;
        Task consumer = Task.Run(() =>
        {
            while (channel.WaitToRead())
            {
                while (channel.TryRead(out NativeChannelLease<byte> lease))
                {
                    Span<byte> span = lease.AsSpan();
                    Assert.Equal(byteSize, span.Length);
                    Assert.Equal((byte)(receivedCount & 0xFF), span[0]);
                    Assert.Equal((byte)((receivedCount * 7) & 0xFF), span[byteSize - 1]);
                    if (receivedCount == 0)
                    {
                        lease.Clear();
                        Assert.Equal(0, lease.AsSpan()[0]);
                    }

                    lease.Dispose();
                    receivedCount++;
                }
            }
        });

        await Task.WhenAll(producer, consumer).ConfigureAwait(true);
        Assert.Equal(itemCount, receivedCount);
        Assert.True(budget.CaptureStatistics().AllocationCount <= 12);

        nuint trimmed = channel.TrimRetainedMemory();
        Assert.True(trimmed > 0);
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void TrimRetainedMemoryFlushesProducerLocalStackAndReleasesSuperSlab()
    {
        NativeMemoryBudget budget = new(8 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 8, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);

        for (int i = 0; i < 4; i++)
        {
            NativeChannelLease<byte> lease = channel.Rent(4096, (byte)i);
            Assert.True(channel.TryWrite(ref lease));
        }

        for (int i = 0; i < 4; i++)
        {
            if (channel.TryRead(out NativeChannelLease<byte> lease))
            {
                Assert.Equal((byte)i, lease.AsSpan()[0]);
                lease.Dispose();
            }
        }

        // Drains all 4 returned slots, stashing 3 in the producer-local LIFO stack and returning 1.
        using (NativeChannelLease<byte> fifth = channel.Rent(4096, 0x7F))
        {
            Assert.Equal(0x7F, fifth.AsSpan()[0]);
        }

        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        nuint trimmed = channel.TrimRetainedMemory();
        Assert.True(trimmed >= 4 * 4096);
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);

        NativeChannelLease<byte> fresh = channel.Rent(4096, 0x5A);
        Assert.True(channel.TryWrite(ref fresh));
        if (channel.TryRead(out NativeChannelLease<byte> received))
        {
            using (received)
            {
                Assert.Equal(0x5A, received.AsSpan()[4095]);
            }
        }
    }

    [Fact]
    public async Task AsyncSpscPipelineHandlesBackpressureAndDrainsCleanly()
    {
        NativeMemoryBudget budget = new(8 * 1024 * 1024);
        using NativeChannel<int> channel = new(budget, 3, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);

        const int count = 150;
        Task producer = Task.Run(async () =>
        {
            for (int i = 0; i < count; i++)
            {
                NativeChannelLease<int> lease = channel.Rent(16, i);
                await channel.WriteAsync(lease).ConfigureAwait(false);
            }

            channel.Complete();
        });

        long sum = 0;
        int seen = 0;
        Task consumer = Task.Run(async () =>
        {
            while (await channel.WaitToReadAsync().ConfigureAwait(false))
            {
                while (channel.TryRead(out NativeChannelLease<int> lease))
                {
                    Assert.Equal(seen, lease.AsSpan()[0]);
                    Assert.Equal(seen, lease.AsSpan()[15]);
                    sum += lease.AsSpan()[0];
                    lease.Dispose();
                    seen++;
                }
            }
        });

        await Task.WhenAll(producer, consumer).ConfigureAwait(true);
        Assert.Equal(count, seen);
        Assert.Equal((long)(count - 1) * count / 2, sum);
    }

    [Fact]
    public async Task MpmcPipelineEnforcesNonPowerOfTwoCapacityAcrossMultipleWritersAndReaders()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<int> channel = new(budget, 7, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);

        const int writers = 4;
        const int readers = 4;
        const int perWriter = 400;

        Task[] writerTasks = new Task[writers];
        for (int w = 0; w < writers; w++)
        {
            int writerId = w;
            writerTasks[w] = (writerId & 1) == 0
                ? Task.Run(() =>
                {
                    for (int i = 0; i < perWriter; i++)
                    {
                        int val = (writerId * perWriter) + i + 1;
                        NativeChannelLease<int> lease = channel.Rent(32, val);
                        channel.Write(ref lease);
                    }
                })
                : Task.Run(async () =>
                {
                    for (int i = 0; i < perWriter; i++)
                    {
                        int val = (writerId * perWriter) + i + 1;
                        NativeChannelLease<int> lease = channel.Rent(32, val);
                        await channel.WriteAsync(lease).ConfigureAwait(false);
                    }
                });
        }

        long totalSum = 0;
        int totalCount = 0;
        Task[] readerTasks = new Task[readers];
        for (int r = 0; r < readers; r++)
        {
            int readerId = r;
            readerTasks[r] = (readerId & 1) == 0
                ? Task.Run(() =>
                {
                    long localSum = 0;
                    int localCount = 0;
                    while (channel.WaitToRead())
                    {
                        while (channel.TryRead(out NativeChannelLease<int> lease))
                        {
                            int v = lease.AsSpan()[0];
                            Assert.Equal(v, lease.AsSpan()[31]);
                            localSum += v;
                            localCount++;
                            lease.Dispose();
                        }
                    }

                    Interlocked.Add(ref totalSum, localSum);
                    Interlocked.Add(ref totalCount, localCount);
                })
                : Task.Run(async () =>
                {
                    long localSum = 0;
                    int localCount = 0;
                    while (await channel.WaitToReadAsync().ConfigureAwait(false))
                    {
                        while (channel.TryRead(out NativeChannelLease<int> lease))
                        {
                            int v = lease.AsSpan()[0];
                            Assert.Equal(v, lease.AsSpan()[31]);
                            localSum += v;
                            localCount++;
                            lease.Dispose();
                        }
                    }

                    Interlocked.Add(ref totalSum, localSum);
                    Interlocked.Add(ref totalCount, localCount);
                });
        }

        await Task.WhenAll(writerTasks).ConfigureAwait(true);
        channel.Complete();
        await Task.WhenAll(readerTasks).ConfigureAwait(true);

        int expectedCount = writers * perWriter;
        long expectedSum = (long)expectedCount * (expectedCount + 1) / 2;
        Assert.Equal(expectedCount, totalCount);
        Assert.Equal(expectedSum, totalSum);
    }

    [Fact]
    public async Task CancellationReleasesUnsentBuffersAndUnblocksReadersAndWriters()
    {
        NativeMemoryBudget budget = new(8 * 1024 * 1024);
        using (NativeChannel<byte> channel = new(budget, 1, singleWriter: true, singleReader: true, NativeMemoryReturn.Free))
        {
            using CancellationTokenSource preCanceled = new();
            await preCanceled.CancelAsync().ConfigureAwait(true);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                _ = await channel.WaitToReadAsync(preCanceled.Token).ConfigureAwait(true));
            Assert.ThrowsAny<OperationCanceledException>(() => channel.WaitToRead(preCanceled.Token));

            using CancellationTokenSource liveReadCancel = new(TimeSpan.FromMilliseconds(40));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                _ = await channel.WaitToReadAsync(liveReadCancel.Token).ConfigureAwait(true));

            // Fill capacity (1 item) so subsequent Write / WriteAsync must park and cancel cleanly.
            NativeChannelLease<byte> filler = channel.Rent(524_288, 3);
            Assert.True(channel.TryWrite(ref filler));

            NativeChannelLease<byte> syncBlocked = channel.Rent(524_288, 4);
            using CancellationTokenSource syncWriteCancel = new(TimeSpan.FromMilliseconds(40));
            Assert.ThrowsAny<OperationCanceledException>(() => channel.Write(ref syncBlocked, syncWriteCancel.Token));

            NativeChannelLease<byte> asyncBlocked = channel.Rent(524_288, 5);
            using CancellationTokenSource asyncWriteCancel = new(TimeSpan.FromMilliseconds(40));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await channel.WriteAsync(asyncBlocked, asyncWriteCancel.Token).ConfigureAwait(true));

            // Both canceled writes returned their 512 KiB buffers to the depot, so trimming releases them immediately.
            nuint trimmed = channel.TrimRetainedMemory();
            Assert.True(trimmed >= 524_288u);

            Assert.True(channel.TryRead(out NativeChannelLease<byte> drained));
            Assert.Equal(3, drained.AsSpan()[0]);
            drained.Dispose();
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void TightBudgetAdmitsSubSuperSlabExtentsAndRejectsOverCeiling()
    {
        NativeMemoryBudget budget = new(4096);
        using (NativeChannel<byte> channel = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free))
        {
            using (NativeChannelLease<byte> small = channel.Rent(512, 9))
            {
                Assert.Equal(9, small.AsSpan()[511]);
            }

            Assert.True(budget.CaptureStatistics().CommittedBytes <= 4096);
            Assert.Throws<NativeMemoryBudgetExceededException>(() => channel.Rent(8192, 1));
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void OverflowReturnPathRecyclesMoreThanReturnRingCapacity()
    {
        NativeMemoryBudget budget = new(8 * 1024 * 1024);
        using (NativeChannel<byte> channel = new(budget, 4, singleWriter: true, singleReader: true, NativeMemoryReturn.Free))
        {
            const int burst = 320;
            NativeChannelLease<byte>[] leases = new NativeChannelLease<byte>[burst];
            for (int i = 0; i < burst; i++)
            {
                leases[i] = channel.Rent(64, (byte)(i & 0x7F));
            }

            foreach (ref readonly NativeChannelLease<byte> lease in leases.AsSpan())
            {
                lease.Dispose();
            }

            nuint trimmed = channel.TrimRetainedMemory();
            Assert.True(trimmed >= 2u * 1024 * 1024);
            Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
        }
    }

    [Theory]
    [InlineData(
        """
        using NativeChannel<byte> ch = new(16);
        System.Threading.Tasks.Task prod = System.Threading.Tasks.Task.Run(() =>
        {
            NativeChannelLease<byte> lease = ch.RentUninitialized(64);
            lease.AsSpan()[0] = 1;
            ch.Write(ref lease);
            ch.Complete();
        });
        System.Threading.Tasks.Task cons = System.Threading.Tasks.Task.Run(() =>
        {
            while (ch.WaitToRead())
            {
                int n = 0;
                while (n < 10 && ch.TryRead(out NativeChannelLease<byte> item))
                {
                    _ = item.AsSpan()[0];
                    item.Dispose();
                    n++;
                }
            }
        });
        System.Threading.Tasks.Task.WaitAll(prod, cons);
        """)]
    [InlineData(
        """
        using NativeChannel<int> ch = new(8);
        NativeChannelLease<int> a = ch.Rent(16, 3);
        if (!ch.TryWrite(ref a))
        {
            a.Dispose();
        }
        using NativeChannelLease<int> localOnly = ch.Rent(8, 1);
        localOnly.Clear();
        """)]
    [InlineData(
        """
        using NativeChannel<int> chA = new(8);
        using NativeChannel<int> chB = new(8);
        _ = chA.WriteAsync(chA.Rent(8, 5));
        NativeChannelLease<int> b = chA.Rent(8, 6);
        chB.Write(ref b);
        if (chB.TryRead(out NativeChannelLease<int> mid))
        {
            _ = chA.WriteAsync(mid);
        }
        """)]
    public async Task ValidNativeChannelPipelinesProduceZeroDiagnostics(string body)
    {
        Assert.Empty(await AnalyzeBodyAsync(body));
    }

    [Theory]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); NativeChannelLease<byte> b = a; a.Dispose(); b.Dispose();", "NAM1021")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); object boxed = a; _ = boxed; a.Dispose();", "NAM1021")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); using (a) { }", "NAM1021")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); ch.Write(ref a); _ = a.AsSpan();", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); _ = ch.WriteAsync(a); a.Clear();", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); a.Dispose(); _ = a.Length;", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); if (ch.TryWrite(ref a)) { _ = a.Length; } else { a.Dispose(); }", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); ch.Write(ref a); ch.Write(ref a);", "NAM1023")]
    [InlineData("using NativeChannel<byte> ch = new(8); using NativeChannelLease<byte> a = ch.Rent(16, 0); _ = ch.WriteAsync(a);", "NAM1023")]
    [InlineData("using NativeChannel<byte> chA = new(8); using NativeChannel<byte> chB = new(8); NativeChannelLease<byte> a = chA.Rent(16, 0); chB.Write(ref a); chA.Write(ref a);", "NAM1023")]
    [InlineData("using NativeChannel<byte> chA = new(8); using NativeChannel<byte> chB = new(8); NativeChannelLease<byte> a = chA.Rent(16, 0); chB.Write(ref a); _ = a.AsSpan();", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> leaked = ch.Rent(16, 0); _ = leaked.Length;", "NAM1025")]
    [InlineData("using NativeChannel<byte> ch = new(8); if (ch.TryRead(out NativeChannelLease<byte> item)) { _ = item.Length; }", "NAM1025")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); _ = ch.TryWrite(ref a);", "NAM1025")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); if (!ch.TryWrite(ref a)) { _ = a.Length; }", "NAM1025")]
    [InlineData("using NativeChannel<byte> ch = new(8); ch.Rent(16, 0);", "NAM1026")]
    [InlineData("using NativeChannel<byte> ch = new(8); ch.TryRead(out NativeChannelLease<byte> item); _ = item.AsSpan();", "NAM1050")]
    [InlineData("using NativeChannel<byte> ch = new(8); if (!ch.TryRead(out NativeChannelLease<byte> item)) { item.Dispose(); } else { item.Dispose(); }", "NAM1022")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); Span<byte> s = a.AsSpan(); ch.Write(ref a); s[0] = 1;", "NAM1051")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); Span<byte> s = a.AsSpan(); _ = ch.WriteAsync(a); s[0] = 1;", "NAM1051")]
    [InlineData("using NativeChannel<byte> ch = new(8); NativeChannelLease<byte> a = ch.Rent(16, 0); Span<byte> s = a.AsSpan(); a.Dispose(); s[0] = 1;", "NAM1051")]
    [InlineData("using NativeChannel<byte> ch = new(8); using NativeChannelLease<byte> a = ch.Rent(16, 0); Span<byte> s = a.AsSpan(); ch.Dispose(); s[0] = 1;", "NAM1051")]
    public async Task InvalidNativeChannelOwnershipShapesAreRejectedAtCompileTime(string body, string expectedDiagnosticId)
    {
        string[] actual = await AnalyzeBodyAsync(body);
        Assert.Contains(expectedDiagnosticId, actual, StringComparer.Ordinal);
    }

    private static async Task<string[]> AnalyzeBodyAsync(string body)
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
        Assert.DoesNotContain(
            diagnostics,
            static d => d.Id.StartsWith("CS", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error);
        return AnalyzerContractTests.NativeDiagnostics(diagnostics);
    }
}
