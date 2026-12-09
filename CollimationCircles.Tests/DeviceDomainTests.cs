using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class DeviceDomainTests
{
    [Fact]
    public void Identity_DistinguishesProviderConnectionAndSource()
    {
        var first = new DeviceIdentity(new ConnectionIdentity("provider-a", "server-1"), "device-0");
        Assert.Equal(first, new DeviceIdentity(new ConnectionIdentity("provider-a", "server-1"), "device-0"));
        Assert.NotEqual(first, new DeviceIdentity(new ConnectionIdentity("provider-a", "server-2"), "device-0"));
        Assert.NotEqual(first, new DeviceIdentity(new ConnectionIdentity("provider-b", "server-1"), "device-0"));
        Assert.NotEqual(first, new DeviceIdentity(new ConnectionIdentity("provider-a", "server-1"), "device-1"));
        Assert.NotEqual(first, new DeviceIdentity(new ConnectionIdentity("provider-a", "server-1"), "Device-0"));
    }

    [Fact]
    public void Identity_RejectsMissingComponents()
    {
        Assert.Throws<ArgumentException>(() => new ConnectionIdentity(" ", "server"));
        Assert.Throws<ArgumentException>(() => new ConnectionIdentity("provider", ""));
        Assert.Throws<ArgumentNullException>(() => new DeviceIdentity(null!, "device"));
        Assert.Throws<ArgumentException>(() => new DeviceIdentity(new ConnectionIdentity("provider", "server"), " "));
    }

    [Fact]
    public void State_SeparatesConnectionActivityErrorAndCapabilityKnowledge()
    {
        var identity = new DeviceIdentity(new ConnectionIdentity("provider", "server"), "device");
        var capabilities = new Dictionary<DeviceCapability, CapabilitySupport>
        {
            [DeviceCapability.ContinuousMountMotion] = CapabilitySupport.Supported,
            [DeviceCapability.StopMountMotion] = CapabilitySupport.Unsupported
        };
        var state = new DeviceState(identity, DeviceConnectionState.Unknown, DeviceActivityState.Busy, true, capabilities);
        capabilities[DeviceCapability.ContinuousMountMotion] = CapabilitySupport.Unsupported;
        capabilities[DeviceCapability.MountParking] = CapabilitySupport.Supported;

        Assert.Equal(identity, state.Identity);
        Assert.Equal(DeviceConnectionState.Unknown, state.Connection);
        Assert.Equal(DeviceActivityState.Busy, state.Activity);
        Assert.True(state.HasError);
        Assert.Equal(CapabilitySupport.Supported, state.GetSupport(DeviceCapability.ContinuousMountMotion));
        Assert.Equal(CapabilitySupport.Unsupported, state.GetSupport(DeviceCapability.StopMountMotion));
        Assert.Equal(CapabilitySupport.Unknown, state.GetSupport(DeviceCapability.MountParking));
    }

    [Fact]
    public void State_RejectsInvalidOrDuplicateCapabilityData()
    {
        var identity = new DeviceIdentity(new ConnectionIdentity("provider", "server"), "device");
        var duplicate = new[]
        {
            KeyValuePair.Create(DeviceCapability.ImageCapture, CapabilitySupport.Supported),
            KeyValuePair.Create(DeviceCapability.ImageCapture, CapabilitySupport.Unsupported)
        };
        Assert.Throws<ArgumentException>(() => new DeviceState(identity, DeviceConnectionState.Connected, DeviceActivityState.Idle, false, duplicate));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceState(identity, (DeviceConnectionState)99, DeviceActivityState.Idle, false, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceState(identity, DeviceConnectionState.Unknown, DeviceActivityState.Unknown, false, [KeyValuePair.Create(DeviceCapability.ImageCapture, (CapabilitySupport)99)]));
        Assert.Throws<ArgumentNullException>(() => new DeviceState(identity, null!, DeviceKind.Camera, DeviceConnectionState.Unknown, DeviceActivityState.Unknown, false, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DeviceState(identity, "Camera", (DeviceKind)99, DeviceConnectionState.Unknown, DeviceActivityState.Unknown, false, []));
    }
}
