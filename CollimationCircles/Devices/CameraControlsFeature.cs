using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal sealed record CameraGainRange(int Min, int Max, int Current);

internal sealed record CameraExposureRange(double MinSeconds, double MaxSeconds);

// Gain is null when the camera exposes no readable gain metadata.
internal sealed record CameraControlCapabilities(int MaxBinning, CameraGainRange? Gain, CameraExposureRange Exposure);

// The values a camera starts with, shared by whoever applies them to the device and whoever shows them in the UI.
internal sealed record CameraControlDefaults(int Binning, double Gain, double ExposureSeconds)
{
    internal const int DefaultBinning = 2;
    internal const double DefaultExposureSeconds = 1;

    public static CameraControlDefaults From(CameraControlCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return new CameraControlDefaults(
            Math.Clamp(DefaultBinning, 1, Math.Max(1, capabilities.MaxBinning)),
            capabilities.Gain?.Current ?? 0,
            Math.Clamp(DefaultExposureSeconds, capabilities.Exposure.MinSeconds, capabilities.Exposure.MaxSeconds));
    }
}

internal interface ICameraControlsFeature
{
    DeviceIdentity Identity { get; }

    // Missing optional properties fall back to defaults; cancellation and endpoint changes throw.
    Task<CameraControlCapabilities> ReadCapabilitiesAsync(CancellationToken cancellationToken);
}
