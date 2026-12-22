namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class ConstructorFlowAnalyzerTests
{
    private const string Fill = "static writer => writer.Fill(0)";

    [Theory]
    [InlineData(
        "public sealed class Holder { public Holder() { using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, " + Fill + "); lease.Dispose(); _ = lease.Capacity; } }",
        "NAM1004")]
    [InlineData(
        "public sealed class Holder { public Holder(bool condition) { using NativePool<int> pool = new(); Pooled<int> lease = pool.Rent(4, " + Fill + "); if (condition) { lease.Dispose(); } } }",
        "NAM1003")]
    [InlineData(
        "public static NativePool<int> Owners { get; } = new();",
        "NAM1001")]
    public async Task FaultInAConstructorOrInitializerIsReported(string members, string id) =>
        Assert.Contains(id, await FlowGapTestSource.DiagnosticsAsync("", members), StringComparer.Ordinal);

    [Theory]
    [InlineData(
        "public sealed class Holder { public Holder() { using NativePool<int> pool = new(); using var lease = pool.Rent(4, " + Fill + "); _ = lease.Length; } }")]
    [InlineData(
        "public sealed class Holder { public Holder() { using NativePool<int> pool = new(); for (int i = 0; i < 3; i++) { Pooled<int> lease = pool.Rent(4, " + Fill + "); lease.Dispose(); } } }")]
    [InlineData(
        "[NativeThreadConfined] public sealed class Holder : IDisposable { private readonly NativePool<int> _pool = new(); public void Dispose() => _pool.Dispose(); }")]
    [InlineData(
        "[NativeThreadConfined] public sealed class Holder : IDisposable { private readonly NativePool<int> _pool; public Holder() => _pool = new(); public void Dispose() => _pool.Dispose(); }")]
    public async Task CorrectConstructorOrInitializerStaysSilent(string members) =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync("", members));
}
