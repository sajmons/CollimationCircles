using OpenCvSharp;
using System;

namespace CollimationCircles.Models;

internal enum CollimationAnalysisMode
{
    Star,
    OpticalTube
}

// The caller owns the captured frame and keeps it alive until synchronous analysis has completed.
internal sealed record CollimationAnalysisInput
{
    private readonly CapturedFrame capturedFrame;
    public Mat Frame => capturedFrame.Image;
    public long SourceGeneration => capturedFrame.SourceGeneration;
    public long FrameSequence => capturedFrame.Sequence;
    // Binning the frame was captured with; 0 when the source does not say.
    public int Binning => capturedFrame.Binning;
    public CollimationAnalysisMode Mode { get; }
    public bool IsInsideFocus { get; }
    public long FocusRevision { get; }

    public CollimationAnalysisInput(CapturedFrame frame, CollimationAnalysisMode mode, bool isInsideFocus, long focusRevision)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        capturedFrame = frame;
        Mode = mode;
        IsInsideFocus = isInsideFocus;
        FocusRevision = focusRevision;
    }
}
