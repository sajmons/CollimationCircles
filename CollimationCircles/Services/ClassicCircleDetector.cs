using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using static CollimationCircles.Services.ImageAnalysisService;

namespace CollimationCircles.Services;

internal static class ClassicCircleDetector
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private const int ReferenceWidth = 640;
    private const int MaxDetectedCircles = 8;
    private const double MinCircleRadiusFraction = 20.0 / ReferenceWidth;
    private const double MinEdgeSupport = 0.6;

    internal static double ScaleOf(Mat image) => Math.Max(1.0, (double)image.Width / ReferenceWidth);

    internal static int OddKernel(int baseSize, double scale)
    {
        int k = (int)Math.Round(baseSize * scale);
        return k % 2 == 0 ? k + 1 : k;
    }

    private static double EdgeSupport(Mat edges, double cx, double cy, double radius)
    {
        const int samples = 90;
        int hits = 0;
        for (int i = 0; i < samples; i++)
        {
            double a = 2 * Math.PI * i / samples;
            int x = (int)Math.Round(cx + radius * Math.Cos(a));
            int y = (int)Math.Round(cy + radius * Math.Sin(a));
            if (x >= 0 && y >= 0 && x < edges.Width && y < edges.Height && edges.At<byte>(y, x) > 0)
            {
                hits++;
            }
        }

        return (double)hits / samples;
    }

    internal static List<Circle> Detect(Mat image)
    {
        using var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Normalize(gray, gray, 0, 255, NormTypes.MinMax);
        double scale = ScaleOf(image);
        int blurK = OddKernel(7, scale);
        Cv2.GaussianBlur(gray, gray, new Size(blurK, blurK), 2 * scale);

        double minRadius = Math.Max(10, image.Width * MinCircleRadiusFraction);
        double maxRadius = image.Width / 2.0;
        var candidates = new List<(Circle Circle, double Area)>();

        // Edge map used to verify that a candidate circle lies on a real image edge.
        using var edges = new Mat();
        Cv2.Canny(gray, edges, 30, 90);
        using var edgeKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.Dilate(edges, edges, edgeKernel);

        // Nested tube edges differ in brightness
        var masks = new List<Mat>();
        for (int level = 25; level <= 225; level += 25)
        {
            var m = new Mat();
            Cv2.Threshold(gray, m, level, 255, ThresholdTypes.Binary);
            var mi = new Mat();
            Cv2.BitwiseNot(m, mi);
            masks.Add(m);
            masks.Add(mi);
        }

        foreach (var mask in masks)
        {
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                if (contour.Length < 5)
                {
                    continue;
                }

                var box = Cv2.BoundingRect(contour);
                if (box.Left <= 1 || box.Top <= 1 || box.Right >= image.Width - 1 || box.Bottom >= image.Height - 1)
                {
                    continue;
                }

                var hull = Cv2.ConvexHull(contour);
                double hullArea = Cv2.ContourArea(hull);
                if (hullArea < Math.PI * minRadius * minRadius)
                {
                    continue;
                }

                Cv2.MinEnclosingCircle(hull, out var enclosingCenter, out float enclosingRadius);
                double circleArea = Math.PI * enclosingRadius * enclosingRadius;
                if (enclosingRadius < minRadius || enclosingRadius > maxRadius || hullArea / circleArea < 0.85)
                {
                    continue;
                }

                var ellipse = Cv2.FitEllipse(hull);
                double major = Math.Max(ellipse.Size.Width, ellipse.Size.Height);
                double minor = Math.Min(ellipse.Size.Width, ellipse.Size.Height);
                if (major <= 0 || minor / major < 0.85)
                {
                    continue;
                }

                double radiusFit = (major + minor) / 4.0;
                if (EdgeSupport(edges, ellipse.Center.X, ellipse.Center.Y, radiusFit) < MinEdgeSupport)
                {
                    continue;
                }

                candidates.Add((new Circle
                {
                    X = (int)Math.Round(ellipse.Center.X),
                    Y = (int)Math.Round(ellipse.Center.Y),
                    Radius = (int)Math.Round((major + minor) / 4.0),
                    Votes = 0,
                    CenterX = ellipse.Center.X,
                    CenterY = ellipse.Center.Y,
                    ExactRadius = radiusFit
                }, hullArea));
            }
        }

        foreach (var m in masks)
        {
            m.Dispose();
        }

        int mergeTolerance = (int)Math.Round(6 * scale);
        var circles = new List<Circle>();
        foreach (var (circle, _) in candidates.OrderByDescending(c => c.Area))
        {
            bool duplicate = circles.Any(e =>
                Math.Abs(e.X - circle.X) <= mergeTolerance && Math.Abs(e.Y - circle.Y) <= mergeTolerance && Math.Abs(e.Radius - circle.Radius) <= mergeTolerance);
            if (!duplicate)
            {
                circles.Add(circle);
            }

            if (circles.Count >= MaxDetectedCircles)
            {
                break;
            }
        }

        logger.Debug($"Contour detection found {circles.Count} circle(s) on {image.Width}x{image.Height} image");
        return circles;
    }
}