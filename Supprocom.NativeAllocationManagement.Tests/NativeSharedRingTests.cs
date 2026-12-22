#pragma warning disable CA1051, CA2000, CA5394, HLQ005, HLQ012, HLQ013
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Supprocom.NativeAllocationManagement.Analyzers;
using Supprocom.NativeAllocationManagement.Performance;

namespace Supprocom.NativeAllocationManagement.Tests;

[Collection(EndedThreadGroup.Name)]
public sealed class NativeSharedRingTests
{
    private static string UniqueRingName(string tag) =>
        string.Concat("test-", tag, "-", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture).AsSpan(0, 12));

    private static string RingPath(string name)
    {
        string baseDir = Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        return Path.Combine(baseDir, $"nam.ring.{Environment.UserName}.{name}");
    }

    // The data file and both claim files.
    private static void Cleanup(string name)
    {
        string data = RingPath(name);
        string[] paths = [data, data + ".producer", data + ".consumer"];
        foreach (string path in paths)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static void Poke(string name, long offset, long value, int bytes)
    {
        using FileStream raw = new(RingPath(name), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> little = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(little, value);
        raw.Position = offset;
        raw.Write(little[..bytes]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("ticks/escape")]
    [InlineData("ticks\\escape")]
    [InlineData("ticks:colon")]
    [InlineData("ticks space")]
    [InlineData("ticks.producer")]
    [InlineData("ticks.Consumer")]
    public void InvalidRingNamesAreRejected(string invalidName)
    {
        try
        {
            Assert.ThrowsAny<ArgumentException>(() =>
            {
                using NativeSharedRing r = NativeSharedRing.Create(invalidName, 4096);
            });
            Assert.ThrowsAny<ArgumentException>(() =>
            {
                using NativeSharedRing r = NativeSharedRing.Open(invalidName);
            });
            Assert.ThrowsAny<ArgumentException>(() => NativeSharedRing.Delete(invalidName));
        }
        finally
        {
            Cleanup(invalidName);
        }
    }

    [Fact]
    public void OverlongRingNameIsRejected()
    {
        string overlong = new('a', 129);
        try
        {
            Assert.Throws<ArgumentException>(() =>
            {
                using NativeSharedRing r = NativeSharedRing.Create(overlong, 4096);
            });
        }
        finally
        {
            Cleanup(overlong);
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-64L)]
    [InlineData((1L << 30) + 1L)]
    public void OutOfRangeCapacityIsRejected(long invalidCapacity)
    {
        string name = UniqueRingName("cap");
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
            {
                using NativeSharedRing r = NativeSharedRing.Create(name, invalidCapacity);
            });
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void OversizedMessageIsRejected()
    {
        string name = UniqueRingName("msg");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            Assert.Equal(4096, producer.CapacityBytes);
            Assert.Equal(2040, producer.MaxMessageBytes);
            Assert.Throws<ArgumentOutOfRangeException>(() => producer.TryWrite(new byte[2041]));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void LongestMessageFitsAnEmptyRingWhoseCursorIsAtTheMiddle()
    {
        string name = UniqueRingName("mid");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using NativeSharedRing consumer = NativeSharedRing.Open(name);

            // One frame of exactly half the ring, consumed and committed.
            Assert.True(producer.TryWrite(new byte[2040]));
            Assert.True(consumer.TryRead(out _));
            Assert.False(consumer.TryRead(out _));

            Assert.True(producer.TryWrite(new byte[producer.MaxMessageBytes]));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void SecondProducerAndSecondConsumerAreRefusedInOneProcess()
    {
        string name = UniqueRingName("second");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using (NativeSharedRing consumer = NativeSharedRing.Open(name))
            {
                Assert.Throws<IOException>(() =>
                {
                    using NativeSharedRing second = NativeSharedRing.Create(name, 4096);
                });
                Assert.Throws<IOException>(() =>
                {
                    using NativeSharedRing second = NativeSharedRing.Open(name);
                });
            }

            using NativeSharedRing next = NativeSharedRing.Open(name);
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void AClaimReleasedWithoutDisposeCountsAsCrashedAndCanBeReset()
    {
        string name = UniqueRingName("abandon");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using NativeSharedRing abandoned = NativeSharedRing.Open(name);
            producer.Write("lost"u8);
            Assert.False(producer.IsPeerCrashed());

            abandoned.ReleaseClaimForTest();
            Assert.True(producer.IsPeerCrashed());
            producer.ResetAfterPeerCrash();
            Assert.False(producer.IsPeerCrashed());

            using NativeSharedRing consumer = NativeSharedRing.Open(name);
            producer.Write("new"u8);
            Assert.True(consumer.TryRead(out ReadOnlySpan<byte> message));
            Assert.True(message.SequenceEqual("new"u8));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void ResetIsRefusedWhileThePeerIsAttached()
    {
        string name = UniqueRingName("reset");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using NativeSharedRing consumer = NativeSharedRing.Open(name);

            Assert.Throws<InvalidOperationException>(() => producer.ResetAfterPeerCrash());
            Assert.Throws<InvalidOperationException>(() => consumer.ResetAfterPeerCrash());
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void CreateUnderAnAttachedConsumerKeepsItsStream()
    {
        string name = UniqueRingName("keep");
        try
        {
            using (NativeSharedRing first = NativeSharedRing.Create(name, 4096))
            {
                first.Write("kept"u8);
            }

            using NativeSharedRing consumer = NativeSharedRing.Open(name);
            using NativeSharedRing restarted = NativeSharedRing.Create(name, 4096);
            Assert.True(consumer.TryRead(out ReadOnlySpan<byte> message));
            Assert.True(message.SequenceEqual("kept"u8));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void DeleteIsRefusedWhileTheRingIsInUse()
    {
        string name = UniqueRingName("delete");
        try
        {
            using (NativeSharedRing producer = NativeSharedRing.Create(name, 4096))
            {
                Assert.Throws<IOException>(() => NativeSharedRing.Delete(name));
            }

            using (NativeSharedRing consumer = NativeSharedRing.Open(name))
            {
                Assert.Throws<IOException>(() => NativeSharedRing.Delete(name));
            }

            Assert.True(NativeSharedRing.Delete(name));
            Assert.False(NativeSharedRing.Delete(name));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void WriteOnAFullRingWithoutAConsumerEndsOnCancellation()
    {
        string name = UniqueRingName("cancel");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using (NativeSharedRing consumer = NativeSharedRing.Open(name))
            {
            }

            producer.Write(new byte[2040]);
            producer.Write(new byte[2040]);
            using CancellationTokenSource cancellation = new(TimeSpan.FromMilliseconds(100));

            Assert.ThrowsAny<OperationCanceledException>(() => producer.Write(new byte[8], cancellation.Token));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void ACorruptHeaderAtOpenReleasesTheClaim()
    {
        string name = UniqueRingName("badopen");
        try
        {
            using (NativeSharedRing first = NativeSharedRing.Create(name, 4096))
            {
            }

            Poke(name, offset: 16, value: 8192, bytes: 8); // CapacityBytes beyond the file
            Assert.Throws<InvalidDataException>(() =>
            {
                using NativeSharedRing refused = NativeSharedRing.Open(name);
            });

            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using NativeSharedRing consumer = NativeSharedRing.Open(name);
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void CreateLeavesARingOfAnotherProtocolVersionUntouched()
    {
        string name = UniqueRingName("version");
        try
        {
            using (NativeSharedRing first = NativeSharedRing.Create(name, 4096))
            {
            }

            Poke(name, offset: 8, value: 2, bytes: 4);
            Assert.Throws<InvalidDataException>(() =>
            {
                using NativeSharedRing second = NativeSharedRing.Create(name, 4096);
            });

            using FileStream raw = new(RingPath(name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            raw.Position = 8;
            Assert.Equal(2, raw.ReadByte());
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void VariableLengthWrapAroundZeroCopyMessagesBackpressureAndRoleChecks()
    {
        string name = UniqueRingName("wrap");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, capacityBytes: 4096);
            using NativeSharedRing consumer = NativeSharedRing.Open(name);

            Assert.True(producer.IsProducer);
            Assert.False(consumer.IsProducer);
            Assert.Equal(name, producer.Name);
            Assert.Equal(4096, consumer.CapacityBytes);

            // Role violations throw immediately.
            Assert.Throws<InvalidOperationException>(() => producer.TryRead(out _));
            Assert.Throws<InvalidOperationException>(() => consumer.TryWrite("abc"u8));
            Assert.Throws<InvalidOperationException>(() => consumer.Write("abc"u8));

            // Backpressure when filling the 4,096-byte ring with 1,000-byte frames (1,008 bytes aligned each).
            byte[] payload1000 = new byte[1000];
            payload1000.AsSpan().Fill(0xAB);
            Assert.True(producer.TryWrite(payload1000));
            Assert.True(producer.TryWrite(payload1000));
            Assert.True(producer.TryWrite(payload1000));
            Assert.True(producer.TryWrite(payload1000));
            Assert.False(producer.TryWrite(payload1000)); // 4 * 1008 = 4032 used; 5th does not fit

            for (int i = 0; i < 4; i++)
            {
                Assert.True(consumer.TryRead(out ReadOnlySpan<byte> m));
                Assert.Equal(1000, m.Length);
                Assert.Equal(0xAB, m[0]);
                Assert.Equal(0xAB, m[999]);
            }

            Assert.False(consumer.TryRead(out _)); // Commits final ReadPos

            // Cycle 500 variable-sized messages (0..900 bytes) forcing dozens of wrap-skip markers across the 4 KiB boundary.
            Random rng = new(4242);
            byte[] scratch = new byte[1024];
            for (int step = 0; step < 500; step++)
            {
                int len = step == 0 ? 0 : rng.Next(0, 901);
                for (int b = 0; b < len; b++)
                {
                    scratch[b] = (byte)((step + b * 17) & 0xFF);
                }

                Assert.True(producer.TryWrite(scratch.AsSpan(0, len)));
                Assert.True(consumer.TryRead(out ReadOnlySpan<byte> msg));
                Assert.Equal(len, msg.Length);
                Assert.True(msg.SequenceEqual(scratch.AsSpan(0, len)));
            }

            Assert.False(consumer.TryRead(out _));
        }
        finally
        {
            bool deleted = NativeSharedRing.Delete(name);
            Cleanup(name);
            Assert.True(deleted);
        }
    }

    [Fact]
    public void LinuxShmPermissionsDefaultToCurrentUser0600AndRejectLoosenedPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string name = UniqueRingName("perms");
        string shmPath = RingPath(name);
        try
        {
            using (NativeSharedRing producer = NativeSharedRing.Create(name, 4096))
            {
                Assert.True(File.Exists(shmPath));
                UnixFileMode mode = File.GetUnixFileMode(shmPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);

                // Loosening file mode to group-readable must be rejected on Open!
                File.SetUnixFileMode(shmPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                Assert.Throws<UnauthorizedAccessException>(() => NativeSharedRing.Open(name));

                // Restore 0600 so Delete succeeds cleanly.
                File.SetUnixFileMode(shmPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows() && File.Exists(shmPath))
            {
                File.SetUnixFileMode(shmPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            Cleanup(name);
        }
    }

    [Fact]
    public void UntrustedSharedHeaderAndFrameCorruptionThrowInvalidDataException()
    {
        string name = UniqueRingName("corrupt");
        string shmPath = RingPath(name);
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            using NativeSharedRing consumer = NativeSharedRing.Open(name);
            producer.Write("HELLO"u8);

            using FileStream raw = new(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            byte[] backupHeader = new byte[256 + 64];
            raw.ReadExactly(backupHeader);

            void Restore()
            {
                raw.Position = 0;
                raw.Write(backupHeader);
                raw.Flush();
            }

            // 1. Corrupted FrameTag in ring data at offset 256 + 4.
            raw.Position = 256 + 4;
            raw.Write([0xFF, 0xFF, 0xFF, 0xFF]);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => consumer.TryRead(out _));
            Restore();

            // 2. Out-of-bounds PayloadLength in ring data at offset 256.
            Span<byte> badFrame = stackalloc byte[8];
            int hugeLen = 99_999;
            BinaryPrimitives.WriteInt32LittleEndian(badFrame, hugeLen);
            BinaryPrimitives.WriteUInt32LittleEndian(badFrame.Slice(4), 0x5A5A_3C3Cu ^ ((uint)hugeLen * 0x9E37_79B1u));
            raw.Position = 256;
            raw.Write(badFrame);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => consumer.TryRead(out _));
            Restore();

            // 3. Unaligned WritePos (offset 64).
            Span<byte> badPos = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(badPos, 13UL);
            raw.Position = 64;
            raw.Write(badPos);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => consumer.TryRead(out _));
            Assert.Throws<InvalidDataException>(() => producer.TryWrite("X"u8));
            Restore();

            // 4. ReadPos > WritePos (offset 128).
            BinaryPrimitives.WriteUInt64LittleEndian(badPos, 1024UL);
            raw.Position = 128;
            raw.Write(badPos);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => consumer.TryRead(out _));
            Restore();

            // 5. Corrupted CapacityBytes (offset 16).
            BinaryPrimitives.WriteUInt64LittleEndian(badPos, 8192UL);
            raw.Position = 16;
            raw.Write(badPos);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => producer.IsPeerCrashed());
            Assert.Throws<InvalidDataException>(() => consumer.TryRead(out _));
            Restore();

            // 6. Corrupted Magic (offset 0).
            BinaryPrimitives.WriteUInt64LittleEndian(badPos, 0xDEAD_BEEFUL);
            raw.Position = 0;
            raw.Write(badPos);
            raw.Flush();
            Assert.Throws<InvalidDataException>(() => consumer.IsPeerCrashed());
            Restore();

            // After restoring intact bytes, valid message still reads cleanly!
            Assert.True(consumer.TryRead(out ReadOnlySpan<byte> clean));
            Assert.True(clean.SequenceEqual("HELLO"u8));
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void TwoProcessMessagingDetectsKilledPeerAndAllowsSurvivorResetAndReattach()
    {
        string name = UniqueRingName("ipc-crash");
        string perfDll = typeof(SharedRingBenchmark).Assembly.Location;
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, capacityBytes: 65_536);

            // Spawn Peer #1 in "consume-and-crash" mode: reads 100 messages and calls Process.Kill() without Dispose()!
            ProcessStartInfo psi1 = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi1.ArgumentList.Add(perfDll);
            psi1.ArgumentList.Add("--shared-ring-test-peer");
            psi1.ArgumentList.Add(name);
            psi1.ArgumentList.Add("consume-and-crash");
            psi1.ArgumentList.Add("100");

            long expectedSum1 = 0;
            using (Process peer1 = Process.Start(psi1)!)
            {
                Span<byte> msg = stackalloc byte[4];
                for (int i = 1; i <= 100; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(msg, i);
                    producer.Write(msg);
                    expectedSum1 += i;
                }

                string? line1 = peer1.StandardOutput.ReadLine();
                Assert.Equal($"OK:100:{expectedSum1}", line1);
                peer1.WaitForExit();
                Assert.NotEqual(0, peer1.ExitCode);
            }

            // Survivor immediately detects that Peer #1 crashed without clean Dispose!
            Assert.True(producer.IsPeerCrashed());
            producer.ResetAfterPeerCrash();
            Assert.False(producer.IsPeerCrashed());

            // Spawn Peer #2 in "consume-clean" mode attaching to the reset ring!
            ProcessStartInfo psi2 = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi2.ArgumentList.Add(perfDll);
            psi2.ArgumentList.Add("--shared-ring-test-peer");
            psi2.ArgumentList.Add(name);
            psi2.ArgumentList.Add("consume-clean");
            psi2.ArgumentList.Add("50");

            long expectedSum2 = 0;
            using (Process peer2 = Process.Start(psi2)!)
            {
                Span<byte> msg = stackalloc byte[4];
                for (int i = 10; i < 60; i++)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(msg, i);
                    producer.Write(msg);
                    expectedSum2 += i;
                }

                string? line2 = peer2.StandardOutput.ReadLine();
                Assert.Equal($"OK:50:{expectedSum2}", line2);
                peer2.WaitForExit();
                Assert.Equal(0, peer2.ExitCode);
            }

            // Cleanly disposed Peer #2 is NOT reported as crashed.
            Assert.False(producer.IsPeerCrashed());
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void AProcessWithFileLockingTurnedOffIsRefused()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The switch has no effect there.
        }

        string name = UniqueRingName("nolock");
        try
        {
            using NativeSharedRing producer = NativeSharedRing.Create(name, 4096);
            ProcessStartInfo start = new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
            start.ArgumentList.Add(typeof(SharedRingBenchmark).Assembly.Location);
            start.ArgumentList.Add("--shared-ring-test-peer");
            start.ArgumentList.Add(name);
            start.ArgumentList.Add("consume-clean");
            start.ArgumentList.Add("0");

            using Process peer = Process.Start(start)!;
            string errors = peer.StandardError.ReadToEnd();
            peer.WaitForExit();

            Assert.NotEqual(0, peer.ExitCode);
            Assert.Contains("NotSupportedException", errors, StringComparison.Ordinal);
            Assert.Contains("needs file locking", errors, StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Theory]
    [InlineData(
        """
        NativeSharedRing ring = NativeSharedRing.Create("ticks", 65536);
        ring.Write("BTC"u8);
        """,
        "NAM1003")]
    [InlineData(
        """
        NativeSharedRing ring = NativeSharedRing.Open("ticks");
        _ = ring.TryRead(out _);
        """,
        "NAM1003")]
    [InlineData(
        """
        NativeSharedRing ring = NativeSharedRing.Create("ticks", 65536);
        ring.Dispose();
        ring.Write("BTC"u8);
        """,
        "NAM1009")]
    [InlineData(
        """
        using NativeSharedRing ring = NativeSharedRing.Open("ticks");
        if (ring.TryRead(out ReadOnlySpan<byte> m1))
        {
            _ = ring.TryRead(out _);
            _ = m1.Length;
        }
        """,
        "NAM1051")]
    [InlineData(
        """
        using NativeSharedRing ring = NativeSharedRing.Open("ticks");
        if (ring.TryRead(out ReadOnlySpan<byte> m1))
        {
            ring.ResetAfterPeerCrash();
            _ = m1.Length;
        }
        """,
        "NAM1051")]
    [InlineData(
        """
        ReadOnlySpan<byte> escaped = default;
        using (NativeSharedRing ring = NativeSharedRing.Open("ticks"))
        {
            if (ring.TryRead(out ReadOnlySpan<byte> m))
            {
                escaped = m;
            }
        }
        _ = escaped.Length;
        """,
        "NAM1051")]
    public async Task AnalyzerRejectsSharedRingMisuse(string body, string expectedId)
    {
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(body).ConfigureAwait(true);
        Assert.Contains(diags, d => string.Equals(d.Id, expectedId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnalyzerAllowsCleanWhileTryReadLoopAndHelperBorrows()
    {
        const string Body =
            """
            using NativeSharedRing tx = NativeSharedRing.Create("ticks", capacityBytes: 64 << 20);
            SendTick(tx, "BTCUSDT"u8);

            using NativeSharedRing rx = NativeSharedRing.Open("ticks");
            int total = 0;
            while (rx.TryRead(out ReadOnlySpan<byte> message))
            {
                total += message.Length;
            }
            _ = total;
            """;
        const string Helper =
            """
            private static void SendTick(NativeSharedRing ring, ReadOnlySpan<byte> payload) => ring.Write(payload);
            """;
        ImmutableArray<Diagnostic> diags = await AnalyzeAsync(Body, Helper).ConfigureAwait(true);
        Assert.Empty(diags.Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string body, string helper = "")
    {
        string source =
            $$"""
            using System;
            using Supprocom.NativeAllocationManagement;

            public static class Host
            {
                public static void Run()
                {
                    {{body}}
                }
                {{helper}}
            }
            """;

        CSharpParseOptions parseOptions = new(LanguageVersion.CSharp13);
        CSharpCompilation compilation = CSharpCompilation.Create(
            "NativeSharedRingAnalyzerTest",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            [.. AnalyzerContractTests.GetTrustedPlatformReferences(), MetadataReference.CreateFromFile(typeof(NativeSharedRing).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: false, nullableContextOptions: NullableContextOptions.Enable));

        CompilationWithAnalyzers analyzed = compilation.WithAnalyzers(
            ImmutableArray.Create<DiagnosticAnalyzer>(
                new NativeAllocationAnalyzer(),
                new NativeSpanLifetimeAnalyzer(),
                new NativeObjectUsageAnalyzer()));
        return await analyzed.GetAllDiagnosticsAsync().ConfigureAwait(false);
    }
}
