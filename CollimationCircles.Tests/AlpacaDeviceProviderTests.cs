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
    public async Task Discovery_EmptyPollsArePublishedAndRepeatedEndpointsRequireCurrentSnapshot()
    {
        var handler = new PollHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        await using var connection = await provider.OpenConnectionAsync(identity, CancellationToken.None);
        var catalog = new DeviceCatalog(identity);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        DeviceDiscoverySnapshot previous;
        await using (var reader = DeviceDiscovery.ObserveAsync(catalog, connection).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Empty(reader.Current.Devices);
            Assert.True(await reader.MoveNextAsync());
            var telescope = Assert.Single(reader.Current.Devices).Key;
            Assert.Equal("Scope", reader.Current.Devices[telescope].State.Name);
            Assert.Equal(DeviceKind.Telescope, reader.Current.Devices[telescope].State.Kind);
            previous = reader.Current;
            Assert.Contains("scope-id", telescope.SourceId);
            Assert.True(features.TryCreate(connection, telescope, out var feature));
            Assert.True(await reader.MoveNextAsync());
            Assert.True(features.TryCreate(connection, telescope, out _));
            Assert.False(await feature!.Value.ReadConnectionAsync(CancellationToken.None));
            previous = reader.Current;
            Assert.True(await reader.MoveNextAsync());
            Assert.False(reader.Current.Devices[telescope].IsPresent);
            Assert.False(features.TryCreate(connection, telescope, out _));
            Assert.Equal(4, reader.Current.Sequence);
        }
        Assert.False(features.TryCreate(connection, Assert.Single(previous.Devices).Key, out _));
        await using var next = DeviceDiscovery.ObserveAsync(catalog, connection).GetAsyncEnumerator();
        Assert.True(await next.MoveNextAsync());
        Assert.Equal(1, next.Current.Sequence);
        Assert.False(features.TryCreate(connection, Assert.Single(previous.Devices).Key, out _));
    }

    [Fact]
    public async Task Discovery_CancellationDuringPollDoesNotPublishPartialSnapshot()
    {
        var handler = new CancelPollHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        await using var connection = await provider.OpenConnectionAsync(identity, CancellationToken.None);
        var catalog = new DeviceCatalog(identity);
        using var cancellation = new CancellationTokenSource();
        await using var reader = DeviceDiscovery.ObserveAsync(catalog, connection, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        var first = reader.Current;
        var camera = Assert.Single(first.Devices).Key;
        var pending = reader.MoveNextAsync().AsTask();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(catalog.Snapshot()[camera].IsPresent);
        cancellation.Cancel();
        handler.Release.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(catalog.Snapshot()[camera].IsPresent);
        Assert.Single(catalog.Snapshot());
    }

    [Fact]
    public async Task Discovery_UpdatesCatalogAndRemovesMissingDevices()
    {
        var handler = new DiscoveryHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var registry = new DeviceProviderRegistry([provider]);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        await using var connection = await registry.OpenConnectionAsync(identity, CancellationToken.None);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        var catalog = new DeviceCatalog(identity);
        await using (var reader = DeviceDiscovery.ObserveAsync(catalog, connection).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var cameraId = AlpacaDeviceProvider.Identity(identity, DeviceStatusKind.Camera, 1);
            var camera = reader.Current.Devices[cameraId];
            Assert.True(camera.IsPresent);
            Assert.Equal(DeviceConnectionState.Connected, camera.State.Connection);
            Assert.Equal(DeviceActivityState.Idle, camera.State.Activity);
            Assert.Equal("Main camera", camera.State.Name);
            Assert.Equal(DeviceKind.Camera, camera.State.Kind);
            Assert.Equal(CapabilitySupport.Unknown, camera.State.GetSupport(DeviceCapability.ImageCapture));
            var focuserId = AlpacaDeviceProvider.Identity(identity, DeviceStatusKind.Focuser, 2);
            Assert.Equal(DeviceConnectionState.Disconnected, reader.Current.Devices[focuserId].State.Connection);
            Assert.Equal(DeviceKind.Focuser, reader.Current.Devices[focuserId].State.Kind);
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(reader.Current.Devices[focuserId].IsPresent);
            Assert.Equal(DeviceConnectionState.Unknown, reader.Current.Devices[focuserId].State.Connection);
            Assert.Equal(DeviceKind.Focuser, reader.Current.Devices[focuserId].State.Kind);
            Assert.Equal(2, reader.Current.Sequence);
            Assert.False(features.TryCreate(connection, focuserId, out _));
            Assert.True(features.TryCreate(connection, cameraId, out _));
        }

        Assert.All(catalog.Snapshot().Values, device => Assert.False(device.IsPresent));
        Assert.Equal(2, handler.DiscoveryRequests);
    }

    [Fact]
    public async Task Discovery_UniqueIdentitySurvivesRenumberingAndRejectsLateOldEndpointRead()
    {
        var handler = new RenumberHandler();
        using var http = new HttpClient(handler);
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        await using var connection = await provider.OpenConnectionAsync(identity, CancellationToken.None);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        var catalog = new DeviceCatalog(identity);
        await using (var reader = DeviceDiscovery.ObserveAsync(catalog, connection).GetAsyncEnumerator())
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var first = reader.Current;
            var oldIdentity = Assert.Single(first.Devices).Key;
            Assert.Contains("camera-a", oldIdentity.SourceId);
            Assert.True(features.TryCreate(connection, oldIdentity, out var feature));
            handler.PauseOldRead = true;
            var oldRead = feature!.Value.ReadConnectionAsync(CancellationToken.None);
            await handler.OldReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(reader.Current.Devices[oldIdentity].IsPresent);
            var replacement = Assert.Single(reader.Current.Devices.Keys, key => key != oldIdentity);
            Assert.Contains("camera-b", replacement.SourceId);
            Assert.True(features.TryCreate(connection, replacement, out _));
            handler.ReleaseOldRead.TrySetResult();
            await Assert.ThrowsAsync<DeviceStatusException>(() => oldRead);
            await Assert.ThrowsAsync<DeviceStatusException>(() => feature.Value.ReadConnectionAsync(CancellationToken.None));
            await Assert.ThrowsAsync<DeviceStatusException>(() => feature.Value.SetConnectionAsync(false, CancellationToken.None));
            Assert.DoesNotContain(handler.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
            Assert.True(features.TryCreate(connection, oldIdentity, out var currentFeature));
            Assert.True(await currentFeature!.Value.ReadConnectionAsync(CancellationToken.None));
            Assert.Equal("/api/v1/camera/8/connected", handler.LastPath);

        }
        Assert.False(features.TryCreate(connection, new DeviceIdentity(identity, "camera/1"), out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discovery_ReportsUnknownConnectionOrActivityOnStatusFailure(bool connectionFails)
    {
        using var http = new HttpClient(new FailingStatusHandler(connectionFails));
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        await using var connection = await provider.OpenConnectionAsync(AlpacaDeviceProvider.Identity("localhost", 11111), CancellationToken.None);
        await using var reader = connection.ReadChangesAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        var state = Assert.Single(Assert.IsType<DeviceChange.Snapshot>(reader.Current).States);
        Assert.True(state.HasError);
        Assert.Equal(connectionFails ? DeviceConnectionState.Unknown : DeviceConnectionState.Connected, state.Connection);
        Assert.Equal(DeviceActivityState.Unknown, state.Activity);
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

    private sealed class FailingStatusHandler(bool connectionFails) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var response = path switch
            {
                "/management/v1/configureddevices" => "{\"ErrorNumber\":0,\"Value\":[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1}]}",
                "/api/v1/camera/1/connected" => connectionFails ? "{\"ErrorNumber\":1}" : "{\"ErrorNumber\":0,\"Value\":true}",
                "/api/v1/camera/1/camerastate" => "{\"ErrorNumber\":1}",
                _ => throw new InvalidOperationException($"Unexpected request: {path}")
            };
            return Task.FromResult(Json(response));
        }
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

    [Fact]
    public async Task FeatureRegistry_RejectsWrongConnectionAndMalformedEndpoint()
    {
        using var http = new HttpClient(new StatusHandler());
        var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
        var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
        await using var connection = await provider.OpenConnectionAsync(identity, CancellationToken.None);
        var features = new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]);
        Assert.False(features.TryCreate(connection, new DeviceIdentity(identity, "camera/01"), out _));
        Assert.False(features.TryCreate(connection, new DeviceIdentity(identity, "camera/-1"), out _));
        Assert.Throws<ArgumentException>(() => features.TryCreate(connection,
            new DeviceIdentity(AlpacaDeviceProvider.Identity("other", 11111), "camera/1"), out _));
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

    private sealed class RenumberHandler : HttpMessageHandler
    {
        private int discoveries;
        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();
        public bool PauseOldRead { get; set; }
        public string LastPath { get; private set; } = "";
        public TaskCompletionSource OldReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOldRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = LastPath = request.RequestUri!.AbsolutePath;
            Requests.Enqueue($"{request.Method} {path}");
            if (path == "/management/v1/configureddevices")
            {
                discoveries++;
                string devices = discoveries == 1
                    ? "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"UniqueID\":\"camera-a\"}]"
                    : "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":8,\"UniqueID\":\"camera-a\"},{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"UniqueID\":\"camera-b\"}]";
                return Json($"{{\"ErrorNumber\":0,\"Value\":{devices}}}");
            }
            if (path == "/api/v1/camera/1/connected" && PauseOldRead)
            {
                PauseOldRead = false;
                OldReadStarted.TrySetResult();
                await ReleaseOldRead.Task.WaitAsync(cancellationToken);
            }
            return Json(path.EndsWith("/camerastate", StringComparison.Ordinal)
                ? "{\"ErrorNumber\":0,\"Value\":0}" : "{\"ErrorNumber\":0,\"Value\":true}");
        }
    }

    private sealed class PollHandler : HttpMessageHandler
    {
        private int polls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/management/v1/configureddevices")
            {
                polls++;
                string devices = polls == 2 || polls == 3
                    ? "[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":4,\"DeviceName\":\"Scope\",\"UniqueID\":\"scope-id\"}]"
                    : "[]";
                return Task.FromResult(Json($"{{\"ErrorNumber\":0,\"Value\":{devices}}}"));
            }
            return Task.FromResult(Json("{\"ErrorNumber\":0,\"Value\":false}"));
        }
    }

    private sealed class CancelPollHandler : HttpMessageHandler
    {
        private int polls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/management/v1/configureddevices")
            {
                polls++;
                string devices = polls == 1
                    ? "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1}]"
                    : "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1},{\"DeviceType\":\"Focuser\",\"DeviceNumber\":2}]";
                return Json($"{{\"ErrorNumber\":0,\"Value\":{devices}}}");
            }
            if (path == "/api/v1/focuser/2/connected")
            {
                Started.TrySetResult();
                await Release.Task;
            }
            return Json("{\"ErrorNumber\":0,\"Value\":false}");
        }
    }

    private sealed class DiscoveryHandler : HttpMessageHandler
    {
        public int DiscoveryRequests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            string path = request.RequestUri!.AbsolutePath;
            string value;
            if (path == "/management/v1/configureddevices")
            {
                DiscoveryRequests++;
                value = DiscoveryRequests == 1
                    ? "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"DeviceName\":\"Main camera\"},{\"DeviceType\":\"Focuser\",\"DeviceNumber\":2}]"
                    : "[{\"DeviceType\":\"Camera\",\"DeviceNumber\":1}]";
            }
            else value = path switch
            {
                "/api/v1/camera/1/connected" => "true",
                "/api/v1/camera/1/camerastate" => "0",
                "/api/v1/focuser/2/connected" => "false",
                _ => throw new InvalidOperationException($"Unexpected request: {path}")
            };
            return Task.FromResult(Json($"{{\"ErrorNumber\":0,\"Value\":{value}}}"));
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