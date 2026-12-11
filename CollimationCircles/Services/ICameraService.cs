using CollimationCircles.Models;
using OpenCvSharp;
using System;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    public interface ICameraService
    {
        public string FullAddress { get; set; }
        public bool IsAvailable { get; }
        public bool IsPlaying { get; }
        public Task Play(Camera camera);
        public Task Stop(Camera camera);
        // Applies a control to the camera that is playing; ignored when no session is active.
        public void SetControl(ControlType control, double value, Camera camera);
        public string DefaultAddress(Camera camera);
        public Task<byte[]?> TakeSnapshotImageAsync();
        // Each non-null result is an independent image owned and disposed by the caller.
        public Mat? GetLatestFrame();
        // The generation and image are captured atomically; the caller owns the returned image.
        public Mat? GetLatestFrame(out long generation);
        public bool TryUseGeneration(long generation, Action action);

        // State changes and progress are raised on the UI thread; a frame is raised synchronously on the capturing thread and must be cloned to be kept.
        // Anything belonging to a generation that is no longer current is never raised.
        public event Action<CameraStateChange>? StateChanged;
        public event Action<CameraFrameNotice>? FrameReceived;
        public event Action<CameraCaptureProgress>? CaptureProgressChanged;
        // The pixel size in micrometers read from the camera that is currently streaming.
        public event Action<double>? PixelSizeReported;
    }
}
