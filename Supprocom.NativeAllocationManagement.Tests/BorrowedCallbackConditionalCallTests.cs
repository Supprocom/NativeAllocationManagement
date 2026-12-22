namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class BorrowedCallbackConditionalCallTests
{
    private const string Rent = "Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));\n";

    [Theory]
    [InlineData("lease.Access(_ => pool?.Dispose());\nlease.Dispose();", "NAM1005")]
    [InlineData("NativeLeaseOperations.Access(lease, lease, (_, _) => pool?.Dispose());\nlease.Dispose();", "NAM1005")]
    public async Task ConditionalLifecycleCallInABorrowedCallbackIsReported(string body, string id) =>
        Assert.Contains(id, await FlowGapTestSource.DiagnosticsAsync(Rent + body), StringComparer.Ordinal);

    [Theory]
    [InlineData("lease.Access(view => view[0] = 1);\nlease.Dispose();")]
    [InlineData("lease.Access(view => view[0] = pool?.GetHashCode() ?? 0);\nlease.Dispose();")]
    [InlineData("lease.Access(view => view[0] = 1);\nlease.Dispose();\n_ = pool?.ToString();")]
    public async Task CallbackWithoutAConditionalLifecycleCallStaysSilent(string body) =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync(Rent + body));
}
