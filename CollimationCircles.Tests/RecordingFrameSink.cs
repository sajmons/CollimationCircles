using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

internal sealed class RecordingFrameSink : IImageFrameSink
{
    private readonly object gate = new();
    private readonly List<(long Generation, int Width, int Height, long Sequence, int Binning, bool Display)> frames = [];

    public IReadOnlyList<(long Generation, int Width, int Height, long Sequence, int Binning, bool Display)> Frames
    {
        get { lock (gate) return frames.ToArray(); }
    }

    public void PublishFrame(long generation, Mat frame, long sequence = 0, int binning = 0, bool display = true)
    {
        lock (gate) frames.Add((generation, frame.Width, frame.Height, sequence, binning, display));
    }

    public void ReportProgress(long generation, CameraCaptureProgress progress) { }

    public void ReportPixelSize(long generation, double micrometers) { }

    public void ReportFailure(long generation) { }
}
