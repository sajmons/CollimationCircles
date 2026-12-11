using OpenCvSharp;

namespace CollimationCircles.Services
{
    public enum CameraState
    {
        Opening,
        Playing,
        Stopping,
        StopFailed,
        Stopped
    }

    public readonly record struct CameraStateChange(CameraState State, bool Failed = false);

    public enum CameraCaptureStage
    {
        Idle,
        Exposing,
        Downloading,
        Processing
    }

    public record CameraCaptureProgress(CameraCaptureStage Stage, double Progress, string Status, bool IsActive);

    /// <summary>
    /// A frame accepted for the current image session. The publisher owns <see cref="Image"/> and it is valid only
    /// during the notification, so a subscriber that keeps it must clone it. <see cref="Display"/> is false when
    /// the source is already visible on screen and only the overlay is drawn.
    /// </summary>
    public readonly record struct CameraFrameNotice(Mat Image, long Generation, bool Display);
}
