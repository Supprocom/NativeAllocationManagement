using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ConcurrentCollectionTransferTests
{
    [Theory]
    [InlineData("ConcurrentQueue<NativeTransfer<byte>> sink = new(); sink.Enqueue(NativeTransfer<byte>.Move(ref a));")]
    [InlineData("ConcurrentStack<NativeTransfer<byte>> sink = new(); sink.Push(NativeTransfer<byte>.Move(ref a));")]
    [InlineData("ConcurrentBag<NativeTransfer<byte>> sink = new(); sink.Add(NativeTransfer<byte>.Move(ref a));")]
    public async Task MovesIntoConcurrentCollectionsAreAccepted(string statement)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System.Collections.Concurrent;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<byte> pool = new();
                    NativeTransfer<byte>? a = pool.RentTransferable(1, static writer => writer.Fill(1));
                    {{statement}}
                }
            }
            """).ConfigureAwait(true);

        Assert.True(
            AnalyzerContractTests.NativeDiagnostics(diagnostics).Length == 0,
            string.Join(Environment.NewLine, diagnostics));
    }

    [Theory]
    [InlineData("List<NativeTransfer<byte>> sink = new(); sink.Add(NativeTransfer<byte>.Move(ref a));")]
    [InlineData("using BlockingCollection<NativeTransfer<byte>> sink = new(1); sink.TryAdd(NativeTransfer<byte>.Move(ref a));")]
    [InlineData("using BlockingCollection<NativeTransfer<byte>> sink = new(1); sink.Add(NativeTransfer<byte>.Move(ref a));")]
    [InlineData("HashSet<NativeTransfer<byte>> sink = new(); sink.Add(NativeTransfer<byte>.Move(ref a));")]
    public async Task MovesIntoFailingOrDroppingAddsAreRefused(string statement)
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzerContractTests.AnalyzeAsync(
            $$"""
            using System.Collections.Concurrent;
            using System.Collections.Generic;
            using Supprocom.NativeAllocationManagement;

            public static class Sample
            {
                public static void Run()
                {
                    using NativeConcurrentPool<byte> pool = new();
                    NativeTransfer<byte>? a = pool.RentTransferable(1, static writer => writer.Fill(1));
                    {{statement}}
                }
            }
            """).ConfigureAwait(true);

        Assert.Contains(
            "NAM1025",
            AnalyzerContractTests.NativeDiagnostics(diagnostics), StringComparer.Ordinal);
    }
}
