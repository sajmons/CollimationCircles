using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using static CollimationCircles.Services.ImageAnalysisService;

namespace CollimationCircles.Services;

internal sealed record OpticalTubeGeometryResult(
    double Magnitude, double AngleDegrees, double OffsetPx,
    OverlayAlignment Alignment,
    int OuterX, int OuterY, int InnerX, int InnerY)
{
    public ScrewOffsetMeasurement Measurement => new(Magnitude, AngleDegrees, OffsetPx);
}

internal static class OpticalTubeGeometry
{
    internal static OpticalTubeGeometryResult? Calculate(IReadOnlyCollection<Circle> circles, int imageWidth, int imageHeight)
    {
        ArgumentNullException.ThrowIfNull(circles);
        if (circles.Count < 2) return null;

        var outer = circles.MaxBy(c => c.ExactRadius)!;
        var inner = circles.MinBy(c => c.ExactRadius)!;
        double dx = inner.CenterX - outer.CenterX;
        double dy = inner.CenterY - outer.CenterY;
        double magnitude = Math.Sqrt(dx * dx + dy * dy) / Math.Max(1, outer.ExactRadius);
        double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
        double offsetPx = Math.Sqrt(dx * dx + dy * dy);
        return new OpticalTubeGeometryResult(
            magnitude, angle, offsetPx,
            new OverlayAlignment(outer.CenterX, outer.CenterY, imageWidth, imageHeight),
            outer.X, outer.Y, inner.X, inner.Y);
    }
}