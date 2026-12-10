using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaCameraControlsFeatureTests
{
    [Fact]
    public async Task ReadsBinningGainAndExposureAndClampsExposureToSupportedRange()
    {
        using var harness = new Harness();
        harness.Values["maxbinx"] = "4";
        harness.Values["canasymmetricbin"] = "false";
        harness.Values["gainmin"] = "0";
        harness.Values["gainmax"] = "300";
        harness.Values["gain"] = "50";
        harness.Values["exposuremin"] = "0.0001";
        harness.Values["exposuremax"] = "3600";

        var capabilities = await harness.ReadAsync(3);

        Assert.Equal(4, capabilities.MaxBinning);
        Assert.Equal(new CameraGainRange(0, 300, 50), capabilities.Gain);
        Assert.Equal(new CameraExposureRange(0.001, 60), capabilities.Exposure);
        Assert.Contains(harness.Handler.Requests, request => request.EndsWith("/api/v1/camera/3/maxbinx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AsymmetricBinning_UsesTheSmallerAxis()
    {
        using var harness = new Harness();
        harness.Values["maxbinx"] = "8";
        harness.Values["canasymmetricbin"] = "true";
        harness.Values["maxbiny"] = "2";

        Assert.Equal(2, (await harness.ReadAsync(0)).MaxBinning);
    }

    [Fact]
    public async Task UnavailableProperties_FallBackToDefaultsWithoutGain()
    {
        using var harness = new Harness();
        foreach (var property in new[] { "maxbinx", "canasymmetricbin", "maxbiny", "gainmin", "gainmax", "gain", "exposuremin", "exposuremax" })
            harness.Handler.Unavailable.Add(property);

        var capabilities = await harness.ReadAsync(0);

        Assert.Equal(1, capabilities.MaxBinning);
        Assert.Null(capabilities.Gain);
        Assert.Equal(new CameraExposureRange(0.001, 10), capabilities.Exposure);
    }

    [Fact]
    public async Task PartialGainMetadata_UsesDefaultsSwapsReversedLimitsAndClampsCurrent()
    {
        using var harness = new Harness();
        harness.Values["gainmin"] = "200";
        harness.Values["gainmax"] = "10";
        harness.Values["gain"] = "500";
        harness.Handler.Unavailable.Add("maxbinx");
        harness.Handler.Unavailable.Add("exposuremin");
        harness.Handler.Unavailable.Add("exposuremax");

        Assert.Equal(new CameraGainRange(10, 200, 200), (await harness.ReadAsync(0)).Gain);

        harness.Handler.Unavailable.Add("gain");
        harness.Handler.Unavailable.Add("gainmin");
        Assert.Equal(new CameraGainRange(0, 10, 0), (await harness.ReadAsync(0)).Gain);
    }

    [Fact]
    public async Task Cancellation_IsNotTreatedAsMissingProperty()
    {
        using var harness = new Harness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.ReadAsync(0, cts.Token));
    }

    [Fact]
    public async Task Source_UsesCameraEndpointAndDisposesItsConnection()
    {
        using var harness = new Harness();
        await harness.Source.ReadAsync(AlpacaDeviceProvider.Identity("first.test", 1111), 5, CancellationToken.None);

        Assert.All(harness.Handler.Requests, request => Assert.StartsWith("GET first.test:1111/api/v1/camera/5/", request));
        Assert.NotEmpty(harness.Handler.Requests);
    }

    [Fact]
    public async Task Source_RejectsConnectionWithoutAdapter()
    {
        using var http = new HttpClient(new Handler());
        var source = new AlpacaCameraControlsSource(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
            new DeviceFeatureRegistry<ICameraControlsFeature>([]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadAsync(AlpacaDeviceProvider.Identity("first.test", 1111), 1, CancellationToken.None));
    }

    private sealed class Harness : IDisposable
    {
        private readonly HttpClient http;

        public Harness()
        {
            http = new HttpClient(Handler);
            Source = new AlpacaCameraControlsSource(
                new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
                new DeviceFeatureRegistry<ICameraControlsFeature>([new AlpacaCameraControlsFeatureAdapter()]));
        }

        public Handler Handler { get; } = new();
        public AlpacaCameraControlsSource Source { get; }
        public Dictionary<string, string> Values => Handler.Values;

        public Task<CameraControlCapabilities> ReadAsync(int number, CancellationToken token = default) =>
            Source.ReadAsync(AlpacaDeviceProvider.Identity("first.test", 1111), number, token);

        public void Dispose() => http.Dispose();
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public HashSet<string> Unavailable { get; } = [];
        public Dictionary<string, string> Values { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");
            var property = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
            if (Unavailable.Contains(property) || !Values.TryGetValue(property, out var value))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}") });
        }
    }
}
