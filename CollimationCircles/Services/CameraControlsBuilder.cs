using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;

namespace CollimationCircles.Services;

internal static class CameraControlsBuilder
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    public static List<ICameraControl> Build(Camera camera, CameraControlCapabilities capabilities)
    {
        var defaults = CameraControlDefaults.From(capabilities);
        var controls = new List<ICameraControl>();

        var bin = new CameraControl(ControlType.Binning, camera);
        bin.ApplyDiscoveredState(1, Math.Max(1, capabilities.MaxBinning), 1, defaults.Binning, defaults.Binning, false, false, string.Empty, ControlValueType.Int);
        controls.Add(bin);

        if (capabilities.Gain is { } range)
        {
            var gain = new CameraControl(ControlType.Gain, camera);
            gain.ApplyDiscoveredState(range.Min, range.Max, 1, range.Min, defaults.Gain, false, false, string.Empty, ControlValueType.Int);
            controls.Add(gain);
        }
        else
        {
            logger.Info("Alpaca camera does not expose readable gain metadata, gain control will not be shown.");
        }

        var exposure = capabilities.Exposure;
        var exp = new CameraControl(ControlType.ExposureTime, camera);
        exp.ApplyDiscoveredState(exposure.MinSeconds, exposure.MaxSeconds, 0.01, defaults.ExposureSeconds, defaults.ExposureSeconds, false, false, string.Empty, ControlValueType.Int);
        controls.Add(exp);

        return controls;
    }
}
