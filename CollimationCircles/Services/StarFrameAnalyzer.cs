using CollimationCircles.Models;
using OpenCvSharp;
using System.Collections.Generic;
using static CollimationCircles.Services.ClassicCircleDetector;
using static CollimationCircles.Services.ImageAnalysisService;

namespace CollimationCircles.Services;

internal static class StarFrameAnalyzer
{
    internal static (StarWavefront? Wavefront, List<Circle> Circles) Analyze(Mat image, bool insideFocus)
    {
        using Mat gray = new();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        int blur = OddKernel(5, ScaleOf(image));
        Cv2.GaussianBlur(gray, gray, new Size(blur, blur), 0);
        Cv2.Normalize(gray, gray, 0, 255, NormTypes.MinMax);

        var wavefront = OpticalAxisService.AnalyzeStarWavefrontTyped(gray, insideFocus);
        var circles = Detect(image);
        return (wavefront, circles);
    }
}