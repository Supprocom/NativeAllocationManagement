namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class CatchFlowAnalyzerTests
{
    private const string Rent = "Pooled<int> lease = pool.Rent(4, static writer => writer.Fill(0));\n";

    [Theory]
    [InlineData(
        """
        try
        {
            lease.Dispose();
            Log();
        }
        catch (InvalidOperationException)
        {
            _ = lease.Capacity;
        }
        """,
        "NAM1004")]
    [InlineData(
        """
        try
        {
            lease.Dispose();
            Log();
        }
        catch (InvalidOperationException) when (lease.Capacity > 0)
        {
        }
        """,
        "NAM1004")]
    [InlineData(
        """
        try
        {
            Log();
            lease.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
        """,
        "NAM1003")]
    [InlineData(
        """
        try
        {
            lease.Dispose();
            Log();
        }
        catch (InvalidOperationException)
        {
            lease.Dispose();
        }
        """,
        "NAM1004")]
    [InlineData(
        """
        try
        {
            lease.Dispose();
            Log();
        }
        catch (InvalidOperationException)
        {
            _ = lease.Capacity;
            throw;
        }
        """,
        "NAM1004")]
    public async Task FaultOnTheExceptionPathIsReported(string body, string id) =>
        Assert.Contains(id, await FlowGapTestSource.DiagnosticsAsync(Rent + body), StringComparer.Ordinal);

    [Theory]
    [InlineData(
        """
        try
        {
            _ = lease.Length;
            lease.Dispose();
        }
        catch (InvalidOperationException)
        {
            lease.Dispose();
            throw;
        }
        """)]
    [InlineData(
        """
        try
        {
            _ = lease.Length;
        }
        catch (InvalidOperationException) when (condition)
        {
            Log();
        }

        lease.Dispose();
        """)]
    [InlineData(
        """
        try
        {
            try
            {
                Log();
            }
            finally
            {
                lease.Dispose();
            }
        }
        catch (InvalidOperationException)
        {
            Log();
        }
        """)]
    [InlineData(
        """
        try
        {
            Log();
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        finally
        {
            lease.Dispose();
        }
        """)]
    [InlineData(
        """
        try
        {
            using var inner = pool.Rent(4, static writer => writer.Fill(0));
            _ = inner.Length;
        }
        catch (InvalidOperationException)
        {
            Log();
        }

        lease.Dispose();
        """)]
    [InlineData(
        """
        try
        {
            lease.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
        """)]
    [InlineData(
        """
        try
        {
            _ = lease.Length;
        }
        catch (InvalidOperationException)
        {
            Log();
            throw;
        }

        lease.Dispose();
        """)]
    [InlineData(
        """
        try
        {
            _ = lease.Length;
        }
        catch (InvalidOperationException error)
        {
            throw new ArgumentException("rent", error);
        }

        lease.Dispose();
        """)]
    public async Task CorrectHandlerStaysSilent(string body) =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync(Rent + body));

    [Fact]
    public async Task NullableTransferConditionalDisposeInTryStaysSilent() =>
        Assert.Empty(await FlowGapTestSource.DiagnosticsAsync(
            """
            using NativeConcurrentPool<int> concurrent = new();
            NativeTransfer<int>? held = concurrent.RentTransferable(1, 1);
            try
            {
                held?.Dispose();
            }
            catch (InvalidOperationException)
            {
                Log();
            }
            """));
}
