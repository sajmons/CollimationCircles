using CollimationCircles.Messages;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Linq;

namespace CollimationCircles.Services;

internal interface IAnalysisFrameSource
{
    // Raised on the UI thread, including repeated stops that invalidate an analysis run.
    event Action<bool>? StreamingChanged;
    // Effective pixel binning used for scale and guidance; 1 means unbinned.
    int Binning { get; }
    // The caller owns and disposes any captured frame.
    CapturedFrame? Capture();
    // Invoke the short synchronous action only while the generation is current.
    bool TryUseGeneration(long generation, Action action);
}

internal sealed class CameraFrameSource : IAnalysisFrameSource
{
    private readonly ICameraService camera;
    private readonly Func<Camera?> selectedCamera;

    public CameraFrameSource(ICameraService camera, Func<Camera?> selectedCamera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(selectedCamera);
        this.camera = camera;
        this.selectedCamera = selectedCamera;
        WeakReferenceMessenger.Default.Register<CameraStateMessage>(this, static (recipient, message) =>
        {
            var source = (CameraFrameSource)recipient;
            switch (message.Value)
            {
                case CameraState.Opening:
                case CameraState.Stopping:
                case CameraState.StopFailed:
                case CameraState.Stopped:
                    source.StreamingChanged?.Invoke(false);
                    break;
                case CameraState.Playing:
                    source.StreamingChanged?.Invoke(true);
                    break;
            }
        });
    }

    public event Action<bool>? StreamingChanged;

    public int Binning
    {
        get
        {
            var control = selectedCamera()?.Controls?.FirstOrDefault(c => c.Name == ControlType.Binning);
            return control is null ? 1 : Math.Max(1, (int)Math.Round(control.Value));
        }
    }

    public CapturedFrame? Capture() => Capture(camera);

    public bool TryUseGeneration(long generation, Action action) => camera.TryUseGeneration(generation, action);

    public static CapturedFrame? Capture(ICameraService camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (camera is IBufferedCameraFrameSource bufferedSource)
        {
            return bufferedSource.CaptureLatestFrame();
        }

        var image = camera.GetLatestFrame(out var generation);
        return image is null ? null : new CapturedFrame(image, generation);
    }
}
