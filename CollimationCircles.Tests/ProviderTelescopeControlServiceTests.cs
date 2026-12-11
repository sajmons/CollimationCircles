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
    public async Task Optics_UseApertureAreaWhenDiameterIsUnavailable()
    {
        await using var harness = new Harness { Handler = { Unavailable = { "aperturediameter" } } };
        await harness.DiscoverAndSelectAsync();

        var optics = await harness.Service.GetOpticsAsync();

        Assert.Equal(2d * Math.Sqrt(0.0314159265358979 / Math.PI) * 1000d, optics.ApertureMm!.Value, 6);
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

    private sealed class Harness : IAsyncDisposable
    {
        private readonly HttpClient http;
        private ProviderTelescopeControlService? service;

        public Harness() => http = new HttpClient(Handler);

        public Handler Handler { get; } = new();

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
        public HashSet<string> Unavailable { get; } = [];
        public string Devices { get; set; } = "[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":2,\"DeviceName\":\"Test mount\"}]";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");

            var path = uri.AbsolutePath;
            if (path == "/management/v1/configureddevices")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Devices) });
            var property = path[(path.LastIndexOf('/') + 1)..];
            if (Unavailable.Contains(property))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}") });
            var value = property switch
            {
                "connected" => "true",
                "tracking" => request.Method == HttpMethod.Get ? "true" : "null",
                "atpark" => "false",
                "slewing" => "false",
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
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}") });
        }
    }
}
