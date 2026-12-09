using CollimationCircles.Models;

namespace CollimationCircles.Services;

internal interface IBufferedCameraFrameSource
{
    CapturedFrame? CaptureLatestFrame();
}
