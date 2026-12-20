using System;

namespace CollimationCircles.Models;

internal sealed record CollimationAnalysisResult
{
    public long SourceGeneration { get; }
    public long FrameSequence { get; }
    public int Binning { get; }
    public CollimationAnalysisMode Mode { get; }
    public long FocusRevision { get; }
    public string Description { get; }
    public ScrewOffsetMeasurement? Measurement { get; }
    public OverlayAlignment? Alignment { get; }
    // Outer radius of the defocused star disc in frame pixels; null when no star was measured.
    public double? StarRadiusPx { get; }

    public CollimationAnalysisResult(
        CollimationAnalysisInput input,
        string description,
        ScrewOffsetMeasurement? measurement,
        OverlayAlignment? alignment,
        double? starRadiusPx = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(description);
        SourceGeneration = input.SourceGeneration;
        FrameSequence = input.FrameSequence;
        Binning = input.Binning;
        Mode = input.Mode;
        FocusRevision = input.FocusRevision;
        Description = description;
        Measurement = measurement;
        Alignment = alignment;
        StarRadiusPx = starRadiusPx;
    }
}
