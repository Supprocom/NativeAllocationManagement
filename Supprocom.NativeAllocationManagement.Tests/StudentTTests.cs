using Supprocom.NativeAllocationManagement.Performance;

namespace Supprocom.NativeAllocationManagement.Tests;

public sealed class StudentTTests
{
    [Theory]
    [InlineData(-1, double.PositiveInfinity)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(1, 12.706)]
    [InlineData(2, 4.303)]
    [InlineData(3, 3.182)]
    [InlineData(4, 2.776)]
    [InlineData(5, 2.571)]
    [InlineData(6, 2.447)]
    [InlineData(7, 2.365)]
    [InlineData(8, 2.306)]
    [InlineData(9, 2.262)]
    [InlineData(10, 2.228)]
    [InlineData(30, 2.042)]
    [InlineData(35, 2.042)]
    [InlineData(61, 2.000)]
    [InlineData(500, 1.980)]
    public void TheRowAtOrBelowTheDegreesOfFreedomDecides(int degreesOfFreedom, double expected) =>
        Assert.Equal(expected, StudentT.Critical95(degreesOfFreedom));
}
