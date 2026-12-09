using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class StarAnalysisPipelineTests
{
    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(800, false)]
    [InlineData(800, true)]
    public void StarFrameAnalyzer_PreservesPreprocessingAndDoesNotMutateInput(int size, bool insideFocus)
    {
        using var image = new Mat(size, size, MatType.CV_8UC3, Scalar.Black);
        Cv2.Circle(image, new Point(size / 2, size / 2), size * 3 / 10, Scalar.White, -1);
        Cv2.Circle(image, new Point(size * 55 / 100, size / 2), size / 10, Scalar.Black, -1);
        using var original = image.Clone();
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        int blur = size <= 640 ? 5 : 7;
        Cv2.GaussianBlur(gray, gray, new Size(blur, blur), 0);
        Cv2.Normalize(gray, gray, 0, 255, NormTypes.MinMax);
        var expected = Assert.IsType<CollimationCircles.Models.StarWavefront>(
            OpticalAxisService.AnalyzeStarWavefrontTyped(gray, insideFocus));

        var (wavefront, circles) = StarFrameAnalyzer.Analyze(image, insideFocus);

        Assert.Equal(expected, wavefront);
        Assert.Equal(insideFocus, wavefront!.InsideFocus);
        Assert.InRange(wavefront.ComaMagnitude, 0.15, 0.19);
        Assert.InRange(wavefront.GeometricX, size / 2.0 - 1, size / 2.0 + 1);
        Assert.InRange(wavefront.CentroidX, size * 0.55 - 1, size * 0.55 + 1);
        Assert.Equal(2, circles.Count);
        Assert.Equal(0, Cv2.Norm(original, image, NormTypes.L2));
    }

    [Fact]
    public void StarFrameAnalyzer_BlankFrameHasNoWavefrontOrCircles()
    {
        using var image = new Mat(200, 200, MatType.CV_8UC3, Scalar.Black);
        var (wavefront, circles) = StarFrameAnalyzer.Analyze(image, false);
        Assert.Null(wavefront);
        Assert.Empty(circles);
    }

    [Theory]
    [InlineData(false, "CW", "CCW")]
    [InlineData(true, "CCW", "CW")]
    public void DefocusedStar_FocusSideAndScrewRotationDetermineGuidance(bool insideFocus, string firstDirection, string oppositeDirection)
    {
        using var image = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(image, new Point(100, 100), 60, Scalar.White, -1);
        Cv2.Circle(image, new Point(110, 100), 20, Scalar.Black, -1);

        var result = OpticalAxisService.AnalyzeStarWavefront(image, insideFocus);

        Assert.NotNull(result);
        Assert.Equal(100, result["GeometricX"], 1);
        Assert.Equal(100, result["GeometricY"], 1);
        Assert.Equal(110, result["CentroidX"], 1);
        Assert.Equal(100, result["CentroidY"], 1);
        Assert.InRange(result["ComaMagnitude"], 0.16, 0.18);
        Assert.Equal(insideFocus ? 1 : 0, result["InsideFocus"]);

        var adjustments = OpticalAxisService.CalculateScrewAdjustments(result["ComaMagnitude"], result["ComaAngle"], -90, 4, sensitivity: 1);

        Assert.Equal(4, adjustments.Count);
        Assert.Equal(firstDirection, adjustments[0].Direction);
        Assert.Equal(oppositeDirection, adjustments[2].Direction);
        Assert.Equal(result["ComaMagnitude"], adjustments[0].Turns, 6);
        Assert.Equal(result["ComaMagnitude"], adjustments[2].Turns, 6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedResult_PreservesPublicDictionaryFieldsAndValues(bool insideFocus)
    {
        using var image = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(image, new Point(100, 100), 60, Scalar.White, -1);
        Cv2.Circle(image, new Point(110, 100), 20, Scalar.Black, -1);
        var result = Assert.IsType<CollimationCircles.Models.StarWavefront>(OpticalAxisService.AnalyzeStarWavefrontTyped(image, insideFocus));
        var legacy = Assert.IsType<Dictionary<string, double>>(OpticalAxisService.AnalyzeStarWavefront(image, insideFocus));
        var expected = new Dictionary<string, double>
        {
            ["ComaMagnitude"] = result.ComaMagnitude,
            ["ComaAngle"] = result.ComaAngle,
            ["InsideFocus"] = result.InsideFocus ? 1 : 0,
            ["OffsetPx"] = result.OffsetPx,
            ["CentroidX"] = result.CentroidX,
            ["CentroidY"] = result.CentroidY,
            ["GeometricX"] = result.GeometricX,
            ["GeometricY"] = result.GeometricY,
            ["Radius"] = result.Radius,
            ["ShadowRadius"] = result.ShadowRadius
        };
        Assert.Equal(expected.OrderBy(pair => pair.Key), legacy.OrderBy(pair => pair.Key));
        Assert.Equal(insideFocus, result.InsideFocus);
        Assert.Equal(result.ComaMagnitude, result.Offset.Magnitude);
        Assert.Equal(result.ComaAngle, result.Offset.AngleDegrees);
        Assert.Equal(result.OffsetPx, result.Offset.OffsetPx);
        Assert.InRange(result.OffsetPx, 9.9, 10.1);
        Assert.InRange(result.ShadowRadius, 19, 21);
    }

    [Fact]
    public void EmptyImage_DoesNotProduceWavefront()
    {
        using var image = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);

        Assert.Null(OpticalAxisService.AnalyzeStarWavefront(image));
        Assert.Null(OpticalAxisService.AnalyzeStarWavefrontTyped(image));
    }
}
