using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace CollimationCircles.Devices;

internal enum DeviceKind
{
    Unknown,
    Camera,
    Telescope,
    Focuser
}

internal enum DeviceConnectionState
{
    Unknown,
    Disconnected,
    Connected
}

internal enum DeviceActivityState
{
    Unknown,
    Idle,
    Busy
}

internal enum CapabilitySupport
{
    Unknown,
    Unsupported,
    Supported
}

internal enum DeviceCapability
{
    ImageCapture,
    ContinuousMountMotion,
    StopMountMotion,
    MountTracking,
    MountParking,
    AbsoluteFocusMovement,
    RelativeFocusMovement,
    HaltFocusMovement
}

internal sealed class DeviceState
{
    public DeviceIdentity Identity { get; }
    public string Name { get; }
    public DeviceKind Kind { get; }
    public DeviceConnectionState Connection { get; }
    public DeviceActivityState Activity { get; }
    public bool HasError { get; }
    public ImmutableDictionary<DeviceCapability, CapabilitySupport> Capabilities { get; }

    public DeviceState(
        DeviceIdentity identity,
        DeviceConnectionState connection,
        DeviceActivityState activity,
        bool hasError,
        IEnumerable<KeyValuePair<DeviceCapability, CapabilitySupport>> capabilities)
        : this(identity, string.Empty, DeviceKind.Unknown, connection, activity, hasError, capabilities) { }

    public DeviceState(
        DeviceIdentity identity,
        string name,
        DeviceKind kind,
        DeviceConnectionState connection,
        DeviceActivityState activity,
        bool hasError,
        IEnumerable<KeyValuePair<DeviceCapability, CapabilitySupport>> capabilities)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(capabilities);
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (!Enum.IsDefined(connection)) throw new ArgumentOutOfRangeException(nameof(connection));
        if (!Enum.IsDefined(activity)) throw new ArgumentOutOfRangeException(nameof(activity));

        var builder = ImmutableDictionary.CreateBuilder<DeviceCapability, CapabilitySupport>();
        foreach (var (capability, support) in capabilities)
        {
            if (!Enum.IsDefined(capability)) throw new ArgumentOutOfRangeException(nameof(capabilities));
            if (!Enum.IsDefined(support)) throw new ArgumentOutOfRangeException(nameof(capabilities));
            builder.Add(capability, support);
        }

        Identity = identity;
        Name = name;
        Kind = kind;
        Connection = connection;
        Activity = activity;
        HasError = hasError;
        Capabilities = builder.ToImmutable();
    }

    public CapabilitySupport GetSupport(DeviceCapability capability)
    {
        if (!Enum.IsDefined(capability)) throw new ArgumentOutOfRangeException(nameof(capability));
        return Capabilities.TryGetValue(capability, out var support) ? support : CapabilitySupport.Unknown;
    }
}
