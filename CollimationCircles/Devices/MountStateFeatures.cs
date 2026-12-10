using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

// Optical parameters in millimetres; null when the device does not report a usable value.
internal sealed record MountOptics(double? FocalLengthMm, double? ApertureMm);

// Null when the device does not report the coordinate.
internal sealed record MountCoordinates(double? RightAscensionHours, double? DeclinationDegrees);

// Tracking and parking, separate from manual motion. Reads and commands throw when the request fails or the device mapping changed
// during it; a successful command only means it was accepted, so callers must read the state back to learn the outcome.
internal interface IMountStateFeature
{
    DeviceIdentity Identity { get; }
    Task<bool> ReadTrackingAsync(CancellationToken cancellationToken);
    Task SetTrackingAsync(bool tracking, CancellationToken cancellationToken);
    Task<bool> ReadParkedAsync(CancellationToken cancellationToken);
    Task ParkAsync(CancellationToken cancellationToken);
    Task UnparkAsync(CancellationToken cancellationToken);
}

// Read-only descriptive data. A property the device does not offer is reported as null; a changed device mapping throws.
internal interface IMountInfoFeature
{
    DeviceIdentity Identity { get; }
    Task<MountOptics> ReadOpticsAsync(CancellationToken cancellationToken);
    Task<MountCoordinates> ReadCoordinatesAsync(CancellationToken cancellationToken);
}
