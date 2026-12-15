using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static class P1FloorDecompositionBenchmark
{
    private static long s_sink;
    private static volatile int s_padSeed = 23;

    private const int NoopRingMask = 127;
    private static readonly byte[][] s_staticByteRing64 = CreateManagedRing(64);
    private static readonly byte[][] s_staticByteRing4096 = CreateManagedRing(4096);
    private static readonly nint[] s_noopNativeRing = CreateNativeRing(4096);

    private static byte[][] CreateManagedRing(int bytes)
    {
        byte[][] ring = new byte[NoopRingMask + 1][];
        foreach (ref byte[] slot in ring.AsSpan())
        {
            slot = new byte[bytes];
        }

        return ring;
    }

    private static unsafe nint[] CreateNativeRing(nuint bytes)
    {
        nint[] ring = new nint[NoopRingMask + 1];
        foreach (ref nint slot in ring.AsSpan())
        {
            void* ptr = NativeMemory.AlignedAlloc(bytes, 64);
            NativeMemory.Clear(ptr, bytes);
            slot = (nint)ptr;
        }

        return ring;
    }

    private interface ILayoutPad
    {
        static abstract int Pad(int x);
    }

    private readonly struct L0 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => x; }
    private readonly struct L1 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => (x ^ 0x5A) + 3; }
    private readonly struct L2 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => (int)BitOperations.RotateLeft((uint)x, 5) ^ 11; }
    private readonly struct L3 : ILayoutPad { [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int Pad(int x) => ((x * 7 + 13) ^ (x >> 3)) + (x & 31); }

    private enum Variant
    {
        A_NewArray_ByteRef = 0,
        B_NewArray_Struct16 = 1,
        C_Noop_Struct16 = 2,
        D_Noop_StaticByteRef = 3,
    }

    // 16-byte struct wrapping managed byte[] reference + int length (8B ref + 4B len + 4B pad = 16B on 64-bit).
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct ManagedStruct16
    {
        internal readonly byte[] Buffer;
        internal readonly int Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ManagedStruct16(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }
    }

    // 16-byte struct matching Step A's NativeHandoffFloor<byte> (8B nint + 4B len + 4B pad = 16B on 64-bit) with noop allocator.
    [StructLayout(LayoutKind.Sequential)]
    private readonly unsafe struct NativeNoopStruct16
    {
        private readonly nint _pointer;
        private readonly int _length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NativeNoopStruct16(nint pointer, int length)
        {
            _pointer = pointer;
            _length = length;
        }

        internal int Length
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Span<byte> AsSpan() => new((void*)_pointer, _length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NativeNoopStruct16 CreateUninitialized(int index, int length)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            return length == 0 ? default : new NativeNoopStruct16(s_noopNativeRing[index & NoopRingMask], length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static NativeNoopStruct16 Create(int index, int length, byte value)
        {
            NativeNoopStruct16 handoff = CreateUninitialized(index, length);
            if (length != 0)
            {
                handoff.AsSpan().Fill(value);
            }

            return handoff;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Release()
        {
            if (_pointer != 0)
            {
                // Noop floor: matches f72b2e3 Release() check with 0 release instructions.
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DecompSample(
        double WallNs,
        double CpuNs,
        double UserNs,
        double SysNs,
        double ManagedBytes,
        double ProducerWaitsPerOp,
        double ConsumerWaitsPerOp,
        double LockContentionsPerOp,
        double PoolItemsPerOp,
        double Gen0PerOp,
        int PoolThreads);

    private static long s_producerWaits;
    private static long s_consumerWaits;

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        args = args[1..];
        string warmupMode = ReadOpt(args, "--warmup") ?? "step-a";
        int round = ReadOpt(args, "--round") is string r ? int.Parse(r, CultureInfo.InvariantCulture) : 1;
        int samples = ReadOpt(args, "--samples") is string sm ? int.Parse(sm, CultureInfo.InvariantCulture) : 8;

        int bSize = Unsafe.SizeOf<ManagedStruct16>();
        int cSize = Unsafe.SizeOf<NativeNoopStruct16>();
        int refSize = Unsafe.SizeOf<byte[]>();
        if (bSize != 16 || cSize != 16)
        {
            throw new InvalidOperationException($"Expected 16-byte structs, got ManagedStruct16={bSize}, NativeNoopStruct16={cSize}.");
        }

        if (string.Equals(warmupMode, "fixed-pgo", StringComparison.OrdinalIgnoreCase))
        {
            await PreJitFixedPgoAsync().ConfigureAwait(false);
        }
        else if (string.Equals(warmupMode, "tier1-pgo", StringComparison.OrdinalIgnoreCase))
        {
            await PreJitTier1PgoAsync().ConfigureAwait(false);
        }
        else
        {
            await PreJitStepAAsync().ConfigureAwait(false);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"# P1 Floor Decomposition UTC={DateTimeOffset.UtcNow:O} Round={round} Warmup={warmupMode} Samples={samples} RefBytes={refSize} ManagedStructBytes={bSize} NativeStructBytes={cSize} Processors={Environment.ProcessorCount} Load=\"{ReadLoadAvg()}\""));

        (int Size, bool Touched)[] cells = round == 1
            ? [(64, false), (4096, false), (64, true), (4096, true)]
            : [(4096, true), (64, true), (4096, false), (64, false)];

        foreach ((int size, bool touched) in cells)
        {
            await RunCellAsync(round, warmupMode, size, touched, samples).ConfigureAwait(false);
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"DECOMP_DONE|Round={round}|Warmup={warmupMode}|EndLoad=\"{ReadLoadAvg()}\"|Sink={s_sink}"));
        return s_sink == long.MinValue ? 1 : 0;
    }

    // Exact reproduction of f72b2e3 PreJitAsync (36 x 16 ops per layout with no 100ms delay).
    private static async Task PreJitStepAAsync()
    {
        for (int layout = 0; layout < 4; layout++)
        {
            for (int i = 0; i < 36; i++)
            {
                bool touched = (i & 1) != 0;
                await DispatchAsync(Variant.A_NewArray_ByteRef, layout, 64, touched, 16).ConfigureAwait(false);
                await DispatchAsync(Variant.B_NewArray_Struct16, layout, 64, touched, 16).ConfigureAwait(false);
                await DispatchAsync(Variant.C_Noop_Struct16, layout, 64, touched, 16).ConfigureAwait(false);
                await DispatchAsync(Variant.D_Noop_StaticByteRef, layout, 64, touched, 16).ConfigureAwait(false);
            }
        }
    }

    // Two-phase warmup sleeping past CoreCLR's 100ms CallCountingDelayMs so all 4 variants' async MoveNext()
    // and generic BoundedChannel<T> methods receive >= 48 counted calls after call counting activates.
    private static async Task PreJitTier1PgoAsync()
    {
        for (int pass = 0; pass < 3; pass++)
        {
            for (int layout = 0; layout < 4; layout++)
            {
                for (int i = 0; i < 48; i++)
                {
                    bool touched = (i & 1) != 0;
                    int size = (i & 2) == 0 ? 64 : 4096;
                    await DispatchAsync(Variant.A_NewArray_ByteRef, layout, size, touched, 32).ConfigureAwait(false);
                    await DispatchAsync(Variant.B_NewArray_Struct16, layout, size, touched, 32).ConfigureAwait(false);
                    await DispatchAsync(Variant.C_Noop_Struct16, layout, size, touched, 32).ConfigureAwait(false);
                    await DispatchAsync(Variant.D_Noop_StaticByteRef, layout, size, touched, 32).ConfigureAwait(false);
                }
            }

            await Task.Delay(150).ConfigureAwait(false);
        }
    }

    // Complete 4-epoch Dynamic-PGO warmup using ops=256 (> 64 channel capacity so full/empty interactors
    // also execute) separated by 130ms delays so Tier-0 -> Tier-0 Instrumented -> Tier-1 PGO background
    // compilations all finish before Cell #1 begins.
    private static async Task PreJitFixedPgoAsync()
    {
        for (int epoch = 0; epoch < 4; epoch++)
        {
            int calls = epoch == 0 ? 8 : 40;
            for (int layout = 0; layout < 4; layout++)
            {
                for (int i = 0; i < calls; i++)
                {
                    bool touched = (i & 1) != 0;
                    int size = (i & 2) == 0 ? 64 : 4096;
                    await DispatchAsync(Variant.A_NewArray_ByteRef, layout, size, touched, 256).ConfigureAwait(false);
                    await DispatchAsync(Variant.B_NewArray_Struct16, layout, size, touched, 256).ConfigureAwait(false);
                    await DispatchAsync(Variant.C_Noop_Struct16, layout, size, touched, 256).ConfigureAwait(false);
                    await DispatchAsync(Variant.D_Noop_StaticByteRef, layout, size, touched, 256).ConfigureAwait(false);
                }
            }

            await Task.Delay(130).ConfigureAwait(false);
        }
    }

    private static int OpsForCell(int size, bool touched) =>
        touched && size == 4096 ? 120_000 : 160_000;

    private static async Task RunCellAsync(int round, string warmupMode, int size, bool touched, int samples)
    {
        int ops = OpsForCell(size, touched);
        int warmOps = Math.Max(64, ops / 4);

        for (int w = 0; w < 8; w++)
        {
            int layout = w & 3;
            _ = await MeasureOnceAsync(Variant.A_NewArray_ByteRef, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasureOnceAsync(Variant.B_NewArray_Struct16, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasureOnceAsync(Variant.C_Noop_Struct16, layout, size, touched, warmOps).ConfigureAwait(false);
            _ = await MeasureOnceAsync(Variant.D_Noop_StaticByteRef, layout, size, touched, warmOps).ConfigureAwait(false);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        string loadStart = ReadLoadAvg();
        DecompSample[][] results =
        [
            new DecompSample[samples],
            new DecompSample[samples],
            new DecompSample[samples],
            new DecompSample[samples],
        ];

        for (int s = 0; s < samples; s++)
        {
            int layout = s & 3;
            for (int step = 0; step < 4; step++)
            {
                Variant v = (Variant)((s + step) & 3);
                results[(int)v][s] = await MeasureOnceAsync(v, layout, size, touched, ops).ConfigureAwait(false);
            }
        }

        string loadEnd = ReadLoadAvg();

        for (int vi = 0; vi < 4; vi++)
        {
            Variant v = (Variant)vi;
            DecompSample[] arr = results[vi];
            double[] walls = [.. arr.Select(static x => x.WallNs)];
            double[] cpus = [.. arr.Select(static x => x.CpuNs)];
            double medWall = Median(walls);
            double minWall = walls.Min();
            double iqrWall = Iqr(walls);
            double medCpu = Median(cpus);
            double minCpu = cpus.Min();
            double iqrCpu = Iqr(cpus);
            double medProdWaits = Median([.. arr.Select(static x => x.ProducerWaitsPerOp)]);
            double medConsWaits = Median([.. arr.Select(static x => x.ConsumerWaitsPerOp)]);
            double medLockCont = Median([.. arr.Select(static x => x.LockContentionsPerOp)]);
            double medPoolItems = Median([.. arr.Select(static x => x.PoolItemsPerOp)]);
            double medGen0 = Median([.. arr.Select(static x => x.Gen0PerOp)]);
            double medManagedB = Median([.. arr.Select(static x => x.ManagedBytes)]);
            int poolThreads = arr[^1].PoolThreads;

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"DECOMP|Round={round}|Warmup={warmupMode}|Size={size}|Touch={(touched ? 1 : 0)}|Var={v}"
                + $"|WallMed={medWall:F1}(min={minWall:F1},iqr={iqrWall:F1})"
                + $"|CpuMed={medCpu:F1}(min={minCpu:F1},iqr={iqrCpu:F1})"
                + $"|ProdWaits={medProdWaits:F4}|ConsWaits={medConsWaits:F4}|PoolItems={medPoolItems:F4}|LockCont={medLockCont:F4}|Gen0={medGen0:F6}|ManagedB={medManagedB:F2}|PoolThreads={poolThreads}|Load=\"{loadStart}->{loadEnd}\""));
        }
    }

    private static async Task<DecompSample> MeasureOnceAsync(Variant variant, int layout, int size, bool touched, int ops)
    {
        s_producerWaits = 0;
        s_consumerWaits = 0;
        long contentions0 = Monitor.LockContentionCount;
        long poolItems0 = ThreadPool.CompletedWorkItemCount;
        int gen0_0 = GC.CollectionCount(0);
        long gc0 = GC.GetTotalAllocatedBytes(precise: true);
        var cpu0 = Environment.CpuUsage;
        long t0 = Stopwatch.GetTimestamp();

        await DispatchAsync(variant, layout, size, touched, ops).ConfigureAwait(false);

        double wallNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / ops;
        var cpu1 = Environment.CpuUsage;
        long gc1 = GC.GetTotalAllocatedBytes(precise: true);
        int gen0_1 = GC.CollectionCount(0);
        long poolItems1 = ThreadPool.CompletedWorkItemCount;
        long contentions1 = Monitor.LockContentionCount;

        double userNs = (cpu1.UserTime - cpu0.UserTime).TotalNanoseconds / ops;
        double sysNs = (cpu1.PrivilegedTime - cpu0.PrivilegedTime).TotalNanoseconds / ops;

        return new DecompSample(
            WallNs: wallNs,
            CpuNs: userNs + sysNs,
            UserNs: userNs,
            SysNs: sysNs,
            ManagedBytes: Math.Max(0, gc1 - gc0) / (double)ops,
            ProducerWaitsPerOp: (double)s_producerWaits / ops,
            ConsumerWaitsPerOp: (double)s_consumerWaits / ops,
            LockContentionsPerOp: (double)(contentions1 - contentions0) / ops,
            PoolItemsPerOp: (double)(poolItems1 - poolItems0) / ops,
            Gen0PerOp: (double)(gen0_1 - gen0_0) / ops,
            PoolThreads: ThreadPool.ThreadCount);
    }

    private static Task DispatchAsync(Variant variant, int layout, int size, bool touched, int ops) =>
        layout switch
        {
            0 => ExecuteAsync<L0>(variant, size, touched, ops),
            1 => ExecuteAsync<L1>(variant, size, touched, ops),
            2 => ExecuteAsync<L2>(variant, size, touched, ops),
            _ => ExecuteAsync<L3>(variant, size, touched, ops),
        };

    private static ValueTask CountedWriteAsync<TItem>(ChannelWriter<TItem> writer, TItem item)
    {
        ValueTask write = writer.WriteAsync(item);
        if (!write.IsCompleted)
        {
            s_producerWaits++;
        }

        return write;
    }

    private static ValueTask<bool> CountedWaitAsync<TItem>(ChannelReader<TItem> reader)
    {
        ValueTask<bool> wait = reader.WaitToReadAsync();
        if (!wait.IsCompleted)
        {
            s_consumerWaits++;
        }

        return wait;
    }

    private static BoundedChannelOptions ChannelOpts() => new(64)
    {
        SingleWriter = true,
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    };

    private static async Task ExecuteAsync<TPad>(Variant variant, int size, bool touched, int ops)
        where TPad : struct, ILayoutPad
    {
        int pad = TPad.Pad(s_padSeed);
        Interlocked.Add(ref s_sink, pad);

        switch (variant)
        {
            case Variant.A_NewArray_ByteRef:
                {
                    Channel<byte[]> bch = Channel.CreateBounded<byte[]>(ChannelOpts());
                    ChannelWriter<byte[]> bw = bch.Writer;
                    ChannelReader<byte[]> br = bch.Reader;
                    Task bprod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }
                            await CountedWriteAsync(bw, buf).ConfigureAwait(false);
                        }
                        bw.Complete();
                    });
                    Task bcons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(br).ConfigureAwait(false))
                        {
                            while (br.TryRead(out byte[]? buf))
                            {
                                sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(bprod, bcons).ConfigureAwait(false);
                    return;
                }

            case Variant.B_NewArray_Struct16:
                {
                    Channel<ManagedStruct16> ch = Channel.CreateBounded<ManagedStruct16>(ChannelOpts());
                    ChannelWriter<ManagedStruct16> w = ch.Writer;
                    ChannelReader<ManagedStruct16> r = ch.Reader;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = new byte[size];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }
                            ManagedStruct16 item = new(buf, size);
                            await CountedWriteAsync(w, item).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out ManagedStruct16 item))
                            {
                                sum += touched ? ChecksumAllBytes(item.Buffer.AsSpan(0, item.Length)) : item.Length;
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }

            case Variant.C_Noop_Struct16:
                {
                    Channel<NativeNoopStruct16> ch = Channel.CreateBounded<NativeNoopStruct16>(ChannelOpts());
                    ChannelWriter<NativeNoopStruct16> w = ch.Writer;
                    ChannelReader<NativeNoopStruct16> r = ch.Reader;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            NativeNoopStruct16 item = touched
                                ? NativeNoopStruct16.Create(i, size, (byte)((i + p) & 0x7F))
                                : NativeNoopStruct16.CreateUninitialized(i, size);
                            await CountedWriteAsync(w, item).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out NativeNoopStruct16 item))
                            {
                                sum += touched ? ChecksumAllBytes(item.AsSpan()) : item.Length;
                                item.Release();
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }

            case Variant.D_Noop_StaticByteRef:
                {
                    Channel<byte[]> ch = Channel.CreateBounded<byte[]>(ChannelOpts());
                    ChannelWriter<byte[]> w = ch.Writer;
                    ChannelReader<byte[]> r = ch.Reader;
                    byte[][] staticRing = size <= 64 ? s_staticByteRing64 : s_staticByteRing4096;
                    Task prod = Task.Run(async () =>
                    {
                        int p = TPad.Pad(size);
                        for (int i = 0; i < ops; i++)
                        {
                            byte[] buf = staticRing[i & NoopRingMask];
                            if (touched)
                            {
                                buf.AsSpan(0, size).Fill((byte)((i + p) & 0x7F));
                            }
                            await CountedWriteAsync(w, buf).ConfigureAwait(false);
                        }
                        w.Complete();
                    });
                    Task cons = Task.Run(async () =>
                    {
                        long sum = 0;
                        while (await CountedWaitAsync(r).ConfigureAwait(false))
                        {
                            while (r.TryRead(out byte[]? buf))
                            {
                                sum += touched ? ChecksumAllBytes(buf.AsSpan(0, size)) : buf.Length;
                            }
                        }
                        Interlocked.Add(ref s_sink, sum);
                    });
                    await Task.WhenAll(prod, cons).ConfigureAwait(false);
                    return;
                }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ChecksumAllBytes(ReadOnlySpan<byte> span)
    {
        ref byte r0 = ref MemoryMarshal.GetReference(span);
        nint len = span.Length;
        if (Vector.IsHardwareAccelerated)
        {
            int step = Vector<byte>.Count;
            if (len == step * 2)
            {
                Vector<ulong> v = Unsafe.ReadUnaligned<Vector<ulong>>(ref r0)
                    + Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, step));
                return (long)Vector.Sum(v);
            }

            if (len >= step)
            {
                nint idx = 0;
                Vector<ulong> vsum0 = Vector<ulong>.Zero;
                Vector<ulong> vsum1 = Vector<ulong>.Zero;
                int step4 = step * 4;
                for (; idx <= len - step4; idx += step4)
                {
                    Vector<ulong> a = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx));
                    Vector<ulong> b = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + step));
                    Vector<ulong> c = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + (step * 2)));
                    Vector<ulong> d = Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx + (step * 3)));
                    vsum0 += a + c;
                    vsum1 += b + d;
                }

                Vector<ulong> vsum = vsum0 + vsum1;
                for (; idx <= len - step; idx += step)
                {
                    vsum += Unsafe.ReadUnaligned<Vector<ulong>>(ref Unsafe.Add(ref r0, idx));
                }

                long vecAcc = (long)Vector.Sum(vsum);
                for (; idx < len; idx++)
                {
                    vecAcc += Unsafe.Add(ref r0, idx);
                }

                return vecAcc;
            }
        }

        long acc = 0;
        for (nint i = 0; i < len; i++)
        {
            acc += Unsafe.Add(ref r0, i);
        }

        return acc;
    }

    private static string? ReadOpt(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static double Median(ReadOnlySpan<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }

    private static double Iqr(ReadOnlySpan<double> values)
    {
        double[] sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted[(3 * sorted.Length) / 4] - sorted[sorted.Length / 4];
    }

    private static string ReadLoadAvg() =>
        OperatingSystem.IsLinux() && File.Exists("/proc/loadavg") ? File.ReadAllText("/proc/loadavg").Trim() : "n/a";
}
