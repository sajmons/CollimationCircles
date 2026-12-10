using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

public class AlpacaCameraIdentityTests
{
    [Fact]
    public void ImageSource_FollowsUniqueIdAcrossRenumbering()
    {
        Assert.Equal(AlpacaCameraIdentity.ImageSource(Camera(1, "id-a", "Camera")), AlpacaCameraIdentity.ImageSource(Camera(4, "id-a", "Camera")));
        Assert.NotEqual(AlpacaCameraIdentity.ImageSource(Camera(1, "id-a", "Camera")), AlpacaCameraIdentity.ImageSource(Camera(1, "id-b", "Camera")));
        Assert.NotEqual(AlpacaCameraIdentity.ImageSource(Camera(1, "", "Camera")), AlpacaCameraIdentity.ImageSource(Camera(2, "", "Camera")));
    }

    [Fact]
    public void TryParseTarget_ReadsUniqueIdAndEndpointIdentities()
    {
        Assert.True(AlpacaCameraIdentity.TryParseTarget(AlpacaCameraIdentity.ImageSource(Camera(1, "id/a b%", "Camera")).Device, out var byId));
        Assert.Equal("id/a b%", byId.UniqueId);
        Assert.Null(byId.DeviceNumber);
        Assert.Equal("localhost", byId.Host);
        Assert.Equal(11111, byId.Port);

        Assert.True(AlpacaCameraIdentity.TryParseTarget(AlpacaCameraIdentity.ImageSource(Camera(7, "", "Camera")).Device, out var byNumber));
        Assert.Null(byNumber.UniqueId);
        Assert.Equal(7, byNumber.DeviceNumber);
    }

    [Theory]
    [InlineData("telescope/1")]
    [InlineData("focuser/uid/x")]
    [InlineData("camera/uid/")]
    [InlineData("camera/uid")]
    [InlineData("camera/-1")]
    [InlineData("camera/01")]
    [InlineData("camera/1/2")]
    [InlineData("camera")]
    public void TryParseTarget_RejectsOtherKindsAndMalformedIds(string sourceId)
    {
        var device = new DeviceIdentity(AlpacaDeviceProvider.Identity("localhost", 11111), sourceId);
        Assert.False(AlpacaCameraIdentity.TryParseTarget(device, out _));
    }

    [Fact]
    public void TryParseTarget_RejectsOtherProvider()
    {
        var device = new DeviceIdentity(new ConnectionIdentity("other", "http://localhost:11111/"), "camera/1");
        Assert.False(AlpacaCameraIdentity.TryParseTarget(device, out _));
    }

    [Fact]
    public void ResolveDeviceNumber_UsesUniqueIdentityRatherThanSameNameOrOldNumber()
    {
        var selected = Camera(1, "id-a", "Same name");
        selected.ConnectionStatus = true;
        var number = AlpacaCameraIdentity.ResolveDeviceNumber(Target(selected), [Camera(1, "id-b", "Same name"), Camera(4, "id-a", "Renamed")], null);
        Assert.Equal(4, number);
        AlpacaCameraIdentity.UpdateEndpoint(selected, number);
        Assert.Equal(4, selected.DeviceNumber);
        Assert.Null(selected.ConnectionStatus);
        Assert.Equal("id-a", selected.AlpacaUniqueId);
        Assert.Equal("Same name", selected.Name);
    }

    [Fact]
    public void ResolveDeviceNumber_WithoutUniqueIdKeepsOriginalEndpointEvenWhenNameMatchesElsewhere()
    {
        var selected = Camera(1, "", "Camera");
        var target = Target(selected);
        var wrong = Camera(4, "", "Camera");
        var right = Camera(1, "", "Renamed");
        Assert.Equal(1, AlpacaCameraIdentity.ResolveDeviceNumber(target, [wrong, right], null));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.ResolveDeviceNumber(target, [wrong], null));
        Assert.Equal(1, AlpacaCameraIdentity.ResolveDeviceNumber(target, null, new InvalidOperationException("Discovery failed")));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.UpdateEndpoint(selected, 4));
        Assert.Equal(1, selected.DeviceNumber);
    }

    [Fact]
    public void ResolveDeviceNumber_RejectsMissingDuplicateOrUnverifiableUniqueIdentity()
    {
        var target = Target(Camera(1, "id-a", "Camera"));
        var screen = new Camera { APIType = APIType.ScreenCapture, AlpacaUniqueId = "id-a" };
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.ResolveDeviceNumber(target, [Camera(1, "id-b", "Camera"), screen], null));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.ResolveDeviceNumber(target, [Camera(2, "id-a", "Camera"), Camera(3, "id-a", "Camera")], null));
        var failure = new InvalidOperationException("Discovery failed");
        var unverifiable = Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.ResolveDeviceNumber(target, null, failure));
        Assert.Same(failure, unverifiable.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureSession_StartRejectsDifferentOrUnverifiableIdentityBeforeConnectingDevice(bool discoveryFails)
    {
        var discovery = new FakeCameraDiscovery(discoveryFails ? null : [Camera(1, "id-b", "Camera")]);
        var controls = new CountingControlsSource();
        await using var session = await OpenSession(Camera(1, "id-a", "Camera"), discovery, controls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(1, CancellationToken.None));
        Assert.Equal(1, discovery.ReadRequests);
        Assert.Equal(0, controls.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CaptureSession_StartRejectsUnrelatedDeviceAndDoesNotConnectIt(bool hasUniqueId)
    {
        var discovery = new FakeCameraDiscovery([Camera(3, "id-b", "Camera")]);
        var controls = new CountingControlsSource();
        await using var session = await OpenSession(Camera(1, hasUniqueId ? "id-a" : "", "Camera"), discovery, controls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(7, CancellationToken.None));
        Assert.Equal(1, discovery.ReadRequests);
        Assert.Equal(0, controls.Reads);
    }

    [Fact]
    public async Task Start_AppliesRenumberedDeviceNumberAndBuildsControlsFromCapabilities()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        var selected = Camera(1, "id-a", "Same name");
        selected.ConnectionStatus = true;
        var provider = new FakeAlpacaImageSource { DeviceNumber = 4, Capabilities = new CameraControlCapabilities(4, new CameraGainRange(10, 100, 30), new CameraExposureRange(0.5, 10)) };
        await Service(provider).StartCamera(selected, 7);

        Assert.Equal(4, selected.DeviceNumber);
        Assert.Null(selected.ConnectionStatus);
        Assert.Equal("id-a", selected.AlpacaUniqueId);
        Assert.Equal(AlpacaCameraIdentity.ImageSource(Camera(1, "id-a", "Same name")), provider.OpenedIdentity);
        Assert.Equal(7, provider.Generation);
        Assert.Equal([ControlType.Binning, ControlType.Gain, ControlType.ExposureTime], selected.Controls.Select(control => ((CameraControl)control).Name));
        var bin = (CameraControl)selected.Controls[0];
        Assert.Equal((1, 4, 2), (bin.Min, bin.Max, bin.Value));
        var gain = (CameraControl)selected.Controls[1];
        Assert.Equal((10, 100, 30), (gain.Min, gain.Max, gain.Value));
        var exposure = (CameraControl)selected.Controls[2];
        Assert.Equal((0.5, 10, 1), (exposure.Min, exposure.Max, exposure.Value));
    }

    [Fact]
    public async Task Start_SameDeviceNumberKeepsConnectionStatusAndOmitsUnreadableGain()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        var selected = Camera(1, "id-a", "Camera");
        selected.ConnectionStatus = true;
        var provider = new FakeAlpacaImageSource { DeviceNumber = 1, Capabilities = new CameraControlCapabilities(1, null, new CameraExposureRange(2, 5)) };
        await Service(provider).StartCamera(selected, 1);

        Assert.True(selected.ConnectionStatus);
        Assert.Equal([ControlType.Binning, ControlType.ExposureTime], selected.Controls.Select(control => ((CameraControl)control).Name));
        Assert.Equal(1, ((CameraControl)selected.Controls[0]).Value);
        Assert.Equal(2, ((CameraControl)selected.Controls[1]).Value);
    }

    [Fact]
    public async Task Start_RejectsDeviceNumberChangeWithoutUniqueId()
    {
        var selected = Camera(1, "", "Camera");
        var provider = new FakeAlpacaImageSource { DeviceNumber = 2, Capabilities = new CameraControlCapabilities(1, null, new CameraExposureRange(0.001, 10)) };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(provider).StartCamera(selected, 1));
        Assert.Equal(1, selected.DeviceNumber);
        Assert.Empty(selected.Controls);
    }

    [Fact]
    public async Task ServerConnection_TracksDiscoveryOutcomeAndDisconnect()
    {
        var service = Service(new FakeAlpacaImageSource(), new FakeCameraDiscovery([Camera(1, "id-a", "Camera")]));
        Assert.False(service.IsServerConnected);

        Assert.Single(await service.ConnectServer("localhost", 11111));
        Assert.True(service.IsServerConnected);
        Assert.True(service.IsServerConnectedTo("localhost", 11111));

        Assert.Single(await service.ConnectServer("localhost", 11112));
        await service.DisconnectServer("localhost", 11111);
        Assert.True(service.IsServerConnected);
        Assert.False(service.IsServerConnectedTo("localhost", 11111));
        Assert.True(service.IsServerConnectedTo("localhost", 11112));

        await service.DisconnectServer("localhost", 11112);
        Assert.False(service.IsServerConnected);

        var failing = Service(new FakeAlpacaImageSource(), new FakeCameraDiscovery(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ConnectServer("localhost", 11111));
        Assert.False(failing.IsServerConnected);
    }

    [Fact]
    public void ImageSource_DiffersForTheSameDeviceOnAnotherServer()
    {
        var other = Camera(1, "id-a", "Camera");
        other.ServerAddress = "other";
        Assert.NotEqual(AlpacaCameraIdentity.ImageSource(Camera(1, "id-a", "Camera")), AlpacaCameraIdentity.ImageSource(other));
        Assert.Equal("other", Target(other).Host);
        Assert.Equal("localhost", Target(Camera(1, "id-a", "Camera")).Host);
    }

    [Fact]
    public async Task DisconnectServer_StopsTheActiveSessionOnlyWhenItBelongsToThatServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        var selected = Camera(1, "id-a", "Camera");
        var provider = new FakeAlpacaImageSource { DeviceNumber = 1, Capabilities = new CameraControlCapabilities(1, null, new CameraExposureRange(0.5, 10)) };
        var service = Service(provider, new FakeCameraDiscovery([selected]));
        await service.ConnectServer("localhost", 11111);
        await service.ConnectServer("localhost", 11112);
        await service.StartCamera(selected, 1);

        await service.DisconnectServer("localhost", 11112);
        Assert.Equal(0, provider.Stops);

        await service.DisconnectServer("localhost", 11111);
        Assert.Equal(1, provider.Stops);
    }

    private static CameraControlService Service(FakeAlpacaImageSource provider, IAlpacaCameraDiscovery? discovery = null) =>
        new(new ImageSourceProviderRegistry([provider]), null, discovery);

    private static async Task<IImageSourceSession> OpenSession(Camera camera, IAlpacaCameraDiscovery discovery, IAlpacaCameraControlsSource controls)
    {
        var provider = new AlpacaImageSourceProvider(discovery, controls);
        return await provider.OpenAsync(AlpacaCameraIdentity.ImageSource(camera), CancellationToken.None);
    }

    private static AlpacaCameraTarget Target(Camera camera)
    {
        Assert.True(AlpacaCameraIdentity.TryParseTarget(AlpacaCameraIdentity.ImageSource(camera).Device, out var target));
        return target;
    }

    private static Camera Camera(int number, string id, string name) => new()
    {
        APIType = APIType.Alpaca,
        ServerAddress = "localhost",
        ServerPort = 11111,
        DeviceNumber = number,
        AlpacaUniqueId = id,
        Name = name
    };

    private sealed class CountingControlsSource : IAlpacaCameraControlsSource
    {
        public int Reads { get; private set; }

        public Task<CameraControlCapabilities> ReadAsync(ConnectionIdentity connection, int deviceNumber, CancellationToken cancellationToken)
        {
            Reads++;
            throw new InvalidOperationException("Unexpected controls read");
        }
    }
}
