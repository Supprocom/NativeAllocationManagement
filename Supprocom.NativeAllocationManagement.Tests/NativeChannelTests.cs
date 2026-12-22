using System.Collections.Immutable;
using System.Runtime.ConstrainedExecution;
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
    public void LargeRentPastFourGibibytesIsAdmittedAtItsFullSize()
    {
        if (IntPtr.Size == sizeof(int))
        {
            return;
        }

        NativeMemoryBudget budget = new(1L << 30);
        using NativeChannel<long> channel = new(budget, 1, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);

        // 600 million longs are 4.8 billion bytes: over the budget, though their low 32 bits are under it.
        Assert.Throws<NativeMemoryBudgetExceededException>(() => channel.RentUninitialized(600_000_000));
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void RentByteLengthPastThe32BitAddressRangeIsRefused()
    {
        Assert.Throws<OverflowException>(() => NativeChannelMemory.ByteLength(0x2000_0001, sizeof(long), pointerSize: 4));
        Assert.Throws<OverflowException>(() => NativeChannelMemory.ByteLength(int.MaxValue, 2, pointerSize: 4));
        Assert.Equal((nuint)4096, NativeChannelMemory.ByteLength(512, sizeof(long), pointerSize: 4));
    }

    [Fact]
    public void RingMetadataIsFinalizedAfterTheAbandonedChannel()
    {
        // The channel's emergency finalizer reads the metadata, and finalizers of one
        // collection are ordered only between critical and ordinary ones.
        Assert.True(typeof(CriticalFinalizerObject).IsAssignableFrom(typeof(NativeChannelMemory.MetaArena)));
    }

    [Fact]
    public void DefaultLeaseAsSpanAndClearThrowWhileDisposeIsNoOp()
    {
        NativeChannelLease<int> empty = default;
        Assert.Equal(0, empty.Length);
        empty.Dispose();
        Assert.Throws<InvalidOperationException>(() => _ = empty.AsSpan().Length);
        Assert.Throws<InvalidOperationException>(() => empty.Clear());
    }

    [Fact]
    public async Task WriteRejectsDefaultAndCrossChannelLeases()
    {
        using NativeChannel<byte> channelA = new(4, NativeMemoryReturn.Free);
        using NativeChannel<byte> channelB = new(4, NativeMemoryReturn.Free);

        NativeChannelLease<byte> defaultLease = default;
        Assert.Throws<InvalidOperationException>(() => channelA.TryWrite(ref defaultLease));
        Assert.Throws<InvalidOperationException>(() => channelA.Write(ref defaultLease));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await channelA.WriteAsync(defaultLease).ConfigureAwait(true));

        using NativeChannelLease<byte> foreign = channelA.Rent(32, 7);
        NativeChannelLease<byte> foreignCopy = foreign;
        Assert.Throws<InvalidOperationException>(() => channelB.TryWrite(ref foreignCopy));
        Assert.Throws<InvalidOperationException>(() => channelB.Write(ref foreignCopy));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await channelB.WriteAsync(foreign).ConfigureAwait(true));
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
    public async Task AWaitStartedWithACanceledTokenLeavesTheWaiterQueueIntact()
    {
        using NativeChannel<byte> channel = new(1, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        NativeChannelLease<byte> filler = channel.Rent(16, 1);
        Assert.True(channel.TryWrite(ref filler));
        NativeChannelLease<byte> first = channel.Rent(16, 2);
        NativeChannelLease<byte> second = channel.Rent(16, 3);
        NativeChannelLease<byte> third = channel.Rent(16, 4);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync().ConfigureAwait(true);

        // The token is canceled between the caller's check and the registration.
        Assert.False(channel.TryPrepareWriteWait(first._pointer, 16, first._cookie, canceled.Token, out ValueTask<bool> canceledWait));
        Assert.False(channel.TryPrepareWriteWait(second._pointer, 16, second._cookie, CancellationToken.None, out ValueTask<bool> secondWait));
        Assert.True(canceledWait.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(canceledWait.AsTask).ConfigureAwait(true);

        // This wait takes the recycled waiter of the canceled one.
        Assert.False(channel.TryPrepareWriteWait(third._pointer, 16, third._cookie, CancellationToken.None, out ValueTask<bool> thirdWait));
        Assert.True(channel.TryRead(out NativeChannelLease<byte> read));
        read.Dispose();

        Assert.True(secondWait.IsCompleted);
        Assert.True(thirdWait.IsCompleted);
    }

    [Fact]
    public async Task ACancellationDuringAWakeLeavesTheWaiterToTheWake()
    {
        using NativeChannel<byte> channel = new(1, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        NativeChannelLease<byte> filler = channel.Rent(16, 1);
        Assert.True(channel.TryWrite(ref filler));
        NativeChannelLease<byte> waiting = channel.Rent(16, 2);
        using CancellationTokenSource cancel = new();
        Assert.False(channel.TryPrepareWriteWait(waiting._pointer, 16, waiting._cookie, cancel.Token, out ValueTask<bool> wait));

        Action completeWake = channel.DetachAsyncWritersForTest();
        await cancel.CancelAsync().ConfigureAwait(true);
        Assert.False(wait.IsCompleted);

        completeWake();
        Assert.True(wait.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(64, NativeMemoryReturn.Free)]
    [InlineData(64, NativeMemoryReturn.Reuse)]
    [InlineData(1048576, NativeMemoryReturn.Free)]
    [InlineData(1048576, NativeMemoryReturn.Reuse)]
    public void ALeaseStaysValidAcrossDisposalOnAnotherThread(int byteSize, NativeMemoryReturn returnPolicy)
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 2, singleWriter: true, singleReader: true, returnPolicy);
        NativeChannelLease<byte> sent = channel.Rent(byteSize, 7);
        Assert.True(channel.TryWrite(ref sent));
        Assert.True(channel.TryRead(out NativeChannelLease<byte> held));

        Thread closer = new(channel.Dispose);
        closer.Start();
        closer.Join();

        Assert.True(budget.CaptureStatistics().CommittedBytes >= byteSize);
        Assert.Equal(7, held.AsSpan()[byteSize - 1]);
        held.AsSpan()[0] = 9;
        Assert.Equal(9, held.AsSpan()[0]);
        held.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    // A held 64-byte lease shares the slab of the other small buffers: a buffer
    // accepted twice would free the slab under it, one never accepted would
    // keep bytes committed after it is disposed.
    [Theory]
    [InlineData(4, 0, 0)]
    [InlineData(4, 0, 2)]
    [InlineData(4, 0, 4)]
    [InlineData(4, 3, 4)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 2, 1)]
    public void ItemsQueuedInASingleReaderRingAreReturnedByDisposal(int capacity, int readFirst, int queued)
    {
        NativeMemoryBudget budget = new(64 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, capacity, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> sentinel = channel.Rent(64, 1);
        for (int i = 0; i < readFirst; i++)
        {
            NativeChannelLease<byte> sent = channel.Rent(64, 2);
            Assert.True(channel.TryWrite(ref sent));
            Assert.True(channel.TryRead(out NativeChannelLease<byte> read));
            read.Dispose();
        }

        for (int i = 0; i < queued; i++)
        {
            NativeChannelLease<byte> sent = channel.Rent(i % 2 == 0 ? 64 : 1048576, 3);
            Assert.True(channel.TryWrite(ref sent));
        }

        channel.Dispose();
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        sentinel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void AReaderThatFinishedBeforeDisposalKeepsItsItem()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 2, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> sentinel = channel.Rent(64, 1);
        NativeChannelLease<byte> first = channel.Rent(1048576, 2);
        NativeChannelLease<byte> second = channel.Rent(64, 3);
        Assert.True(channel.TryWrite(ref first));
        Assert.True(channel.TryWrite(ref second));
        Assert.True(channel.TryRead(out NativeChannelLease<byte> held));

        channel.Dispose();
        Assert.Equal(2, held.AsSpan()[1048575]);
        held.Dispose();
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        sentinel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void AReaderOvertakenByDisposalGivesItsItemToTheDrain()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 2, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> sentinel = channel.Rent(64, 1);
        NativeChannelLease<byte> sent = channel.Rent(64, 2);
        Assert.True(channel.TryWrite(ref sent));

        channel.Dispose();
        channel.AdvanceReaderForTest();
        Assert.False(channel.KeepsReadItemForTest(0));
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        sentinel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void ASlotRefilledWhileTheDrainCopiesItIsTakenOnce()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 1, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> sentinel = channel.Rent(64, 1);
        NativeChannelLease<byte> first = channel.Rent(64, 2);
        NativeChannelLease<byte> held = first;
        NativeChannelLease<byte> second = channel.Rent(64, 3);
        Assert.True(channel.TryWrite(ref first));
        channel.DrainCopiedForTest = () =>
        {
            channel.AdvanceReaderForTest();
            channel.PublishSingleForTest(second);
        };

        channel.Dispose();
        Assert.True(channel.KeepsReadItemForTest(0));
        Assert.Equal(2, held.AsSpan()[63]);
        held.Dispose();
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        sentinel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void AnItemPublishedIntoASingleReaderRingAfterDisposalIsReturnedByItsWriter()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 2, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        NativeChannelLease<byte> sentinel = channel.Rent(64, 1);
        NativeChannelLease<byte> late = channel.Rent(64, 2);

        channel.Dispose();
        channel.PublishSingleForTest(late);
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
        sentinel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void ItemsQueuedInAMultiReaderRingAreReturnedByDisposal()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 4, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        foreach (int length in (ReadOnlySpan<int>)[0, 64, 1048576])
        {
            NativeChannelLease<byte> lease = channel.Rent(length, 1);
            Assert.True(channel.TryWrite(ref lease));
        }

        channel.Dispose();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void AnItemPublishedAfterDisposalIsReturnedByItsWriter()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        using NativeChannel<byte> channel = new(budget, 2, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        NativeChannelLease<byte> lease = channel.Rent(64, 1);
        Action publish = channel.ClaimWriteForTest(lease);

        channel.Dispose();
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);

        publish();
        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [Fact]
    public void AnAbandonedDisposedChannelWithALiveLeaseIsFinalized()
    {
        NativeMemoryBudget budget = new(16 * 1024 * 1024);
        DisposeWithALiveLease(budget);
        for (int attempt = 0; attempt < 8 && budget.CaptureStatistics().CommittedBytes != 0; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.Equal(0, budget.CaptureStatistics().CommittedBytes);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000", Justification = "The test drops a lease that is never disposed.")]
    private static void DisposeWithALiveLease(NativeMemoryBudget budget)
    {
        NativeChannel<byte> channel = new(budget, 2, singleWriter: true, singleReader: true, NativeMemoryReturn.Free);
        _ = channel.Rent(64, 1);
        channel.Dispose();
        Assert.True(budget.CaptureStatistics().CommittedBytes > 0);
    }

    [Fact]
    public async Task AWriteClaimedBeforeCompletionIsDeliveredBeforeTheChannelReportsFinished()
    {
        using NativeChannel<byte> channel = new(4, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        NativeChannelLease<byte> claimed = channel.Rent(16, 1);
        NativeChannelLease<byte> later = channel.Rent(16, 2);
        Action publish = channel.ClaimWriteForTest(claimed);
        Assert.True(channel.TryWrite(ref later));
        Assert.True(channel.TryComplete());

        ValueTask<bool> wait = channel.WaitToReadAsync();
        Assert.False(wait.IsCompleted);
        publish();
        Assert.True(await wait.ConfigureAwait(true));

        Assert.True(channel.TryRead(out NativeChannelLease<byte> first));
        Assert.Equal(1, first.AsSpan()[0]);
        first.Dispose();
        Assert.True(channel.TryRead(out NativeChannelLease<byte> second));
        Assert.Equal(2, second.AsSpan()[0]);
        second.Dispose();
        Assert.False(await channel.WaitToReadAsync().ConfigureAwait(true));
    }

    [Fact]
    public void AMultiRingRefusesAWriteAfterCompletionAndCompletesOnce()
    {
        using NativeChannel<byte> channel = new(4, singleWriter: false, singleReader: false, NativeMemoryReturn.Free);
        Assert.True(channel.TryComplete());
        Assert.False(channel.TryComplete());
        Assert.True(channel.IsCompleted);

        NativeChannelLease<byte> lease = channel.Rent(16, 3);
        Assert.False(channel.TryWrite(ref lease));
        Assert.Equal(16, lease.Length);
        Assert.Equal(3, lease.AsSpan()[15]);
        lease.Dispose();
        Assert.False(channel.WaitToRead());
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
        using NativeChannel<int> ch = new(8);
        _ = ch.WriteAsync(ch.Rent(8, 5));
        NativeChannelLease<int> b = ch.Rent(8, 6);
        _ = ch.WriteAsync(b);
        """)]
    [InlineData(
        """
        using NativeChannel<int> ch = new(8);
        NativeChannelLease<int> a = ch.Rent(8, 5);
        _ = ch.WriteAsync(cancellationToken: default, lease: a);
        """)]
    [InlineData(
        """
        using NativeChannel<int> ch = new(8);
        NativeChannelLease<int> a = ch.Rent(8, 5);
        if (!ch.TryWrite(lease: ref a)) { a.Dispose(); }
        NativeChannelLease<int> b = ch.Rent(8, 6);
        ch.Write(cancellationToken: default, lease: ref b);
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
    [InlineData("using NativeChannel<byte> chA = new(8); using NativeChannel<byte> chB = new(8); NativeChannelLease<byte> a = chA.Rent(16, 0); chB.Write(ref a);", "NAM1023")]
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
