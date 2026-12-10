using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

// A null camera list makes every discovery request fail.
internal sealed class FakeCameraDiscovery(List<Camera>? cameras) : IAlpacaCameraDiscovery
{
    public int ReadRequests { get; private set; }

    public Task<List<Camera>> DiscoverAsync(string address, int port, CancellationToken cancellationToken)
    {
        Assert.Equal("localhost", address);
        Assert.InRange(port, 11111, 11112);
        return Task.FromResult(cameras ?? throw new InvalidOperationException("Discovery failed"));
    }

    public Task<List<Camera>> ReadConfiguredAsync(string address, int port, CancellationToken cancellationToken)
    {
        ReadRequests++;
        return DiscoverAsync(address, port, cancellationToken);
    }
}

// Stands in for the Alpaca provider so camera control tests need no device.
internal sealed class FakeAlpacaImageSource(List<string>? calls = null) : IImageSourceProvider
{
    public string ProviderId => AlpacaDeviceProvider.Id;
    public List<string> Calls { get; } = calls ?? [];
    public List<(ControlType Control, double Value)> Controls { get; } = [];
    public ImageSourceIdentity? OpenedIdentity { get; private set; }
    public int Opens { get; private set; }
    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public long Generation { get; private set; }
    public bool FailStart { get; set; }
    public bool FailStop { get; set; }

    // When set, opened sessions also expose camera controls like the real Alpaca session does.
    public CameraControlCapabilities? Capabilities { get; set; }
    public int DeviceNumber { get; set; }

    public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
    {
        Opens++;
        OpenedIdentity = identity;
        return Task.FromResult<IImageSourceSession>(Capabilities is null ? new Session(this, identity) : new CameraSession(this, identity));
    }

    private class Session(FakeAlpacaImageSource owner, ImageSourceIdentity identity) : IImageSourceSession
    {
        public ImageSourceIdentity Identity => identity;

        public Task StartAsync(long generation, CancellationToken cancellationToken)
        {
            owner.Calls.Add("alpaca-start");
            owner.Starts++;
            owner.Generation = generation;
            if (owner.FailStart) throw new InvalidOperationException("Alpaca start failed");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            owner.Calls.Add("alpaca-stop");
            owner.Stops++;
            if (owner.FailStop) throw new InvalidOperationException("Alpaca stop failed");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CameraSession(FakeAlpacaImageSource owner, ImageSourceIdentity identity) : Session(owner, identity), ICameraImageSession
    {
        public int DeviceNumber => owner.DeviceNumber;
        public CameraControlCapabilities Capabilities => owner.Capabilities!;
        public void SetControl(ControlType controlType, double value) => owner.Controls.Add((controlType, value));
    }
}
