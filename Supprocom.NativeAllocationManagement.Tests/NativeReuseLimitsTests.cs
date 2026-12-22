namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class NativeReuseLimitsTests
{
    [Fact]
    public void WithoutSettingsTheLimitsHaveTheirDefaults()
    {
        Assert.Equal(1L << 20, NativeReuseLimits.ThreadReuseLimitBytes);
        Assert.Equal(512L << 10, NativeReuseLimits.NestedReuseLimitBytes);
        Assert.Equal((nuint)256 << 10, NativeReuseLimits.LargeBlockMinimumBytes);
        Assert.Equal((nuint)64 << 20, NativeReuseLimits.LargeBlockLimitBytes);
        Assert.Equal(32, NativeReuseLimits.LargeBlockCapacity);
        Assert.Equal(7UL, NativeReuseLimits.Parse("Setting", value: null, fallback: 7, minimum: 0, maximum: 10));
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4096L)]
    [InlineData("4096")]
    public void AValueIsANumberOrAString(object value) =>
        Assert.Equal(4096UL, NativeReuseLimits.Parse("Setting", value, fallback: 7, minimum: 0, maximum: 8192));

    [Theory]
    [InlineData("many")]
    [InlineData(1.5)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2147483648L)]
    public void AValueThatIsNotAWholeNumberInRangeThrows(object value)
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
            () => NativeReuseLimits.Parse("Setting", value, fallback: 7, minimum: 1, maximum: int.MaxValue));
        Assert.Contains("Supprocom.NativeAllocationManagement.Setting", exception.Message, StringComparison.Ordinal);
        Assert.Contains(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"'{value}'"),
            exception.Message,
            StringComparison.Ordinal);
    }
}
