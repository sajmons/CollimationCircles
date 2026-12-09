using CollimationCircles.Models;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CollimationAnalysisResultTests
{
    [Fact]
    public void Result_CarriesAnalysisAndOverlayDataForTheCapturedSource()
    {
        using var frame = new CapturedFrame(new Mat(1, 1, MatType.CV_8UC1), 42, 13);
        var input = new CollimationAnalysisInput(frame, CollimationAnalysisMode.Star, true, 7);
        var measurement = new ScrewOffsetMeasurement(0.25, 30, 12);
        var alignment = new OverlayAlignment(80, 90, 200, 180);

        var result = new CollimationAnalysisResult(input, "analysis", measurement, alignment);
        frame.Dispose();

        Assert.Equal(42, result.SourceGeneration);
        Assert.Equal(13, result.FrameSequence);
        Assert.Equal(CollimationAnalysisMode.Star, result.Mode);
        Assert.Equal(7, result.FocusRevision);
        Assert.Equal("analysis", result.Description);
        Assert.Same(measurement, result.Measurement);
        Assert.Same(alignment, result.Alignment);
    }

    [Fact]
    public void Result_RejectsNullInputAndDescription()
    {
        using var frame = new CapturedFrame(new Mat(1, 1, MatType.CV_8UC1), 1);
        var input = new CollimationAnalysisInput(frame, CollimationAnalysisMode.OpticalTube, false, 0);

        Assert.Throws<ArgumentNullException>(() => new CollimationAnalysisResult(null!, "analysis", null, null));
        Assert.Throws<ArgumentNullException>(() => new CollimationAnalysisResult(input, null!, null, null));
    }
}
