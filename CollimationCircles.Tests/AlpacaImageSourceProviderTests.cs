using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

public class AlpacaImageSourceProviderTests
{
    public AlpacaImageSourceProviderTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public async Task Open_RejectsForeignOrMalformedIdentities()
    {
        var provider = new AlpacaImageSourceProvider(new FakeCameraDiscovery([]), new UnusedControlsSource());
        var connection = AlpacaDeviceProvider.Identity("localhost", 11111);
        var identities = new ImageSourceIdentity[]
        {
            new ImageSourceIdentity.LocalSource(provider.ProviderId, "desktop"),
            new ImageSourceIdentity.DeviceSource(new DeviceIdentity(connection, "camera/1"), "other"),
            new ImageSourceIdentity.DeviceSource(new DeviceIdentity(connection, "telescope/1"), AlpacaImageSourceProvider.ImageStreamId),
            new ImageSourceIdentity.DeviceSource(new DeviceIdentity(new ConnectionIdentity("other", "http://localhost:11111/"), "camera/1"), AlpacaImageSourceProvider.ImageStreamId)
        };
        foreach (var identity in identities)
            await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenAsync(identity, CancellationToken.None));
    }

    [Fact]
    public async Task Open_ReturnsPerDeviceSessionWithRequestedIdentityAndNoCapabilitiesBeforeStart()
    {
        var provider = new AlpacaImageSourceProvider(new FakeCameraDiscovery([]), new UnusedControlsSource());
        var registry = new ImageSourceProviderRegistry([provider]);
        var identity = AlpacaCameraIdentity.ImageSource(Camera(1, "id-a"));

        await using var first = await registry.OpenAsync(identity, CancellationToken.None);
        await using var second = await registry.OpenAsync(identity, CancellationToken.None);

        Assert.NotSame(first, second);
        Assert.Equal(identity, first.Identity);
        var camera = Assert.IsAssignableFrom<ICameraImageSession>(first);
        Assert.Throws<InvalidOperationException>(() => camera.DeviceNumber);
        Assert.Throws<InvalidOperationException>(() => camera.Capabilities);
    }

    [Fact]
    public async Task Session_FailedStartRequiresStopBeforeNextStart()
    {
        var discovery = new FakeCameraDiscovery(null);
        await using var session = await OpenSession(discovery);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(1, CancellationToken.None));
        Assert.Equal(1, discovery.ReadRequests);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(2, CancellationToken.None));
        Assert.Equal(1, discovery.ReadRequests);

        await session.StopAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(3, CancellationToken.None));
        Assert.Equal(2, discovery.ReadRequests);
    }

    [Fact]
    public async Task Session_StopWithoutStartIsNoOpAndStartHonoursCancellation()
    {
        var discovery = new FakeCameraDiscovery(null);
        await using var session = await OpenSession(discovery);
        await session.StopAsync(CancellationToken.None);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.StartAsync(1, cancellation.Token));
        Assert.Equal(0, discovery.ReadRequests);
    }

    [Fact]
    public async Task Session_FailedStart_StillStopsTheDeviceOnDisposeAndRejectsFurtherUse()
    {
        var discovery = new FakeCameraDiscovery(null);
        var session = await OpenSession(discovery);

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(1, CancellationToken.None));
        await session.DisposeAsync();
        await session.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.StartAsync(2, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.StopAsync(CancellationToken.None));
        Assert.Equal(1, discovery.ReadRequests);
    }

    [Fact]
    public async Task ControlService_ClosesPreviousSessionBeforeStartingAgainAndStopsThroughIt()
    {
        var alpaca = new FakeAlpacaImageSource();
        var control = Service(alpaca);
        var camera = Camera(1, "id-a");

        await control.StartCamera(camera, 1);
        await control.StartCamera(camera, 2);
        Assert.Equal(new[] { "alpaca-start", "alpaca-stop", "alpaca-start" }, alpaca.Calls);
        Assert.Equal(2, alpaca.Generation);
        Assert.Equal(2, alpaca.Opens);

        await control.StopCamera(camera);
        await control.StopCamera(camera);
        Assert.Equal(new[] { "alpaca-start", "alpaca-stop", "alpaca-start", "alpaca-stop" }, alpaca.Calls);
    }

    [Fact]
    public async Task ControlService_KeepsSessionWhenStopIsNotConfirmed()
    {
        var alpaca = new FakeAlpacaImageSource();
        var control = Service(alpaca);
        var camera = Camera(1, "id-a");
        await control.StartCamera(camera, 1);

        alpaca.FailStop = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartCamera(camera, 2));
        Assert.Equal(new[] { "alpaca-start", "alpaca-stop" }, alpaca.Calls);

        alpaca.FailStop = false;
        await control.StopCamera(camera);
        Assert.Equal(new[] { "alpaca-start", "alpaca-stop", "alpaca-stop" }, alpaca.Calls);
    }

    [Fact]
    public async Task ControlService_FailedStartKeepsSessionSoItCanBeStopped()
    {
        var alpaca = new FakeAlpacaImageSource { FailStart = true };
        var control = Service(alpaca);
        var camera = Camera(1, "id-a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => control.StartCamera(camera, 1));
        await control.StopCamera(camera);
        Assert.Equal(new[] { "alpaca-start", "alpaca-stop" }, alpaca.Calls);
    }

    [Fact]
    public async Task ControlService_SetForwardsToTheActiveCameraSessionOnly()
    {
        var alpaca = new FakeAlpacaImageSource { DeviceNumber = 1, Capabilities = new CameraControlCapabilities(2, null, new CameraExposureRange(0.001, 10)) };
        var control = Service(alpaca);
        var camera = Camera(1, "id-a");
        camera.IsPlaying = true;

        control.Set(ControlType.ExposureTime, 3, camera);
        Assert.Empty(alpaca.Controls);

        await control.StartCamera(camera, 1);
        control.Set(ControlType.ExposureTime, 3, camera);
        control.Set(ControlType.Binning, 2, camera);
        Assert.Equal(new[] { (ControlType.ExposureTime, 3d), (ControlType.Binning, 2d) }, alpaca.Controls);

        await control.StopCamera(camera);
        control.Set(ControlType.Gain, 1, camera);
        Assert.Equal(2, alpaca.Controls.Count);
    }

    private static CameraControlService Service(FakeAlpacaImageSource alpaca) =>
        new(new ImageSourceProviderRegistry([alpaca]), null, null);

    private static async Task<IImageSourceSession> OpenSession(IAlpacaCameraDiscovery discovery) =>
        await new AlpacaImageSourceProvider(discovery, new UnusedControlsSource())
            .OpenAsync(AlpacaCameraIdentity.ImageSource(Camera(1, "id-a")), CancellationToken.None);

    private static Camera Camera(int number, string uniqueId) => new()
    {
        APIType = APIType.Alpaca,
        ServerAddress = "localhost",
        ServerPort = 11111,
        DeviceNumber = number,
        AlpacaUniqueId = uniqueId,
        Name = "Camera"
    };

    private sealed class UnusedControlsSource : IAlpacaCameraControlsSource
    {
        public Task<CameraControlCapabilities> ReadAsync(ConnectionIdentity connection, int deviceNumber, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected controls read");
    }
}
