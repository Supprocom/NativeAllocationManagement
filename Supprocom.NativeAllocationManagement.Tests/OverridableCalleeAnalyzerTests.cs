namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class OverridableCalleeAnalyzerTests
{
    private const string Warm = "(NativePool<int> pool) { using var lease = pool.Rent(4, static writer => writer.Fill(0)); }";

    [Theory]
    [InlineData("public class Helper { public virtual void Warm" + Warm + " }")]
    [InlineData("public class Root { public virtual void Warm(NativePool<int> pool) { } } public class Helper : Root { public override void Warm" + Warm + " }")]
    public async Task OwnerPassedToAnOverridableMethodIsReported(string helper) =>
        Assert.Contains(
            "NAM1001",
            await FlowGapTestSource.DiagnosticsAsync("new Helper().Warm(pool);", helper),
            StringComparer.Ordinal);

    [Theory]
    [InlineData("public class Helper { public void Warm" + Warm + " }")]
    [InlineData("public sealed class Root { public void Warm" + Warm + " } public class Helper { public void Warm(NativePool<int> pool) => new Root().Warm(pool); }")]
    [InlineData("public class Root { public virtual void Warm(NativePool<int> pool) { } } public sealed class Helper : Root { public override void Warm" + Warm + " }")]
    [InlineData("public class Root { public virtual void Warm(NativePool<int> pool) { } } public class Helper : Root { public sealed override void Warm" + Warm + " }")]
    public async Task OwnerPassedToAMethodThatCannotBeOverriddenStaysSilent(string helper) =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync("new Helper().Warm(pool);", helper));

    [Fact]
    public async Task OwnerPassedThroughANonDispatchedBaseCallStaysSilent() =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync(
            "new Helper().Run(pool);",
            "public class Root { public virtual void Warm" + Warm
                + " } public sealed class Helper : Root { public void Run(NativePool<int> pool) => base.Warm(pool); }"));
}
