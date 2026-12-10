using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class ProviderCameraDiscoveryTests
{
    [Fact]
    public async Task ReadConfigured_ListsOnlyCamerasSortedByNameWithIdentityAndDefaultName()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        using var harness = new Harness(Respond(
            "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":0,\"DeviceName\":\"Focus\",\"UniqueID\":\"f-1\"}," +
            "{\"DeviceType\":\"Camera\",\"DeviceNumber\":2,\"DeviceName\":\"Zeta\",\"UniqueID\":\"c-2\"}," +
            "{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"DeviceName\":\"\",\"UniqueID\":\"c-1\"}," +
            "{\"DeviceType\":\"Camera\",\"DeviceNumber\":3,\"DeviceName\":\"Alpha\",\"UniqueID\":\"c-3\"}]"));

        var cameras = await harness.Discovery.ReadConfiguredAsync("first.test", 1111, CancellationToken.None);

        Assert.Equal(3, cameras.Count);
        Assert.Equal(new[] { 3, 2 }, cameras.Where(c => c.Name is "Alpha" or "Zeta").Select(c => c.DeviceNumber).ToArray());
        var unnamed = Assert.Single(cameras, c => c.DeviceNumber == 1);
        Assert.False(string.IsNullOrWhiteSpace(unnamed.Name));
        Assert.Equal("c-1", unnamed.AlpacaUniqueId);
        Assert.All(cameras, c =>
        {
            Assert.Equal(APIType.Alpaca, c.APIType);
            Assert.Equal("first.test", c.ServerAddress);
            Assert.Equal(1111, c.ServerPort);
        });
        Assert.Equal(new[] { "Alpha", unnamed.Name, "Zeta" }.OrderBy(n => n), cameras.Select(c => c.Name));
    }

    [Fact]
    public async Task ReadConfigured_ServerErrorStatusIsReported()
    {
        using var harness = new Harness((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => harness.Discovery.ReadConfiguredAsync("first.test", 1111, CancellationToken.None));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
    }

    [Fact]
    public async Task Discover_NetworkFailureIsReportedWithoutProbing()
    {
        using var harness = new Harness((_, _) => throw new HttpRequestException("unreachable"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Discovery.DiscoverAsync("first.test", 1111, CancellationToken.None));
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task Discover_ReturnsConfiguredCameras()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        using var harness = new Harness(Respond("[{\"DeviceType\":\"Camera\",\"DeviceNumber\":0,\"DeviceName\":\"Cam\",\"UniqueID\":\"c-0\"}]"));

        var camera = Assert.Single(await harness.Discovery.DiscoverAsync("first.test", 1111, CancellationToken.None));

        Assert.Equal("Cam", camera.Name);
        Assert.Equal("c-0", camera.AlpacaUniqueId);
    }

    [Fact]
    public async Task Discover_PropagatesCallerCancellation()
    {
        using var harness = new Harness(Respond("[]"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Discovery.DiscoverAsync("first.test", 1111, cts.Token));
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond(string devices) =>
        (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/connected", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":0,\"Value\":true}") });
            if (request.RequestUri.AbsolutePath != "/management/v1/configureddevices")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{devices}}}")
            });
        };

    private sealed class Harness : IDisposable
    {
        private readonly HttpClient http;

        public Harness(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        {
            http = new HttpClient(new Handler(respond));
            Discovery = new ProviderCameraDiscovery(
                new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]));
        }

        public ProviderCameraDiscovery Discovery { get; }

        public void Dispose() => http.Dispose();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
