#pragma warning disable CA1031, CA1051, CA1303, CA1812, CA2000, CA5394, HLQ005, HLQ012, HLQ013
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Supprocom.NativeAllocationManagement.Performance;

internal static unsafe class SharedRingBenchmark
{
    private const int RingCapacityBytes = 16 << 20; // 16 MiB ring per direction

    internal sealed record SampleResult(
        string Transport,
        int MessageBytes,
        int LatencyMessages,
        int ThroughputMessages,
        double OneWayP50Us,
        double OneWayP99Us,
        double OneWayP999Us,
        double ThroughputMiBPerSec,
        double ThroughputMsgsPerSec,
        double ThroughputWallMs,
        double ParentCpuMs,
        long Checksum,
        string LoadAfter);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static void SpinPoll(ref int spins, ref SpinWait sw)
    {
        if (++spins <= 512)
        {
            Thread.SpinWait(4);
        }
        else
        {
            sw.SpinOnce(sleep1Threshold: -1);
        }
    }

    // After a failed run the child can still be attached; its ring stays rather than hide the failure.
    private static void DeleteRingIfFree(string name)
    {
        try
        {
            _ = NativeSharedRing.Delete(name);
        }
        catch (IOException)
        {
        }
    }

    // Lightweight two-process test helper used by NativeSharedRingTests for cross-process & crash-detection tests.
    internal static int RunTestPeer(string[] args)
    {
        // Usage: --shared-ring-test-peer <ringName> <mode:consume-and-crash|consume-clean> <count>
        string ringName = args[1];
        string peerMode = args[2];
        int expectedCount = int.Parse(args[3], CultureInfo.InvariantCulture);

        NativeSharedRing ring = NativeSharedRing.Open(ringName);
        long sum = 0;
        int received = 0;
        SpinWait spinner = default;
        while (received < expectedCount)
        {
            if (ring.TryRead(out ReadOnlySpan<byte> msg))
            {
                sum += BinaryPrimitives.ReadInt32LittleEndian(msg);
                received++;
                spinner.Reset();
            }
            else
            {
                spinner.SpinOnce();
            }
        }

        // Flush final read cursor via one more TryRead before exit/crash so parent sees exact state.
        _ = ring.TryRead(out _);
        Console.WriteLine($"OK:{received}:{sum}");
        Console.Out.Flush();

        if (string.Equals(peerMode, "consume-and-crash", StringComparison.Ordinal))
        {
            // Simulate hard peer crash without calling ring.Dispose()!
            Process.GetCurrentProcess().Kill();
        }

        ring.Dispose();
        return 0;
    }

    internal static int RunChildProcess(string[] args)
    {
        string transport = args[1];
        int msgBytes = int.Parse(args[2], CultureInfo.InvariantCulture);
        int warmupCount = int.Parse(args[3], CultureInfo.InvariantCulture);
        int latencyCount = int.Parse(args[4], CultureInfo.InvariantCulture);
        int throughputCount = int.Parse(args[5], CultureInfo.InvariantCulture);
        string epA = args[6];
        string epB = args.Length > 7 ? args[7] : string.Empty;

        byte[] buf = ArrayPool<byte>.Shared.Rent(msgBytes);
        try
        {
            if (string.Equals(transport, "NativeSharedRing", StringComparison.Ordinal))
            {
                using NativeSharedRing rx = NativeSharedRing.Open(epA);
                using NativeSharedRing tx = NativeSharedRing.Create(epB, RingCapacityBytes);
                Console.WriteLine("READY");
                Console.Out.Flush();

                // Warmup + Latency ping-pong echo
                int totalPingPong = warmupCount + latencyCount;
                for (int i = 0; i < totalPingPong; i++)
                {
                    int spins = 0;
                    SpinWait sw = default;
                    while (true)
                    {
                        if (rx.TryRead(out ReadOnlySpan<byte> msg))
                        {
                            tx.Write(msg);
                            break;
                        }

                        SpinPoll(ref spins, ref sw);
                    }
                }

                // Unidirectional throughput sink + final 8-byte checksum ack
                long checksum = 0;
                for (int i = 0; i < throughputCount; i++)
                {
                    int spins = 0;
                    SpinWait sw = default;
                    while (true)
                    {
                        if (rx.TryRead(out ReadOnlySpan<byte> msg))
                        {
                            checksum += BinaryPrimitives.ReadInt64LittleEndian(msg);
                            break;
                        }

                        SpinPoll(ref spins, ref sw);
                    }
                }

                _ = rx.TryRead(out _); // Commit final ReadPos
                Span<byte> ack = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(ack, checksum);
                tx.Write(ack);

                // Wait until parent consumes ack before disposing tx
                SpinWait drain = default;
                while (Console.In.ReadLine() is null)
                {
                    drain.SpinOnce();
                    break;
                }

                return 0;
            }

            if (string.Equals(transport, "AnonymousPipe", StringComparison.Ordinal))
            {
                using AnonymousPipeClientStream rx = new(PipeDirection.In, epA);
                using AnonymousPipeClientStream tx = new(PipeDirection.Out, epB);
                RunStreamChild(rx, tx, buf.AsSpan(0, msgBytes), warmupCount + latencyCount, throughputCount);
                return 0;
            }

            if (string.Equals(transport, "NamedPipe", StringComparison.Ordinal))
            {
                using NamedPipeClientStream pipe = new(".", epA, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(10_000);
                RunStreamChild(pipe, pipe, buf.AsSpan(0, msgBytes), warmupCount + latencyCount, throughputCount);
                return 0;
            }

            if (string.Equals(transport, "UnixDomainSocket", StringComparison.Ordinal))
            {
                using Socket sock = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                sock.Connect(new UnixDomainSocketEndPoint(epA));
                RunSocketChild(sock, buf.AsSpan(0, msgBytes), warmupCount + latencyCount, throughputCount);
                return 0;
            }

            if (string.Equals(transport, "LoopbackTcp", StringComparison.Ordinal))
            {
                int port = int.Parse(epA, CultureInfo.InvariantCulture);
                using Socket sock = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                sock.Connect(new IPEndPoint(IPAddress.Loopback, port));
                RunSocketChild(sock, buf.AsSpan(0, msgBytes), warmupCount + latencyCount, throughputCount);
                return 0;
            }

            throw new ArgumentOutOfRangeException(nameof(args), transport, "Unknown transport.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static void RunStreamChild(Stream rx, Stream tx, Span<byte> msgBuf, int pingPongCount, int throughputCount)
    {
        for (int i = 0; i < pingPongCount; i++)
        {
            rx.ReadExactly(msgBuf);
            tx.Write(msgBuf);
        }

        long checksum = 0;
        for (int i = 0; i < throughputCount; i++)
        {
            rx.ReadExactly(msgBuf);
            checksum += BinaryPrimitives.ReadInt64LittleEndian(msgBuf);
        }

        Span<byte> ack = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(ack, checksum);
        tx.Write(ack);
        tx.Flush();
    }

    private static void RunSocketChild(Socket sock, Span<byte> msgBuf, int pingPongCount, int throughputCount)
    {
        for (int i = 0; i < pingPongCount; i++)
        {
            ReceiveExactly(sock, msgBuf);
            SendAll(sock, msgBuf);
        }

        long checksum = 0;
        for (int i = 0; i < throughputCount; i++)
        {
            ReceiveExactly(sock, msgBuf);
            checksum += BinaryPrimitives.ReadInt64LittleEndian(msgBuf);
        }

        Span<byte> ack = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(ack, checksum);
        SendAll(sock, ack);
    }

    private static void ReceiveExactly(Socket sock, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = sock.Receive(dst.Slice(total));
            if (n <= 0)
            {
                throw new EndOfStreamException("Peer socket closed prematurely.");
            }

            total += n;
        }
    }

    private static void SendAll(Socket sock, ReadOnlySpan<byte> src)
    {
        int total = 0;
        while (total < src.Length)
        {
            int n = sock.Send(src.Slice(total));
            if (n <= 0)
            {
                throw new IOException("Socket Send returned 0.");
            }

            total += n;
        }
    }

    internal static int Run(string[] args)
    {
        int rounds = 5;
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            if (string.Equals(args[i], "--rounds", StringComparison.Ordinal))
            {
                rounds = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        string dllPath = typeof(SharedRingBenchmark).Assembly.Location;
        Console.WriteLine($"# Two-Process Shared Memory (NativeSharedRing) IPC Benchmark Gate (Rounds={rounds})");
        Console.WriteLine($"# TimestampUtc={DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"# InitialLoadAvg={ReadLoadAvg()}");
        Console.WriteLine();

        string[] transports =
        [
            "NativeSharedRing",
            "UnixDomainSocket",
            "AnonymousPipe",
            "NamedPipe",
            "LoopbackTcp",
        ];

        (int MsgBytes, int Warmup, int LatencyMsgs, int ThroughputMsgs)[] sizes =
        [
            (64, 2_000, 20_000, 500_000),      // 64 B: 20k RTT latency + 500k streaming (32 MiB)
            (65_536, 500, 4_000, 8_192),       // 64 KiB: 4k RTT latency + 8,192 streaming (512 MiB)
        ];

        foreach ((int msgBytes, int warmup, int latCount, int tpCount) in sizes)
        {
            Console.WriteLine($"================================================================================");
            Console.WriteLine($"## Message Size: {msgBytes} bytes (Latency={latCount} RTTs, Throughput={tpCount} msgs)");
            Console.WriteLine($"================================================================================");

            Dictionary<string, List<SampleResult>> results = [];
            foreach (string t in transports)
            {
                results[t] = [];
            }

            for (int r = 0; r < rounds; r++)
            {
                for (int ti = 0; ti < transports.Length; ti++)
                {
                    string transport = transports[(ti + r) % transports.Length];
                    SampleResult res = RunOneTwoProcessSample(dllPath, transport, msgBytes, warmup, latCount, tpCount);
                    results[transport].Add(res);
                    Console.WriteLine(
                        $"  [Round {r + 1}/{rounds}] {transport,-18}"
                        + $" | 1-Way p50={res.OneWayP50Us,7:F3}us p99={res.OneWayP99Us,8:F3}us p999={res.OneWayP999Us,9:F3}us"
                        + $" | Throughput={res.ThroughputMiBPerSec,8:F1} MiB/s ({res.ThroughputMsgsPerSec / 1_000.0,8:F1} Kmsg/s)"
                        + $" | Wall={res.ThroughputWallMs,7:F2}ms CPU={res.ParentCpuMs,7:F2}ms | load={res.LoadAfter}");
                }
            }

            // Verify checksum parity across all transports.
            long expectedChecksum = results[transports[0]][0].Checksum;
            foreach (string t in transports)
            {
                foreach (SampleResult s in results[t])
                {
                    if (s.Checksum != expectedChecksum)
                    {
                        throw new InvalidOperationException($"Checksum mismatch in {t} ({msgBytes}B): expected {expectedChecksum}, got {s.Checksum}.");
                    }
                }
            }

            Console.WriteLine($"  --- Summary ({msgBytes} bytes) ---");
            foreach (string t in transports)
            {
                List<SampleResult> list = results[t];
                Console.WriteLine(
                    $"  * {t,-18}: Med1WayP50={Median(list.Select(x => x.OneWayP50Us)),7:F3}us (min {list.Min(x => x.OneWayP50Us),7:F3})"
                    + $" | Med1WayP99={Median(list.Select(x => x.OneWayP99Us)),8:F3}us (min {list.Min(x => x.OneWayP99Us),8:F3})"
                    + $" | MedThroughput={Median(list.Select(x => x.ThroughputMiBPerSec)),8:F1} MiB/s (max {list.Max(x => x.ThroughputMiBPerSec),8:F1})"
                    + $" | MedCPU={Median(list.Select(x => x.ParentCpuMs)),7:F2}ms");
            }

            // Per-pair ratios against best kernel IPC baseline in each round.
            double[] p50RatioBest = new double[rounds];
            double[] p99RatioBest = new double[rounds];
            double[] tpGainBest = new double[rounds];
            for (int r = 0; r < rounds; r++)
            {
                SampleResult nam = results["NativeSharedRing"][r];
                double bestBaseP50 = transports.Skip(1).Min(t => results[t][r].OneWayP50Us);
                double bestBaseP99 = transports.Skip(1).Min(t => results[t][r].OneWayP99Us);
                double bestBaseTp = transports.Skip(1).Max(t => results[t][r].ThroughputMiBPerSec);
                p50RatioBest[r] = nam.OneWayP50Us / bestBaseP50;
                p99RatioBest[r] = nam.OneWayP99Us / bestBaseP99;
                tpGainBest[r] = nam.ThroughputMiBPerSec / bestBaseTp;
            }

            Console.WriteLine(
                $"  * Per-pair vs BEST baseline: p50 NAM/BestBase med={Median(p50RatioBest):F4}x"
                + $" | p99 NAM/BestBase med={Median(p99RatioBest):F4}x"
                + $" | Throughput NAM/BestBase med={Median(tpGainBest):F2}x");
            Console.WriteLine();
        }

        return 0;
    }

    private static SampleResult RunOneTwoProcessSample(
        string dllPath,
        string transport,
        int msgBytes,
        int warmupCount,
        int latencyCount,
        int throughputCount)
    {
        byte[] sendBuf = ArrayPool<byte>.Shared.Rent(msgBytes);
        byte[] recvBuf = ArrayPool<byte>.Shared.Rent(msgBytes);
        double* oneWayUs = (double*)NativeMemory.Alloc((nuint)latencyCount * sizeof(double));
        try
        {
            sendBuf.AsSpan(0, msgBytes).Fill(0x42);

            if (string.Equals(transport, "NativeSharedRing", StringComparison.Ordinal))
            {
                ReadOnlySpan<char> id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture).AsSpan(0, 12);
                string ringP2C = string.Concat("bench-p2c-", id);
                string ringC2P = string.Concat("bench-c2p-", id);
                try
                {
                    using NativeSharedRing tx = NativeSharedRing.Create(ringP2C, RingCapacityBytes);
                    using Process child = StartChild(dllPath, transport, msgBytes, warmupCount, latencyCount, throughputCount, ringP2C, ringC2P, redirectIn: true);
                    string? ready = child.StandardOutput.ReadLine();
                    if (!string.Equals(ready, "READY", StringComparison.Ordinal))
                    {
                        string err = child.StandardError.ReadToEnd();
                        throw new InvalidOperationException($"Child did not signal READY: {ready} / {err}");
                    }

                    using NativeSharedRing rx = NativeSharedRing.Open(ringC2P);
                    Span<byte> msgSpan = sendBuf.AsSpan(0, msgBytes);

                    // Warmup RTTs
                    for (int i = 0; i < warmupCount; i++)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(msgSpan, i);
                        tx.Write(msgSpan);
                        int spins = 0;
                        SpinWait sw = default;
                        while (!rx.TryRead(out _))
                        {
                            SpinPoll(ref spins, ref sw);
                        }
                    }

                    // Timed RTT Latency
                    for (int i = 0; i < latencyCount; i++)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(msgSpan, i);
                        long t0 = Stopwatch.GetTimestamp();
                        tx.Write(msgSpan);
                        int spins = 0;
                        SpinWait sw = default;
                        while (true)
                        {
                            if (rx.TryRead(out ReadOnlySpan<byte> echo))
                            {
                                if (echo.Length != msgBytes)
                                {
                                    throw new InvalidOperationException("Echo size mismatch.");
                                }

                                break;
                            }

                            SpinPoll(ref spins, ref sw);
                        }

                        oneWayUs[i] = 0.5 * Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
                    }

                    _ = rx.TryRead(out _);

                    // Timed Streaming Throughput
                    using Process self = Process.GetCurrentProcess();
                    TimeSpan cpu0 = self.TotalProcessorTime;
                    long wall0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < throughputCount; i++)
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(msgSpan, (i * 3L) + 7L);
                        tx.Write(msgSpan);
                    }

                    long checksum;
                    int ackSpins = 0;
                    SpinWait ackWait = default;
                    while (true)
                    {
                        if (rx.TryRead(out ReadOnlySpan<byte> ackSpan))
                        {
                            checksum = BinaryPrimitives.ReadInt64LittleEndian(ackSpan);
                            break;
                        }

                        SpinPoll(ref ackSpins, ref ackWait);
                    }

                    double tpWallMs = Stopwatch.GetElapsedTime(wall0).TotalMilliseconds;
                    double cpuMs = (self.TotalProcessorTime - cpu0).TotalMilliseconds;

                    child.StandardInput.WriteLine("DONE");
                    child.StandardInput.Flush();
                    child.WaitForExit();

                    return SummarizeSample(transport, msgBytes, latencyCount, throughputCount, oneWayUs, tpWallMs, cpuMs, checksum);
                }
                finally
                {
                    DeleteRingIfFree(ringP2C);
                    DeleteRingIfFree(ringC2P);
                }
            }

            if (string.Equals(transport, "AnonymousPipe", StringComparison.Ordinal))
            {
                using AnonymousPipeServerStream tx = new(PipeDirection.Out, HandleInheritability.Inheritable);
                using AnonymousPipeServerStream rx = new(PipeDirection.In, HandleInheritability.Inheritable);
                using Process child = StartChild(
                    dllPath,
                    transport,
                    msgBytes,
                    warmupCount,
                    latencyCount,
                    throughputCount,
                    tx.GetClientHandleAsString(),
                    rx.GetClientHandleAsString(),
                    redirectIn: false);
                tx.DisposeLocalCopyOfClientHandle();
                rx.DisposeLocalCopyOfClientHandle();

                (double tpWallMs, double cpuMs, long checksum) = RunStreamParent(
                    tx,
                    rx,
                    sendBuf.AsSpan(0, msgBytes),
                    recvBuf.AsSpan(0, msgBytes),
                    warmupCount,
                    latencyCount,
                    throughputCount,
                    oneWayUs);
                child.WaitForExit();
                return SummarizeSample(transport, msgBytes, latencyCount, throughputCount, oneWayUs, tpWallMs, cpuMs, checksum);
            }

            if (string.Equals(transport, "NamedPipe", StringComparison.Ordinal))
            {
                string pipeName = string.Concat("nam-bench-pipe-", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture).AsSpan(0, 12));
                using NamedPipeServerStream pipe = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                using Process child = StartChild(dllPath, transport, msgBytes, warmupCount, latencyCount, throughputCount, pipeName, string.Empty, redirectIn: false);
                pipe.WaitForConnection();

                (double tpWallMs, double cpuMs, long checksum) = RunStreamParent(
                    pipe,
                    pipe,
                    sendBuf.AsSpan(0, msgBytes),
                    recvBuf.AsSpan(0, msgBytes),
                    warmupCount,
                    latencyCount,
                    throughputCount,
                    oneWayUs);
                child.WaitForExit();
                return SummarizeSample(transport, msgBytes, latencyCount, throughputCount, oneWayUs, tpWallMs, cpuMs, checksum);
            }

            if (string.Equals(transport, "UnixDomainSocket", StringComparison.Ordinal))
            {
                string udsPath = Path.Combine(Path.GetTempPath(), string.Concat("nam-uds-", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture).AsSpan(0, 12), ".sock"));
                try
                {
                    using Socket listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    listener.Bind(new UnixDomainSocketEndPoint(udsPath));
                    listener.Listen(1);
                    using Process child = StartChild(dllPath, transport, msgBytes, warmupCount, latencyCount, throughputCount, udsPath, string.Empty, redirectIn: false);
                    using Socket conn = listener.Accept();

                    (double tpWallMs, double cpuMs, long checksum) = RunSocketParent(
                        conn,
                        sendBuf.AsSpan(0, msgBytes),
                        recvBuf.AsSpan(0, msgBytes),
                        warmupCount,
                        latencyCount,
                        throughputCount,
                        oneWayUs);
                    child.WaitForExit();
                    return SummarizeSample(transport, msgBytes, latencyCount, throughputCount, oneWayUs, tpWallMs, cpuMs, checksum);
                }
                finally
                {
                    if (File.Exists(udsPath))
                    {
                        File.Delete(udsPath);
                    }
                }
            }

            if (string.Equals(transport, "LoopbackTcp", StringComparison.Ordinal))
            {
                using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                listener.Listen(1);
                int port = ((IPEndPoint)(listener.LocalEndPoint
                    ?? throw new InvalidOperationException("A listening socket has a local end point."))).Port;
                using Process child = StartChild(
                    dllPath,
                    transport,
                    msgBytes,
                    warmupCount,
                    latencyCount,
                    throughputCount,
                    port.ToString(CultureInfo.InvariantCulture),
                    string.Empty,
                    redirectIn: false);
                using Socket conn = listener.Accept();
                conn.NoDelay = true;

                (double tpWallMs, double cpuMs, long checksum) = RunSocketParent(
                    conn,
                    sendBuf.AsSpan(0, msgBytes),
                    recvBuf.AsSpan(0, msgBytes),
                    warmupCount,
                    latencyCount,
                    throughputCount,
                    oneWayUs);
                child.WaitForExit();
                return SummarizeSample(transport, msgBytes, latencyCount, throughputCount, oneWayUs, tpWallMs, cpuMs, checksum);
            }

            throw new ArgumentOutOfRangeException(nameof(transport), transport, "Unknown transport.");
        }
        finally
        {
            NativeMemory.Free(oneWayUs);
            ArrayPool<byte>.Shared.Return(recvBuf);
            ArrayPool<byte>.Shared.Return(sendBuf);
        }
    }

    private static (double WallMs, double CpuMs, long Checksum) RunStreamParent(
        Stream tx,
        Stream rx,
        Span<byte> sendSpan,
        Span<byte> recvSpan,
        int warmupCount,
        int latencyCount,
        int throughputCount,
        double* oneWayUs)
    {
        for (int i = 0; i < warmupCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, i);
            tx.Write(sendSpan);
            rx.ReadExactly(recvSpan);
        }

        for (int i = 0; i < latencyCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, i);
            long t0 = Stopwatch.GetTimestamp();
            tx.Write(sendSpan);
            rx.ReadExactly(recvSpan);
            oneWayUs[i] = 0.5 * Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
        }

        using Process self = Process.GetCurrentProcess();
        TimeSpan cpu0 = self.TotalProcessorTime;
        long wall0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < throughputCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, (i * 3L) + 7L);
            tx.Write(sendSpan);
        }

        tx.Flush();
        Span<byte> ack = stackalloc byte[8];
        rx.ReadExactly(ack);
        double wallMs = Stopwatch.GetElapsedTime(wall0).TotalMilliseconds;
        double cpuMs = (self.TotalProcessorTime - cpu0).TotalMilliseconds;
        return (wallMs, cpuMs, BinaryPrimitives.ReadInt64LittleEndian(ack));
    }

    private static (double WallMs, double CpuMs, long Checksum) RunSocketParent(
        Socket conn,
        Span<byte> sendSpan,
        Span<byte> recvSpan,
        int warmupCount,
        int latencyCount,
        int throughputCount,
        double* oneWayUs)
    {
        for (int i = 0; i < warmupCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, i);
            SendAll(conn, sendSpan);
            ReceiveExactly(conn, recvSpan);
        }

        for (int i = 0; i < latencyCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, i);
            long t0 = Stopwatch.GetTimestamp();
            SendAll(conn, sendSpan);
            ReceiveExactly(conn, recvSpan);
            oneWayUs[i] = 0.5 * Stopwatch.GetElapsedTime(t0).TotalMicroseconds;
        }

        using Process self = Process.GetCurrentProcess();
        TimeSpan cpu0 = self.TotalProcessorTime;
        long wall0 = Stopwatch.GetTimestamp();
        for (int i = 0; i < throughputCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(sendSpan, (i * 3L) + 7L);
            SendAll(conn, sendSpan);
        }

        Span<byte> ack = stackalloc byte[8];
        ReceiveExactly(conn, ack);
        double wallMs = Stopwatch.GetElapsedTime(wall0).TotalMilliseconds;
        double cpuMs = (self.TotalProcessorTime - cpu0).TotalMilliseconds;
        return (wallMs, cpuMs, BinaryPrimitives.ReadInt64LittleEndian(ack));
    }

    private static Process StartChild(
        string dllPath,
        string transport,
        int msgBytes,
        int warmupCount,
        int latencyCount,
        int throughputCount,
        string epA,
        string epB,
        bool redirectIn)
    {
        ProcessStartInfo psi = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardInput = redirectIn,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--shared-ring-child");
        psi.ArgumentList.Add(transport);
        psi.ArgumentList.Add(msgBytes.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(warmupCount.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(latencyCount.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(throughputCount.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(epA);
        if (!string.IsNullOrEmpty(epB))
        {
            psi.ArgumentList.Add(epB);
        }

        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child process.");
    }

    private static SampleResult SummarizeSample(
        string transport,
        int msgBytes,
        int latencyCount,
        int throughputCount,
        double* oneWayUs,
        double tpWallMs,
        double cpuMs,
        long checksum)
    {
        Span<double> sorted = new(oneWayUs, latencyCount);
        sorted.Sort();
        double totalMiB = ((double)throughputCount * msgBytes) / (1024.0 * 1024.0);
        double sec = tpWallMs / 1_000.0;
        return new SampleResult(
            Transport: transport,
            MessageBytes: msgBytes,
            LatencyMessages: latencyCount,
            ThroughputMessages: throughputCount,
            OneWayP50Us: Percentile(sorted, 0.50),
            OneWayP99Us: Percentile(sorted, 0.99),
            OneWayP999Us: Percentile(sorted, 0.999),
            ThroughputMiBPerSec: totalMiB / sec,
            ThroughputMsgsPerSec: throughputCount / sec,
            ThroughputWallMs: tpWallMs,
            ParentCpuMs: cpuMs,
            Checksum: checksum,
            LoadAfter: ReadLoadAvg());
    }

    private static double Percentile(ReadOnlySpan<double> sorted, double p)
    {
        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    private static double Median(IEnumerable<double> values)
    {
        double[] arr = values.ToArray();
        Array.Sort(arr);
        int mid = arr.Length / 2;
        return (arr.Length & 1) == 1 ? arr[mid] : 0.5 * (arr[mid - 1] + arr[mid]);
    }

    private static string ReadLoadAvg()
    {
        try
        {
            return File.Exists("/proc/loadavg")
                ? string.Join(' ', File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3))
                : "n/a";
        }
        catch (IOException)
        {
            return "n/a";
        }
    }
}
