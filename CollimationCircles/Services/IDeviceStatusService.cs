using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

internal enum DeviceStatusKind
{
    Camera,
    Telescope,
    Focuser
}

internal interface IDeviceStatusService
{
    // Transitional bridge for the existing address and device-number model, not the provider identity contract.
    // Transport and response failures use DeviceStatusException; requested cancellation propagates.
    Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token);
    Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token);
    Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token);
}

internal sealed class DeviceStatusException : Exception
{
    public DeviceStatusException(string message) : base(message) { }
    public DeviceStatusException(string message, Exception innerException) : base(message, innerException) { }
}