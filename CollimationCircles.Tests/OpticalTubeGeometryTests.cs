using CollimationCircles.Services;
using static CollimationCircles.Services.ImageAnalysisService;

namespace CollimationCircles.Tests;

public class OpticalTubeGeometryTests
{
    [Fact]
    public void Calculate_UsesExtremeExactRadiiAndSubpixelCenters()
    {
        Circle[] circles =
        [
            new() { X = 50, Y = 40, Radius = 10, CenterX = 53.5, CenterY = 44.5, ExactRadius = 9 },
            new() { X = 51, Y = 42, Radius = 200, CenterX = 51.5, CenterY = 42.5, ExactRadius = 20 },
            new() { X = 52, Y = 43, Radius = 5, CenterX = 50.5, CenterY = 40.5, ExactRadius = 40 }
        ];

        var result = Assert.IsType<OpticalTubeGeometryResult>(OpticalTubeGeometry.Calculate(circles, 300, 240));

        Assert.Equal(0.125, result.Magnitude, 10);
        Assert.Equal(Math.Atan2(4, 3) * 180 / Math.PI, result.AngleDegrees, 10);
        Assert.Equal(5, result.OffsetPx, 10);
        Assert.Equal(result.Magnitude, result.Measurement.Magnitude);
        Assert.Equal(result.AngleDegrees, result.Measurement.AngleDegrees);
        Assert.Equal(5, result.Measurement.OffsetPx);
        Assert.Equal(50.5, result.Alignment.CenterX);
        Assert.Equal(40.5, result.Alignment.CenterY);
        Assert.Equal(300, result.Alignment.ImageWidth);
        Assert.Equal(240, result.Alignment.ImageHeight);
        Assert.Equal((52, 43, 50, 40), (result.OuterX, result.OuterY, result.InnerX, result.InnerY));
    }

    [Fact]
    public void Calculate_FewerThanTwoCircles_ReturnsNoGeometry()
    {
        Assert.Null(OpticalTubeGeometry.Calculate([], 100, 100));
        Assert.Null(OpticalTubeGeometry.Calculate([new Circle { Radius = 10 }], 100, 100));
    }

    [Fact]
    public void Calculate_SmallOuterRadius_PreservesMinimumNormalization()
    {
        Circle[] circles =
        [
            new() { CenterX = 5, CenterY = 10, ExactRadius = 0.5 },
            new() { CenterX = 5, CenterY = 8, ExactRadius = 0.25 }
        ];

        var result = Assert.IsType<OpticalTubeGeometryResult>(OpticalTubeGeometry.Calculate(circles, 20, 20));
        Assert.Equal(2, result.Magnitude, 10);
        Assert.Equal(-90, result.AngleDegrees, 10);
        Assert.Equal(2, result.OffsetPx, 10);
    }

    [Fact]
    public void Calculate_EqualRadii_UsesFirstCircleForBothExtremes()
    {
        Circle[] circles =
        [
            new() { X = 10, Y = 15, CenterX = 10.5, CenterY = 15.5, ExactRadius = 20 },
            new() { X = 20, Y = 25, CenterX = 20.5, CenterY = 25.5, ExactRadius = 20 }
        ];

        var result = Assert.IsType<OpticalTubeGeometryResult>(OpticalTubeGeometry.Calculate(circles, 100, 100));
        Assert.Equal(0, result.Magnitude);
        Assert.Equal(0, result.AngleDegrees);
        Assert.Equal(0, result.OffsetPx);
        Assert.Equal((10, 15, 10, 15), (result.OuterX, result.OuterY, result.InnerX, result.InnerY));
        Assert.Equal(10.5, result.Alignment.CenterX);
        Assert.Equal(15.5, result.Alignment.CenterY);
    }
}