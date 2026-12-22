using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using static CollimationCircles.Services.OpticalAxisService;

namespace CollimationCircles.Services;

internal sealed class ScrewGuidanceContext
{
    public double DeadZonePx { get; }
    public int ScrewCount { get; }
    public double RotationAngle { get; }
    public ImmutableArray<(double X, double Y)>? CalibrationResponse { get; }
    public bool Guided { get; }

    public ScrewGuidanceContext(double deadZonePx, int screwCount, double rotationAngle,
        IEnumerable<(double X, double Y)>? calibrationResponse, bool guided)
    {
        DeadZonePx = deadZonePx;
        ScrewCount = screwCount;
        RotationAngle = rotationAngle;
        CalibrationResponse = calibrationResponse?.ToImmutableArray();
        Guided = guided;
    }
}

internal sealed class ScrewGuidanceInput
{
    public double ComaMagnitude { get; }
    public double ComaAngle { get; }
    public double? OffsetPx { get; }
    public ScrewGuidanceContext Context { get; }

    public ScrewGuidanceInput(double comaMagnitude, double comaAngle, double? offsetPx, ScrewGuidanceContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ComaMagnitude = comaMagnitude;
        ComaAngle = comaAngle;
        OffsetPx = offsetPx;
        Context = context;
    }
}

internal static class ScrewGuidanceCalculator
{
    private const double MaxGuidedStepTurns = 0.125;

    // The pixel dead zone is derived from a focal-plane tolerance and can exceed a defocused disc's size, so it must never hide a large relative offset.
    private const double MaxMinimalRelativeOffset = 0.02;

    public static List<ScrewAdjustment> Calculate(ScrewGuidanceInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        double radians = input.ComaAngle * Math.PI / 180.0;
        double x = input.ComaMagnitude * Math.Cos(radians);
        double y = input.ComaMagnitude * Math.Sin(radians);
        var context = input.Context;
        var response = context.CalibrationResponse;
        List<ScrewAdjustment>? adjustments = response is { } calibrated
            ? CalculateCalibratedAdjustments(x, y, calibrated)
            : null;
        adjustments ??= CalculateScrewAdjustments(input.ComaMagnitude, input.ComaAngle, context.RotationAngle, context.ScrewCount);

        if (!context.Guided) return adjustments;

        IReadOnlyList<(double X, double Y)> guidedResponse = response is { } values
            ? values
            : BuildEstimatedResponse(context.RotationAngle, context.ScrewCount);
        var best = CalculateBestSubsetAdjustment(x, y, guidedResponse) ?? adjustments;
        double maxTurns = best.Where(a => a.Direction != "Fixed").Select(a => a.Turns).DefaultIfEmpty(0).Max();
        double factor = maxTurns > MaxGuidedStepTurns ? MaxGuidedStepTurns / maxTurns : 1.0;
        adjustments = best.Select(a => a.Direction == "Fixed"
            ? a
            : new ScrewAdjustment { Id = a.Id, Direction = a.Direction, Magnitude = a.Magnitude * factor, Turns = a.Turns * factor }).ToList();

        if (input.OffsetPx is double offset && offset < context.DeadZonePx && input.ComaMagnitude < MaxMinimalRelativeOffset)
        {
            adjustments = adjustments.Select(a => new ScrewAdjustment { Id = a.Id, Direction = "Fixed", Magnitude = 0, Turns = 0 }).ToList();
        }
        return adjustments;
    }
}
