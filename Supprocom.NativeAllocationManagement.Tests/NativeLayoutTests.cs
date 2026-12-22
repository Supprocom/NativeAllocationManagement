using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeLayoutTests
{
    [Fact]
    public void OffsetsAndByteLengthFollowTypesAlignmentAndEmptyFields()
    {
        NativeLayout layout = new();
        Assert.Equal(0, layout.ByteLength);
        NativeLayoutField<byte> bytes = layout.Add<byte>(3);
        NativeLayoutField<int> integers = layout.Add<int>(2);
        NativeLayoutField<long> empty = layout.Add<long>(0);
        Assert.Equal(16, layout.ByteLength);
        NativeLayoutField<float> floats = layout.Add<float>(4, alignment: 16);
        NativeLayoutField<byte> tail = layout.Add<byte>(1);
        NativeLayoutField<double> last = layout.Add<double>(1);
        Assert.Equal((0, 3), (bytes.Offset, bytes.Length));
        Assert.Equal((4, 2), (integers.Offset, integers.Length));
        Assert.Equal((16, 0), (empty.Offset, empty.Length));
        Assert.Equal((16, 4), (floats.Offset, floats.Length));
        Assert.Equal((32, 1), (tail.Offset, tail.Length));
        Assert.Equal((40, 1), (last.Offset, last.Length));
        Assert.Equal(48, layout.ByteLength);
        Assert.Equal(0, empty.In(new byte[layout.ByteLength]).Length);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(1, -4)]
    [InlineData(1, 2)]
    [InlineData(1, 6)]
    [InlineData(1, 128)]
    public void RefusedArgumentsLeaveTheLayoutUnchanged(int length, int alignment)
    {
        NativeLayout layout = new();
        layout.Add<byte>(3);
        Assert.Throws<ArgumentOutOfRangeException>(() => layout.Add<int>(length, alignment));
        Assert.Equal(3, layout.ByteLength);
        Assert.Equal(4, layout.Add<int>(1).Offset);
    }

    [Fact]
    public void OverflowOfAFieldOrOfTheEndLeavesTheLayoutUnchanged()
    {
        NativeLayout layout = new();
        layout.Add<byte>(3);
        Assert.Throws<OverflowException>(() => layout.Add<long>(int.MaxValue));
        Assert.Throws<OverflowException>(() => layout.Add<byte>(int.MaxValue));
        Assert.Equal(3, layout.ByteLength);
        layout.Add<byte>(int.MaxValue - 3);
        Assert.Throws<OverflowException>(() => layout.Add<byte>(1));
        Assert.Throws<OverflowException>(() => layout.Add<int>(0));
        Assert.Equal(int.MaxValue, layout.ByteLength);
    }

    [Fact]
    public void FieldsDoNotOverlapOverPoolArenaAndArrayBlocks()
    {
        NativeLayout layout = new();
        NativeLayoutField<byte> bytes = layout.Add<byte>(5);
        NativeLayoutField<int> integers = layout.Add<int>(3);
        NativeLayoutField<long> longs = layout.Add<long>(2, alignment: 64);
        NativeLayoutField<float> floats = layout.Add<float>(4, alignment: 16);
        using Pooled<byte> pooled = NativePool<byte>.RentSharedUninitialized(layout.ByteLength);
        WriteAllThenReadAll(pooled.AsSpan(), bytes, integers, longs, floats);
        using NativeArena arena = new();
        ArenaLease<byte> lease = arena.Scratch<byte>(layout.ByteLength, 0);
        WriteAllThenReadAll(lease.AsSpan(), bytes, integers, longs, floats);
        WriteAllThenReadAll(new byte[layout.ByteLength], bytes, integers, longs, floats);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5_000)]
    public void FieldsOnPoolBlocksStartAtTheAskedAlignment(int length)
    {
        NativeLayout layout = new();
        layout.Add<byte>(1);
        NativeLayoutField<int> integers = layout.Add<int>(length, alignment: 32);
        NativeLayoutField<byte> bytes = layout.Add<byte>(1, alignment: 64);
        using Pooled<byte> block = NativePool<byte>.RentSharedUninitialized(layout.ByteLength);
        nint start = block.PointerForTest();
        Assert.Equal(0, start % 64);
        Span<byte> span = block.AsSpan();
        nint integerOffset = Unsafe.ByteOffset(ref MemoryMarshal.GetReference(span),
            ref MemoryMarshal.GetReference(MemoryMarshal.AsBytes(integers.In(span))));
        nint byteOffset = Unsafe.ByteOffset(ref MemoryMarshal.GetReference(span),
            ref MemoryMarshal.GetReference(bytes.In(span)));
        Assert.Equal(0, (start + integerOffset) % 32);
        Assert.Equal(0, (start + byteOffset) % 64);
    }

    [Fact]
    public void ABlockThatIsTooSmallIsRefused()
    {
        NativeLayout layout = new();
        NativeLayoutField<int> integers = layout.Add<int>(2);
        byte[] block = new byte[layout.ByteLength];
        NativeLayoutField<byte> grown = layout.Add<byte>(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = grown.In(block).Length; });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = integers.In(new byte[7].AsSpan()).Length; });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = integers.In((ReadOnlySpan<byte>)new byte[7]).Length; });
    }

    [Fact]
    public void ReadOnlyBlocksGiveReadOnlyFields()
    {
        NativeLayout layout = new();
        layout.Add<byte>(1);
        NativeLayoutField<int> integers = layout.Add<int>(2);
        byte[] block = new byte[layout.ByteLength];
        integers.In(block.AsSpan()).Fill(17);
        ReadOnlySpan<byte> readOnly = block;
        ReadOnlySpan<int> values = integers.In(readOnly);
        Assert.Equal([17, 17], values.ToArray());
    }

    [Fact(Skip = "needs the derived-view rules of 0.3.8")]
    public async Task ASpanFromInUsedAfterItsLeaseEndsIsRejected()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            """
            using System;
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    NativeLayout layout = new();
                    NativeLayoutField<int> integers = layout.Add<int>(4);
                    Pooled<byte> block = NativePool<byte>.RentSharedUninitialized(layout.ByteLength);
                    Span<int> values = integers.In(block.AsSpan());
                    block.Dispose();
                    values[0] = 1;
                }
            }
            """).ConfigureAwait(true);
        Assert.Contains("NAM1051", AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }

    private static void WriteAllThenReadAll(Span<byte> block, NativeLayoutField<byte> bytes, NativeLayoutField<int> integers,
        NativeLayoutField<long> longs, NativeLayoutField<float> floats)
    {
        bytes.In(block).Fill(1);
        integers.In(block).Fill(2);
        longs.In(block).Fill(3);
        floats.In(block).Fill(4);
        Assert.Equal([1, 1, 1, 1, 1], bytes.In(block).ToArray());
        Assert.Equal([2, 2, 2], integers.In(block).ToArray());
        Assert.Equal([3L, 3L], longs.In(block).ToArray());
        Assert.Equal([4f, 4f, 4f, 4f], floats.In(block).ToArray());
    }
}
