using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class ClassicCircleDetectionTests
{
    [Fact]
    public void NestedOffsetCircles_ReturnDistinctSubpixelGeometryWithoutChangingInput()
    {
        using var image = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
        Cv2.Circle(image, new Point(120, 110), 80, Scalar.White, -1);
        Cv2.Circle(image, new Point(130, 110), 30, Scalar.Black, -1);
        using var original = image.Clone();

        var circles = ClassicCircleDetector.Detect(image).OrderByDescending(circle => circle.ExactRadius).ToArray();

        Assert.Equal(2, circles.Length);
        Assert.InRange(circles[0].CenterX, 119, 121);
        Assert.InRange(circles[0].CenterY, 109, 111);
        Assert.InRange(circles[0].ExactRadius, 78, 82);
        Assert.InRange(circles[1].CenterX, 129, 131);
        Assert.InRange(circles[1].CenterY, 109, 111);
        Assert.InRange(circles[1].ExactRadius, 28, 32);
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
    }

    [Fact]
    public void BlankFrame_ReturnsNoCircles()
    {
        using var image = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
        Assert.Empty(ClassicCircleDetector.Detect(image));
    }
}