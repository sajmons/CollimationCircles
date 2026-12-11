using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

[Collection("FocuserQuarantine")]
public class ProviderFocuserControlServiceTests : IDisposable
{
    // The quarantine is process-wide, so an ambiguous move of one test must not block the next one.
    public ProviderFocuserControlServiceTests() => FocuserQuarantine.ClearAll();

    public void Dispose() => FocuserQuarantine.ClearAll();

    [Fact]
    public async Task Move_TimesOutWhenTheFocuserKeepsMoving()
    {
        await using var harness = new Harness(moveTimeout: TimeSpan.FromMilliseconds(100));
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/ismoving") ? Reply("true") : null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));

        Assert.True(harness.Service.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));
    }

    [Fact]
    public async Task DiscoveryFromOldServer_CannotBeSelectedAfterServerChangesBack()
    {
        await using var harness = new Harness();
        var service = harness.Service;
        var original = Assert.Single(await service.DiscoverFocusersAsync("first.test", 1111), f => f.DeviceNumber == 4);
        await service.DiscoverFocusersAsync("other.test", 2222);
        await service.DiscoverFocusersAsync("first.test", 1111);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectFocuserAsync(original));

        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/maxstep"));
    }

    [Fact]
    public async Task ClearDuringPendingDiscovery_DiscardsTheLateResult()
    {
        await using var harness = new Harness();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/management/v1/configureddevices")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var discovery = harness.Service.DiscoverFocusersAsync("first.test", 1111);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Service.ClearSelectedFocuser();
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => discovery);
    }

    [Fact]
    public async Task HaltDuringAmbiguousDispatch_WaitsAndKeepsMotionUnconfirmed()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
                throw new HttpRequestException("ambiguous move");
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = harness.Service.HaltAsync();
        try
        {
            Assert.False(halt.IsCompleted);
            Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/halt"));
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Contains("PUT first.test:1111/api/v1/focuser/4/halt", harness.Handler.Requests);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("halt")]
    public async Task MalformedCommandResponse_IsNeverAcknowledged(string command)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/" + command)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Value\":null}") }
                : null);

        if (command == "move")
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));
        else
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());

        Assert.True(harness.Service.IsStopUnconfirmed);
    }

    [Fact]
    public async Task RejectedMove_ReleasesTheFocuserForANewMove()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/move")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1025,\"ErrorMessage\":\"refused\"}") }
                : null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.MoveByAsync(10));

        Assert.False(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        Assert.Equal(110, await harness.Service.MoveByAsync(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationFailureAfterAcceptedMove_RequiresConfirmedHalt(bool canceled)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/ismoving")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));

        Assert.True(harness.Service.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        harness.Handler.Intercept = null;
        await harness.Service.HaltAsync();
        Assert.False(harness.Service.IsStopUnconfirmed);
        Assert.Equal(110, await harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
    }

    [Fact]
    public async Task EndpointChangedAndRestoredDuringHalt_RemainsUnconfirmedAndCannotRetry()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/halt"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var halt = harness.Service.HaltAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        focuser.DeviceNumber = 4;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        release.SetResult();

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Single(harness.Handler.Requests, r => r == "PUT first.test:1111/api/v1/focuser/4/halt");
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Reply(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}")
    };

    private sealed class Harness : IAsyncDisposable
    {
        private readonly HttpClient http;
        private ProviderFocuserControlService? service;
        private readonly TimeSpan moveTimeout;

        public Harness(TimeSpan? moveTimeout = null)
        {
            this.moveTimeout = moveTimeout ?? TimeSpan.FromSeconds(10);
            http = new HttpClient(Handler);
        }

        public Handler Handler { get; } = new();

        // A long poll interval keeps discovery to its first snapshot so it does not interfere with the requests under test.
        public ProviderFocuserControlService Service => service ??= new ProviderFocuserControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
            new DeviceFeatureRegistry<IFocuserMotionCommands>([new AlpacaFocuserMotionFeatureAdapter()]),
            new DeviceFeatureRegistry<IFocuserPositionFeature>([new AlpacaFocuserPositionFeatureAdapter()]),
            TimeSpan.FromMilliseconds(5), moveTimeout, TimeSpan.FromMinutes(10));

        public async Task<Focuser> DiscoverAndSelectAsync()
        {
            var focuser = Assert.Single(await Service.DiscoverFocusersAsync("first.test", 1111), f => f.DeviceNumber == 4);
            Assert.Equal(100, await Service.SelectFocuserAsync(focuser));
            return focuser;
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
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }
        public string Devices { get; set; } =
            "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Focuser 4\"},{\"DeviceType\":\"Focuser\",\"DeviceNumber\":5,\"DeviceName\":\"Focuser 5\"}]";
        public bool Absolute { get; set; } = true;
        public int Position { get; set; } = 100;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");
            var intercept = Intercept;
            if (intercept is not null)
            {
                var result = await intercept(request, cancellationToken);
                if (result is not null) return result;
            }

            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Put && path.EndsWith("/move") && Absolute)
            {
                var target = body.Split('&').Single(part => part.StartsWith("Position=", StringComparison.Ordinal))["Position=".Length..];
                Position = int.Parse(target, System.Globalization.CultureInfo.InvariantCulture);
            }

            var value = path switch
            {
                "/management/v1/configureddevices" => Devices,
                var p when p.EndsWith("/connected") => "true",
                var p when p.EndsWith("/absolute") => Absolute ? "true" : "false",
                var p when p.EndsWith("/maxstep") => "1000",
                var p when p.EndsWith("/maxincrement") => "100",
                var p when p.EndsWith("/position") => Position.ToString(System.Globalization.CultureInfo.InvariantCulture),
                var p when p.EndsWith("/ismoving") => "false",
                var p when p.EndsWith("/move") || p.EndsWith("/halt") => "null",
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return path == "/management/v1/configureddevices"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) }
                : Reply(value);
        }
    }
}
