using Avalonia;
using CollimationCircles.Views;

namespace CollimationCircles.Tests;

public class OverlayTransformTests
{
    [Theory]
    [InlineData(0, 0, 0, 500, 400)]
    [InlineData(140, 10, -20, 370, 380)]
    public void OverlayCenterIncludesDockingAndGlobalOffsets(
        int dockedWidth, double offsetX, double offsetY, double expectedX, double expectedY)
    {
        var (translation, global) = OverlayTransform.Create(1000, 800, dockedWidth, 2, 90, offsetX, offsetY);

        var center = new Point(0, 0).Transform(translation * global);

        Assert.Equal(expectedX, center.X, 8);
        Assert.Equal(expectedY, center.Y, 8);
    }

    [Theory]
    [InlineData(1, 0, 10, 5, 380, 385)]
    [InlineData(2, 90, 10, 5, 360, 400)]
    [InlineData(0.5, -90, 10, 5, 372.5, 375)]
    public void ScaleAndRotationAreAppliedAroundTheOffsetCenter(
        double scale, double angle, double x, double y, double expectedX, double expectedY)
    {
        var (translation, global) = OverlayTransform.Create(1000, 800, 140, scale, angle, 10, -20);

        var point = new Point(x, y).Transform(translation * global);

        Assert.Equal(expectedX, point.X, 8);
        Assert.Equal(expectedY, point.Y, 8);
    }
}
