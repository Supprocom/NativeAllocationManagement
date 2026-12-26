using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class AnalyzerMessageTests
{
    private static async Task<string[]> MessagesAsync(string id, string body, string members = "", string types = "")
    {
        string source = $$"""
            using System;
            using Supprocom.NativeAllocationManagement;
            {{types}}
            public static class Sample
            {
                {{members}}
                public static void Run()
                {
                    {{body}}
                }
            }
            """;
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(false);
        return diagnostics
            .Where(d => string.Equals(d.Id, id, StringComparison.Ordinal))
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .ToArray();
    }

    [Fact]
    public async Task RegionLeaseReturnNamesTheExpressionAndTheReturnValue()
    {
        string[] messages = await MessagesAsync("NAM1012", "",
            "public static Local<int> Make() { using NativeRegion region = new(); return region.Lease<int>(4, static writer => writer.Fill(0)); }").ConfigureAwait(true);
        Assert.NotEmpty(messages);
        string message = messages[0];
        Assert.Contains("region.Lease<int>", message, StringComparison.Ordinal);
        Assert.Contains("the return value", message, StringComparison.Ordinal);
        Assert.DoesNotContain("the new allocation", message, StringComparison.Ordinal);
        Assert.DoesNotContain("an escaping destination", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegionLeaseAssignedToFieldNamesTheField()
    {
        string[] messages = await MessagesAsync("NAM1012",
            "using NativeRegion region = new(); kept = region.Lease<int>(4, static writer => writer.Fill(0));",
            "private static Local<int> kept;").ConfigureAwait(true);
        Assert.NotEmpty(messages);
        string message = messages[0];
        Assert.Contains("'kept'", message, StringComparison.Ordinal);
        Assert.DoesNotContain("the new allocation", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("region.Lease<int>(4, static writer => writer.Fill(0));")]
    [InlineData("_ = region.Lease<int>(4, static writer => writer.Fill(0));")]
    public async Task DiscardedRegionLeaseIsNotAnEscape(string statement)
    {
        string[] messages = await MessagesAsync("NAM1012", $"using NativeRegion region = new(); {statement}").ConfigureAwait(true);
        Assert.Empty(messages);
    }

    [Fact]
    public async Task DiscardedArenaScratchNamesTheExpressionAndTheDiscard()
    {
        string[] messages = await MessagesAsync("NAM1013", "using NativeArena arena = new(); arena.Scratch<int>(4, static writer => writer.Fill(0));").ConfigureAwait(true);
        Assert.NotEmpty(messages);
        string message = messages[0];
        Assert.Contains("arena.Scratch<int>", message, StringComparison.Ordinal);
        Assert.Contains("a discarded result", message, StringComparison.Ordinal);
        Assert.DoesNotContain("the new allocation", message, StringComparison.Ordinal);
        Assert.DoesNotContain("an escaping destination", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpressionBodiedOwnerCreationNamesTheOwnerAndTheReturn()
    {
        string[] messages = await MessagesAsync("NAM1001", "",
            "static NativePool<int> P() => new();").ConfigureAwait(true);
        Assert.NotEmpty(messages);
        string message = messages[0];
        Assert.Contains("NativePool<int>", message, StringComparison.Ordinal);
        Assert.Contains("the return value", message, StringComparison.Ordinal);
        Assert.DoesNotContain("{", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceParameterByValueIsDescribedWithoutTheRawRefKind()
    {
        string[] messages = await MessagesAsync("NAM1040", "", "static void Use(NativeWorkspace<int> workspace) { }").ConfigureAwait(true);
        Assert.NotEmpty(messages);
        string message = messages[0];
        Assert.Contains("'workspace'", message, StringComparison.Ordinal);
        Assert.Contains("by value", message, StringComparison.Ordinal);
        Assert.DoesNotContain("'None'", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NAM1027", "NativeTransfer<int>", "ref NativeTransfer<int> value")]
    [InlineData("NAM1033", "NativeBuilder<int>", "NativeBuilder<int> value")]
    [InlineData("NAM1040", "NativeWorkspace<int>", "NativeWorkspace<int> value")]
    public async Task ParameterRulesApplyInLocalFunctions(string id, string type, string parameter)
    {
        Assert.NotEmpty(type);
        string[] messages = await MessagesAsync(id, $"static void Helper({parameter}) {{ }}").ConfigureAwait(true);
        Assert.NotEmpty(messages);
    }

    [Fact]
    public async Task PrimitiveWriteStateCanBeReadInTheCallback()
    {
        string source = """
            using Supprocom.NativeAllocationManagement;
            public static class Sample
            {
                public static void Run()
                {
                    using NativeBuilder<int> owner = new(preLease: 4);
                    int value = 7;
                    owner.Write(1, in value, static (scoped NativeBuilderWriter<int> writer, scoped in int state) =>
                    {
                        writer.AsSpan()[0] = state;
                        writer.Commit(1);
                    });
                    NativeTransfer<int> transfer = owner.Complete();
                    transfer.Dispose();
                }
            }
            """;
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.DoesNotContain(diagnostics, d => d.Id is "NAM1045" or "NAM1046");
    }

    [Fact]
    public async Task EnumWriteStateCanBeReadInTheCallback()
    {
        string source = """
            using Supprocom.NativeAllocationManagement;
            public enum Mode { A, B }
            public static class Sample
            {
                public static void Run()
                {
                    using NativeBuilder<int> owner = new(preLease: 4);
                    Mode value = Mode.A;
                    owner.Write(1, in value, static (scoped NativeBuilderWriter<int> writer, scoped in Mode state) =>
                    {
                        writer.AsSpan()[0] = state == Mode.A ? 1 : 2;
                        writer.Commit(1);
                    });
                    NativeTransfer<int> transfer = owner.Complete();
                    transfer.Dispose();
                }
            }
            """;
        var diagnostics = await AnalyzerContractTests.AnalyzeAsync(source).ConfigureAwait(true);
        Assert.DoesNotContain(diagnostics, d => d.Id is "NAM1045" or "NAM1046");
    }
}
