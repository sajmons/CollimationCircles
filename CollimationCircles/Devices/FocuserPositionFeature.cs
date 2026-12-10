using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

// Position is null for relative-only focusers. Limits use device-native steps and are inclusive when known.
internal sealed record FocuserPositionState
{
    public long? Position { get; }
    public bool IsAbsolute { get; }
    public FocuserMotionLimits Limits { get; }

    public FocuserPositionState(long? position, bool isAbsolute, FocuserMotionLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (position.HasValue && !isAbsolute)
            throw new ArgumentException("A relative-only focuser has no position.", nameof(position));
        Position = position;
        IsAbsolute = isAbsolute;
        Limits = limits;
    }
}

internal interface IFocuserPositionFeature
{
    DeviceIdentity Identity { get; }

    // Reads fresh values for the current session; throws when they cannot be read or the device is no longer available.
    Task<FocuserPositionState> ReadAsync(CancellationToken cancellationToken);
}
