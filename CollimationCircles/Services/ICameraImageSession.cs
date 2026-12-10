using CollimationCircles.Devices;
using CollimationCircles.Models;

namespace CollimationCircles.Services;

// Implemented by image source sessions that capture from a camera whose controls the user can change.
internal interface ICameraImageSession
{
    // Both are valid once the session has started.
    int DeviceNumber { get; }
    CameraControlCapabilities Capabilities { get; }

    void SetControl(ControlType controlType, double value);
}
