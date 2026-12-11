using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaDeviceProviderTests
{
    [Fact]
    public async Task Discovery_ChangingOneConnectionDoesNotInvalidateOrRetargetAnother()
    {
        var handler = new TwoServerHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var registry = new DeviceProviderRegistry([provider]);
        var firstId = AlpacaDeviceProvider.Identity("first.test", 11111);
        var secondId = AlpacaDeviceProvider.Identity("second.test", 11111);
        await using var first = await registry.OpenConnectionAsync(firstId, CancellationToken.None);
        await using var second = await registry.OpenConnectionAsync(secondId, CancellationToken.None);
        await using var firstReader = DeviceDiscovery.ObserveAsync(new DeviceCatalog(firstId), first).GetAsyncEnumerator();
        await using var secondReader = DeviceDiscovery.ObserveAsync(new DeviceCatalog(secondId), second).GetAsyncEnumerator();
        Assert.True(await firstReader.MoveNextAsync());
        Assert.True(await secondReader.MoveNextAsync());
        var firstDevice = Assert.Single(firstReader.Current.Devices).Key;
        var secondDevice = Assert.Single(secondReader.Current.Devices).Key;
        Assert.NotEqual(firstDevice, secondDevice);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        Assert.True(features.TryCreate(first, firstDevice, out var firstFeature));
        Assert.True(features.TryCreate(second, secondDevice, out var secondFeature));

        Assert.True(await firstReader.MoveNextAsync());
        await Assert.ThrowsAsync<DeviceStatusException>(() => firstFeature!.Value.SetConnectionAsync(false, CancellationToken.None));
        await secondFeature!.Value.SetConnectionAsync(true, CancellationToken.None);
        Assert.DoesNotContain("PUT first.test /api/v1/camera/1/connected", handler.Requests);
        Assert.DoesNotContain("PUT first.test /api/v1/camera/8/connected", handler.Requests);
        Assert.Contains("PUT second.test /api/v1/camera/1/connected", handler.Requests);
        Assert.True(await secondFeature.Value.ReadConnectionAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Provider_RejectsWrongConfigurationAndHonorsCancellation()
    {
        using var http = new HttpClient(new StatusHandler());
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenConnectionAsync(new ConnectionIdentity("alpaca", "https://localhost:11111/"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenConnectionAsync(new ConnectionIdentity("indi", "http://localhost:11111/"), CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.OpenConnectionAsync(AlpacaDeviceProvider.Identity("::1", 11111), cancellation.Token));
    }

    [Fact]
    public async Task RegisteredStatusFeature_RoutesOperationsThroughProviderAndFreshRead()
    {
        var handler = new StatusHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var providers = new DeviceProviderRegistry([provider]);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        IDeviceStatusService bridge = new ProviderRoutedDeviceStatusService(providers, features);

        await bridge.SetConnectionAsync("localhost", 11111, DeviceStatusKind.Telescope, 3, true, CancellationToken.None);
        Assert.True(await bridge.ReadConnectionAsync("localhost", 11111, DeviceStatusKind.Telescope, 3, CancellationToken.None));
        Assert.True(await bridge.ReadActivityAsync("localhost", 11111, DeviceStatusKind.Telescope, 3, CancellationToken.None));
        Assert.Equal(new[] { "PUT /api/v1/telescope/3/connected", "GET /api/v1/telescope/3/connected", "GET /api/v1/telescope/3/slewing" }, handler.Requests);
        Assert.Contains("Connected=true", handler.PutBody);
    }

    [Fact]
    public async Task Feature_DisposeCancelsInflightReadAndRejectsFutureUse()
    {
        var handler = new WaitingHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        var connection = await new DeviceProviderRegistry([provider]).OpenConnectionAsync(identity, CancellationToken.None);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        Assert.True(features.TryCreate(connection, AlpacaDeviceProvider.Identity(identity, DeviceStatusKind.Camera, 1), out var feature));
        var read = feature!.Value.ReadConnectionAsync(CancellationToken.None);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await connection.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => feature.Value.ReadConnectionAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ErrorNumber\":1,\"Value\":[]}")]
    [InlineData("{\"ErrorNumber\":0,\"Value\":[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1},{\"DeviceType\":\"Camera\",\"DeviceNumber\":1}]}")]
    [InlineData("{\"ErrorNumber\":0,\"Value\":[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"UniqueID\":\"same\"},{\"DeviceType\":\"Camera\",\"DeviceNumber\":2,\"UniqueID\":\"same\"}]}")]
    public async Task Discovery_InvalidOrDuplicateDataFailsExplicitly(string json)
    {
        using var http = new HttpClient(new FixedHandler(json));
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        await using var connection = await provider.OpenConnectionAsync(AlpacaDeviceProvider.Identity("localhost", 11111), CancellationToken.None);
        await using var reader = connection.ReadChangesAsync(CancellationToken.None).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.MoveNextAsync());
    }

    private sealed class TwoServerHandler : HttpMessageHandler
    {
        private int firstPolls;
        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue($"{request.Method} {uri.Host} {uri.AbsolutePath}");
            if (uri.AbsolutePath == "/management/v1/configureddevices")
            {
                int number = uri.Host == "first.test" && Interlocked.Increment(ref firstPolls) > 1 ? 8 : 1;
                string uniqueId = uri.Host == "first.test" ? "first-camera" : "second-camera";
                return Task.FromResult(Json($"{{\"ErrorNumber\":0,\"Value\":[{{\"DeviceType\":\"Camera\",\"DeviceNumber\":{number},\"UniqueID\":\"{uniqueId}\"}}]}}"));
            }
            return Task.FromResult(Json(uri.AbsolutePath.EndsWith("/camerastate", StringComparison.Ordinal)
                ? "{\"ErrorNumber\":0,\"Value\":0}" : "{\"ErrorNumber\":0,\"Value\":true}"));
        }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public string PutBody { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Content is not null) PutBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return Json(request.Method == HttpMethod.Put ? "{\"ErrorNumber\":0}" : "{\"ErrorNumber\":0,\"Value\":true}");
        }
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Request should be cancelled");
        }
    }

    private sealed class FixedHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(Json(json));
    }

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
}