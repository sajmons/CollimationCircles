using System;
using System.Collections.Generic;

namespace CollimationCircles.Models;

internal sealed record ScrewOffsetMeasurement(double Magnitude, double AngleDegrees, double? OffsetPx)
{
    public static ScrewOffsetMeasurement? FromAnalysis(IReadOnlyDictionary<string, double>? result)
    {
        if (result is null) return null;
        if (!result.TryGetValue("ComaMagnitude", out var magnitude) || !result.TryGetValue("ComaAngle", out var angle))
            throw new InvalidOperationException("Analysis result does not contain a screw offset measurement.");
        return new ScrewOffsetMeasurement(magnitude, angle, result.TryGetValue("OffsetPx", out var offset) ? offset : null);
    }

    public (double X, double Y) ToCartesian()
    {
        double radians = AngleDegrees * Math.PI / 180.0;
        return (Magnitude * Math.Cos(radians), Magnitude * Math.Sin(radians));
    }
}
