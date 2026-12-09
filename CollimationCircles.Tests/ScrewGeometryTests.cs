using CollimationCircles.Services;

namespace CollimationCircles.Tests;

public class ScrewGeometryTests
{
    [Fact]
    public void CalculateScrewAdjustments_UsesScrewCountRotationAndNumbering()
    {
        var adjustments = OpticalAxisService.CalculateScrewAdjustments(0.1, 90, 0, 4, sensitivity: 1);

        Assert.Equal(4, adjustments.Count);
        Assert.Equal(new[] { 1, 2, 3, 4 }, adjustments.Select(adjustment => adjustment.Id));
        Assert.Equal("CW", adjustments[0].Direction);
        Assert.Equal(0.1, adjustments[0].Turns, 10);
        Assert.Equal("CCW", adjustments[2].Direction);
        Assert.Equal(0.1, adjustments[2].Turns, 10);

        var rotated = OpticalAxisService.CalculateScrewAdjustments(0.1, 90, 180, 4, sensitivity: 1);

        Assert.Equal("CCW", rotated[0].Direction);
        Assert.Equal(0.1, rotated[0].Turns, 10);
        Assert.Equal("CW", rotated[2].Direction);
        Assert.Equal(0.1, rotated[2].Turns, 10);
    }

    [Fact]
    public void CalculateScrewAdjustments_AlignedStarLeavesAllScrewsFixed()
    {
        var adjustments = OpticalAxisService.CalculateScrewAdjustments(0.0005, 135, 60, 3);

        Assert.Equal(3, adjustments.Count);
        Assert.Equal(new[] { 1, 2, 3 }, adjustments.Select(adjustment => adjustment.Id));
        Assert.All(adjustments, adjustment =>
        {
            Assert.Equal("Fixed", adjustment.Direction);
            Assert.Equal(0, adjustment.Turns);
            Assert.Equal(0, adjustment.Magnitude);
        });
    }
}
