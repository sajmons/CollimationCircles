using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class ProviderTelescopeControlServiceTests
{
    [Fact]
    public async Task DiscoverSelectAndStateCommands_UseAlpacaProtocol()
    {
        await using var harness = new Harness();
        var service = harness.Service;

        var mount = Assert.Single(await service.DiscoverMountsAsync("localhost", 11111));
        Assert.Equal(2, mount.DeviceNumber);
        Assert.Equal("Test mount", mount.Name);
        service.SelectMount(mount);

        Assert.True(await service.GetTrackingAsync());
        Assert.False(await service.GetParkedAsync());
        await service.SetTrackingAsync(false);
        await service.ParkAsync();
        await service.UnparkAsync();

        Assert.Contains("GET localhost:11111/api/v1/telescope/2/tracking", harness.Handler.Requests);
        Assert.Contains("GET localhost:11111/api/v1/telescope/2/atpark", harness.Handler.Requests);
        Assert.Contains("PUT localhost:11111/api/v1/telescope/2/tracking", harness.Handler.Requests);
        Assert.Contains("Tracking=false", harness.Handler.Bodies);
        Assert.Contains("PUT localhost:11111/api/v1/telescope/2/park", harness.Handler.Requests);
        Assert.Contains("PUT localhost:11111/api/v1/telescope/2/unpark", harness.Handler.Requests);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.StartsWith("PUT", StringComparison.Ordinal) && r.EndsWith("/connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Discover_ReportsUniqueIdAndFallsBackToDefaultName()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var harness = new Harness
        {
            Devices = "[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":2,\"DeviceName\":\"\",\"UniqueID\":\"mount-1\"},{\"DeviceType\":\"Focuser\",\"DeviceNumber\":0,\"DeviceName\":\"F\"}]"
        };

        var mount = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));

        Assert.Equal("mount-1", mount.UniqueId);
        Assert.False(string.IsNullOrWhiteSpace(mount.Name));
        harness.Service.SelectMount(mount);
        Assert.True(await harness.Service.GetTrackingAsync());
        Assert.Contains("GET first.test:1111/api/v1/telescope/2/tracking", harness.Handler.Requests);
    }

    [Fact]
    public async Task Optics_AreConvertedToMillimetres()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();

        var optics = await harness.Service.GetOpticsAsync();

        Assert.Equal(2000d, optics.FocalLengthMm!.Value, 6);
        Assert.Equal(200d, optics.ApertureMm!.Value, 6);
    }

    [Fact]
    public async Task Optics_UseApertureAreaWhenDiameterIsUnavailable()
    {
        await using var harness = new Harness { Handler = { Unavailable = { "aperturediameter" } } };
        await harness.DiscoverAndSelectAsync();

        var optics = await harness.Service.GetOpticsAsync();

        Assert.Equal(2d * Math.Sqrt(0.0314159265358979 / Math.PI) * 1000d, optics.ApertureMm!.Value, 6);
    }

    [Fact]
    public async Task Optics_AndCoordinates_AreNullWhenUnavailable()
    {
        await using var harness = new Harness
        {
            Handler = { Unavailable = { "focallength", "aperturediameter", "aperturearea", "rightascension", "declination" } }
        };
        await harness.DiscoverAndSelectAsync();

        Assert.Equal((null, null), await harness.Service.GetOpticsAsync());
        Assert.Equal((null, null), await harness.Service.GetCoordinatesAsync());
    }

    [Fact]
    public async Task Coordinates_AreReadFromTheSelectedMount()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();

        var (ra, dec) = await harness.Service.GetCoordinatesAsync();

        Assert.Equal(5.5, ra);
        Assert.Equal(-10.25, dec);
    }

    [Fact]
    public async Task StateReadFailure_IsReportedToTheCaller()
    {
        await using var harness = new Harness { Handler = { Unavailable = { "tracking" } } };
        await harness.DiscoverAndSelectAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => harness.Service.GetTrackingAsync());
    }

    [Fact]
    public async Task Motion_UsesTheNearestSpeedAndStopsBothAxes()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();

        await harness.Service.StartMotion(TelescopeDirection.Up, TelescopeSpeedScale.ToDegreesPerSecond(8.4), CancellationToken.None);
        await harness.Service.StopMotion();

        Assert.Contains("PUT first.test:1111/api/v1/telescope/2/moveaxis", harness.Handler.Requests);
        Assert.Contains("Axis=1", harness.Handler.Bodies);
        Assert.Contains(harness.Handler.Bodies, b => b.StartsWith("Rate=0.0334", StringComparison.Ordinal));
        Assert.Contains("PUT first.test:1111/api/v1/telescope/2/abortslew", harness.Handler.Requests);
        Assert.Equal(2, harness.Handler.Bodies.Count(b => b == "Rate=0"));
    }

    [Fact]
    public async Task Motion_RefusedWhileSlewing_ReportsNotStarted()
    {
        await using var harness = new Harness { Handler = { Slewing = true } };
        await harness.DiscoverAndSelectAsync();

        await Assert.ThrowsAsync<MotionNotStartedException>(() => harness.Service.StartMotion(TelescopeDirection.Left, 0.01, CancellationToken.None));

        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/moveaxis", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Motion_AfterSelectionIsCleared_CannotBeStarted()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Service.ClearSelectedMount();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StartMotion(TelescopeDirection.Up, 0.01, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());
    }

    [Fact]
    public async Task StopMotion_WithoutSelection_Throws()
    {
        await using var harness = new Harness();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());
    }

    [Fact]
    public async Task OperationsWithoutSelection_Throw()
    {
        await using var harness = new Harness();
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());

        var mount = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetParkedAsync());
        harness.Service.SelectMount(mount);
        harness.Service.ClearSelectedMount();
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());
        Assert.Throws<InvalidOperationException>(() => harness.Service.SelectMount(mount));
    }

    [Fact]
    public async Task SelectingAMountFromAnEarlierDiscoveryOfTheSameServer_IsRefused()
    {
        await using var harness = new Harness();
        var first = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));
        var second = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));

        Assert.Throws<InvalidOperationException>(() => harness.Service.SelectMount(first));
        harness.Service.SelectMount(second);
        Assert.True(await harness.Service.GetTrackingAsync());

        Assert.Contains("GET first.test:1111/api/v1/telescope/2/tracking", harness.Handler.Requests);
    }

    [Fact]
    public async Task TwoServers_KeepSeparateSessions_AndReleasingOneKeepsTheOther()
    {
        await using var harness = new Harness();
        var first = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));
        var second = Assert.Single(await harness.Service.DiscoverMountsAsync("second.test", 2222));
        Assert.Equal(first.DeviceNumber, second.DeviceNumber);
        Assert.NotSame(first, second);
        Assert.Equal(("first.test", 1111), (first.ServerAddress, first.ServerPort));
        Assert.Equal(("second.test", 2222), (second.ServerAddress, second.ServerPort));

        harness.Service.SelectMount(first);
        Assert.True(await harness.Service.GetTrackingAsync());
        harness.Service.SelectMount(second);
        Assert.True(await harness.Service.GetTrackingAsync());

        Assert.Contains("GET first.test:1111/api/v1/telescope/2/tracking", harness.Handler.Requests);
        Assert.Contains("GET second.test:2222/api/v1/telescope/2/tracking", harness.Handler.Requests);

        await harness.Service.ReleaseServerAsync("first.test", 1111);
        Assert.True(await harness.Service.GetTrackingAsync());
        Assert.Throws<InvalidOperationException>(() => harness.Service.SelectMount(first));

        await harness.Service.ReleaseServerAsync("second.test", 2222);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());
        Assert.Throws<InvalidOperationException>(() => harness.Service.SelectMount(second));
    }

    [Fact]
    public async Task ReleasingAnotherServer_KeepsTheSelection()
    {
        await using var harness = new Harness();
        var first = Assert.Single(await harness.Service.DiscoverMountsAsync("first.test", 1111));
        await harness.Service.DiscoverMountsAsync("second.test", 2222);
        harness.Service.SelectMount(first);

        await harness.Service.ReleaseServerAsync("second.test", 2222);

        Assert.True(await harness.Service.GetTrackingAsync());
    }

    [Fact]
    public async Task NewDiscovery_DropsTheSelection()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();

        await harness.Service.DiscoverMountsAsync("first.test", 1111);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());
    }

    [Fact]
    public async Task EndpointChangeDuringARead_DiscardsTheResult()
    {
        await using var harness = new Harness();
        var mount = await harness.DiscoverAndSelectAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Handler.Intercept = async (request, token) =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/tracking", StringComparison.Ordinal)) return null;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return null;
        };

        var read = harness.Service.GetTrackingAsync();
        await entered.Task;
        mount.DeviceNumber = 9;
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => read);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());
    }

    [Fact]
    public async Task DiscoveryFailure_IsReportedAndLeavesNoSession()
    {
        await using var harness = new Harness();
        harness.Handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("configureddevices", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null);

        await        Assert.ThrowsAnyAsync<Exception>(() => harness.Service.DiscoverMountsAsync("first.test", 1111));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.GetTrackingAsync());
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly HttpClient http;
        private ProviderTelescopeControlService? service;

        public Harness() => http = new HttpClient(Handler);

        public Handler Handler { get; } = new();

        public string Devices
        {
            get => Handler.Devices;
            init => Handler.Devices = value;
        }

        // A long poll interval keeps discovery to its first snapshot so it does not interfere with the requests under test.
        public ProviderTelescopeControlService Service => service ??= new ProviderTelescopeControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
            new DeviceFeatureRegistry<IMountStateFeature>([new AlpacaMountStateFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountInfoFeature>([new AlpacaMountInfoFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountMotionCommands>([new AlpacaMountMotionFeatureAdapter(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500))]),
            TimeSpan.FromMinutes(10));

        public async Task<TelescopeMount> DiscoverAndSelectAsync()
        {
            var mount = Assert.Single(await Service.DiscoverMountsAsync("first.test", 1111));
            Service.SelectMount(mount);
            return mount;
        }

        public async ValueTask DisposeAsync()
        {
            if (service is not null) await service.DisposeAsync();
            http.Dispose();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<string> Bodies { get; } = new();
        public HashSet<string> Unavailable { get; } = [];
        public bool Slewing { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }
        public string Devices { get; set; } = "[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":2,\"DeviceName\":\"Test mount\"}]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");
            foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
                if (!part.StartsWith("Client", StringComparison.Ordinal)) Bodies.Enqueue(part);
            var intercept = Intercept;
            if (intercept is not null)
            {
                var result = await intercept(request, cancellationToken);
                if (result is not null) return result;
            }

            var path = uri.AbsolutePath;
            if (path == "/management/v1/configureddevices")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Devices) };
            var property = path[(path.LastIndexOf('/') + 1)..];
            if (Unavailable.Contains(property))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}") };
            var value = property switch
            {
                "connected" => "true",
                "tracking" => request.Method == HttpMethod.Get ? "true" : "null",
                "atpark" => "false",
                "slewing" => Slewing ? "true" : "false",
                "canpulseguide" or "ispulseguiding" => "false",
                "axisrates" => "[{\"Minimum\":0.0,\"Maximum\":4.0}]",
                "park" or "unpark" or "moveaxis" or "abortslew" or "pulseguide" => "null",
                "focallength" => "2.0",
                "aperturediameter" => "0.2",
                "aperturearea" => "0.0314159265358979",
                "rightascension" => "5.5",
                "declination" => "-10.25",
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}") };
        }
    }
}
