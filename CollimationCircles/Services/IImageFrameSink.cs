using OpenCvSharp;

namespace CollimationCircles.Services;

// What an image source session reports to the consumer of its generation. Anything reported for a generation that is no longer current is dropped.
internal interface IImageFrameSink
{
    // The publisher keeps ownership of the frame; the sink copies what it keeps. A sequence of 0 means the source does not number frames.
    void PublishFrame(long generation, Mat frame, long sequence = 0, int binning = 0, bool display = true);
    void ReportProgress(long generation, CameraCaptureProgress progress);
    void ReportPixelSize(long generation, double micrometers);
    // The capture ended abnormally; the sink treats the stop as unconfirmed until the session is stopped.
    void ReportFailure(long generation);
}
