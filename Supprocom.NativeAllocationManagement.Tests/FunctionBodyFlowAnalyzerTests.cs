namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class FunctionBodyFlowAnalyzerTests
{
    [Theory]
    [InlineData(
        """
        void Use()
        {
            Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));
            lease.Dispose();
            _ = lease.Capacity;
        }

        Use();
        """,
        "NAM1004")]
    [InlineData(
        """
        void Leak()
        {
            Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));
            _ = lease.Length;
        }

        Leak();
        """,
        "NAM1003")]
    [InlineData(
        """
        Action use = () =>
        {
            Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));
            for (int i = 0; i < 3; i++)
            {
                _ = lease.Capacity;
                lease.Dispose();
            }
        };
        use();
        """,
        "NAM1004")]
    [InlineData(
        """
        Action outer = () =>
        {
            using NativePool<int> inner = new();
            Action use = () => _ = inner.ToString();
            use();
        };
        outer();
        """,
        "NAM1001")]
    public async Task FaultInsideAFunctionBodyIsReported(string body, string id) =>
        Assert.Contains(id, await FlowGapTestSource.DiagnosticsAsync(body), StringComparer.Ordinal);

    [Theory]
    [InlineData(
        """
        void Use()
        {
            using var lease = pool.Rent(4, static writer => writer.Fill(0));
            _ = lease.Length;
        }

        Use();
        """)]
    [InlineData(
        """
        using NativeRegion region = new();
        void Fill(NativeRegion target)
        {
            Local<int> values = target.Lease<int>(4, 0);
            _ = values.Length;
        }

        Fill(region);
        """)]
    [InlineData(
        """
        Action use = () =>
        {
            for (int i = 0; i < 3; i++)
            {
                using var lease = pool.Rent(4, static writer => writer.Fill(0));
                _ = lease.Length;
            }
        };
        use();
        """)]
    [InlineData(
        """
        Action use = () =>
        {
            Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));
            if (condition)
            {
                lease.Dispose();
                return;
            }

            lease.Dispose();
        };
        use();
        """)]
    public async Task CorrectFunctionBodyStaysSilent(string body) =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync(body));
}
