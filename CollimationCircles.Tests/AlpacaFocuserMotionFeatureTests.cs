using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

[Collection("FocuserQuarantine")]
public class AlpacaFocuserMotionFeatureTests
{
    [Fact]
    public async Task Move_InwardOnAbsoluteDeviceTargetsLowerPosition()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);

        var result = await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Inward, 10), CancellationToken.None);

        Assert.Equal(DeviceCommandDispatch.Accepted, result);
        Assert.Equal(90, server.Target);
    }

    [Fact]
    public async Task Move_OutwardOnRelativeOnlyDeviceSendsSignedSteps()
    {
        var server = new FocuserServer { Absolute = false };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(DeviceCommandDispatch.Accepted,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Inward, 25), CancellationToken.None));
        Assert.Equal(-25, server.Target);
        Assert.DoesNotContain("GET /api/v1/focuser/1/position", server.Requests);
    }

    [Theory]
    [InlineData(true, 5, 0)]
    [InlineData(false, 1500, 0)]
    public async Task Move_OutsideDeviceLimitsSendsNothing(bool inward, int steps, int position)
    {
        var server = new FocuserServer { Position = position, MaxIncrement = 1000 };
        await using var fixture = await Fixture.OpenAsync(server);
        var direction = inward ? FocuserDirection.Inward : FocuserDirection.Outward;

        Assert.Equal(DeviceCommandDispatch.NotSent, await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(direction, steps), CancellationToken.None));
        Assert.DoesNotContain("PUT /api/v1/focuser/1/move", server.Requests);
    }

    [Fact]
    public async Task Move_AbsoluteRequestOnRelativeOnlyDeviceSendsNothing()
    {
        var server = new FocuserServer { Absolute = false };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(DeviceCommandDispatch.NotSent, await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Absolute(50), CancellationToken.None));
        Assert.DoesNotContain("PUT /api/v1/focuser/1/move", server.Requests);
    }

    [Fact]
    public async Task Move_IsBlockedUntilQuiescenceIsObserved()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);
        var request = new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10);
        Assert.Equal(DeviceCommandDispatch.Accepted, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));

        Assert.Equal(DeviceCommandDispatch.NotSent, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));
        Assert.Equal(FocuserMotionObservation.Moving, await fixture.Focuser.ObserveQuiescenceAsync(CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.NotSent, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));

        server.FinishMove();
        Assert.Equal(FocuserMotionObservation.Stopped, await fixture.Focuser.ObserveQuiescenceAsync(CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.Accepted, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task Move_StateIsSharedByEveryFeatureForTheSameDevice()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);
        var other = fixture.CreateFeature();
        var request = new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10);

        Assert.Equal(DeviceCommandDispatch.Accepted, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.NotSent, await other.RequestMoveAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task Halt_ConfirmsOnlyAfterFreshObservationOfStoppedMotion()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);
        await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None);

        Assert.Equal(FocuserMotionObservation.Unknown, await fixture.Focuser.ObserveMotionAsync(CancellationToken.None));
        Assert.Equal(FocuserHaltOutcome.Confirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.Accepted,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
    }

    [Fact]
    public async Task Halt_IsUnconfirmedWhileFocuserKeepsMoving()
    {
        var server = new FocuserServer { HaltKeepsMoving = true };
        await using var fixture = await Fixture.OpenAsync(server);
        await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None);

        Assert.Equal(FocuserHaltOutcome.Unconfirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.NotSent,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
    }

    [Fact]
    public async Task AmbiguousMove_NeverAllowsConfirmedStopOrNewMove()
    {
        var server = new FocuserServer { FailMove = true };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(DeviceCommandDispatch.Indeterminate,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
        server.FailMove = false;

        Assert.Equal(FocuserHaltOutcome.Unconfirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));
        Assert.Equal(FocuserMotionObservation.Unknown, await fixture.Focuser.ObserveQuiescenceAsync(CancellationToken.None));
        Assert.Equal(DeviceCommandDispatch.NotSent,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
    }

    [Fact]
    public async Task AmbiguousMove_QuarantineSurvivesAReconnectOfTheServer()
    {
        var server = new FocuserServer { FailMove = true };
        await using (var first = await Fixture.OpenAsync(server))
        {
            first.KeepQuarantine = true;
            Assert.Equal(DeviceCommandDispatch.Indeterminate,
                await first.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
        }
        server.FailMove = false;

        await using var second = await Fixture.OpenAsync(server, resetQuarantine: false);

        Assert.Equal(DeviceCommandDispatch.NotSent,
            await second.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
        Assert.Single(server.Requests, r => r == "PUT /api/v1/focuser/1/move");
    }

    [Fact]
    public async Task AmbiguousMove_IsReadoptedAfterAnAcceptedHaltTheSettleTimeAndIdleObservations()
    {
        var settle = FocuserQuarantine.SettleTime;
        var interval = FocuserQuarantine.ProbeInterval;
        try
        {
            var server = new FocuserServer { FailMove = true };
            await using var fixture = await Fixture.OpenAsync(server);
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None);
            server.FailMove = false;

            // Still inside the settle time: the halt is accepted but the stop cannot be confirmed.
            FocuserQuarantine.SettleTime = TimeSpan.FromMinutes(5);
            Assert.Equal(FocuserHaltOutcome.Unconfirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));
            Assert.True(FocuserQuarantine.IsQuarantined(fixture.Focuser.Identity));

            FocuserQuarantine.SettleTime = TimeSpan.Zero;
            FocuserQuarantine.ProbeInterval = TimeSpan.FromMilliseconds(1);
            Assert.Equal(FocuserHaltOutcome.Confirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));

            Assert.False(FocuserQuarantine.IsQuarantined(fixture.Focuser.Identity));
            Assert.Equal(DeviceCommandDispatch.Accepted,
                await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
        }
        finally
        {
            FocuserQuarantine.SettleTime = settle;
            FocuserQuarantine.ProbeInterval = interval;
        }
    }

    [Fact]
    public async Task AmbiguousMove_IsNotReadoptedWhileTheFocuserStillMoves()
    {
        var settle = FocuserQuarantine.SettleTime;
        try
        {
            var server = new FocuserServer { FailMove = true, Moving = true };
            await using var fixture = await Fixture.OpenAsync(server);
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None);
            server.FailMove = false;
            server.HaltKeepsMoving = true;
            FocuserQuarantine.SettleTime = TimeSpan.Zero;

            Assert.Equal(FocuserHaltOutcome.Unconfirmed, await FocuserHaltCoordinator.HaltAsync(fixture.Focuser, CancellationToken.None));
            Assert.True(FocuserQuarantine.IsQuarantined(fixture.Focuser.Identity));
        }
        finally
        {
            FocuserQuarantine.SettleTime = settle;
        }
    }

    [Fact]
    public async Task Move_AlpacaErrorIsRejectedAndDoesNotBlockLaterMoves()
    {
        var server = new FocuserServer { MoveError = 1025 };
        await using var fixture = await Fixture.OpenAsync(server);
        var request = new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10);

        Assert.Equal(DeviceCommandDispatch.Rejected, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));
        server.MoveError = 0;
        Assert.Equal(DeviceCommandDispatch.Accepted, await fixture.Focuser.RequestMoveAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task Move_UnreadableCapabilitiesSendNothing()
    {
        var server = new FocuserServer { FailReads = true };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(DeviceCommandDispatch.NotSent,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), CancellationToken.None));
        Assert.DoesNotContain("PUT /api/v1/focuser/1/move", server.Requests);
    }

    [Fact]
    public async Task Move_CancelledBeforeDispatchSendsNothing()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Equal(DeviceCommandDispatch.NotSent,
            await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Outward, 10), cancellation.Token));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Observation_IsUnknownWhenTheDeviceCannotBeRead()
    {
        var server = new FocuserServer { FailReads = true };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(FocuserMotionObservation.Unknown, await fixture.Focuser.ObserveQuiescenceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Registry_OnlyCreatesFeaturesForFocusers()
    {
        var server = new FocuserServer();
        await using var fixture = await Fixture.OpenAsync(server);
        var registry = new DeviceFeatureRegistry<IFocuserMotionCommands>([new AlpacaFocuserMotionFeatureAdapter()]);

        Assert.False(registry.TryCreate(fixture.Connection, AlpacaDeviceProvider.Identity(fixture.Identity, DeviceStatusKind.Camera, 1), out var camera));
        Assert.Null(camera);
        Assert.False(registry.TryCreate(fixture.Connection, AlpacaDeviceProvider.Identity(fixture.Identity, DeviceStatusKind.Telescope, 1), out _));
        Assert.True(registry.TryCreate(fixture.Connection, AlpacaDeviceProvider.Identity(fixture.Identity, DeviceStatusKind.Focuser, 1), out var focuser));
        Assert.Equal(AlpacaDeviceProvider.Identity(fixture.Identity, DeviceStatusKind.Focuser, 1), focuser!.Identity);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly HttpClient http;
        private readonly DeviceFeatureRegistry<IFocuserMotionCommands> registry = new([new AlpacaFocuserMotionFeatureAdapter()]);

        private Fixture(HttpClient http, ConnectionIdentity identity, IDeviceProviderConnection connection)
        {
            this.http = http;
            Identity = identity;
            Connection = connection;
            Focuser = CreateFeature();
        }

        public ConnectionIdentity Identity { get; }
        public IDeviceProviderConnection Connection { get; }
        public IFocuserMotionCommands Focuser { get; }

        // Lets a test carry the quarantine over to a second connection.
        public bool KeepQuarantine { get; set; }
        public static async Task<Fixture> OpenAsync(FocuserServer server, bool resetQuarantine = true)
        {
            var http = new HttpClient(server);
            var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
            var identity = AlpacaDeviceProvider.Identity("localhost", 11111);
            if (resetQuarantine) FocuserQuarantine.Clear(AlpacaDeviceProvider.Identity(identity, DeviceStatusKind.Focuser, 1));
            return new Fixture(http, identity, await provider.OpenConnectionAsync(identity, CancellationToken.None));
        }

        public IFocuserMotionCommands CreateFeature()
        {
            var device = AlpacaDeviceProvider.Identity(Identity, DeviceStatusKind.Focuser, 1);
            Assert.True(registry.TryCreate(Connection, device, out var feature));
            return feature!.Value;
        }

        public async ValueTask DisposeAsync()
        {
            if (!KeepQuarantine) FocuserQuarantine.Clear(AlpacaDeviceProvider.Identity(Identity, DeviceStatusKind.Focuser, 1));
            await Connection.DisposeAsync();
            http.Dispose();
        }
    }

    internal sealed class FocuserServer : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool Absolute { get; set; } = true;
        public int Position { get; set; } = 100;
        public int MaxStep { get; set; } = 1000;
        public int MaxIncrement { get; set; } = 500;
        public bool Moving { get; set; }
        public int Target { get; private set; }
        public bool FailMove { get; set; }
        public bool FailReads { get; set; }
        public int MoveError { get; set; }
        public bool HaltKeepsMoving { get; set; }

        public void FinishMove()
        {
            Moving = false;
            Position = Target;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            Requests.Add(key);
            switch (key)
            {
                case "PUT /api/v1/focuser/1/move":
                    if (FailMove) throw new HttpRequestException("Connection lost");
                    if (MoveError != 0) return Json($"{{\"ErrorNumber\":{MoveError},\"ErrorMessage\":\"refused\"}}");
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    Target = int.Parse(body.Split('&').Single(part => part.StartsWith("Position=")).Substring("Position=".Length));
                    Moving = true;
                    return Json("{\"ErrorNumber\":0}");
                case "PUT /api/v1/focuser/1/halt":
                    if (!HaltKeepsMoving) Moving = false;
                    return Json("{\"ErrorNumber\":0}");
            }

            if (FailReads) throw new HttpRequestException("Connection lost");
            return key switch
            {
                "GET /api/v1/focuser/1/absolute" => Value(Absolute ? "true" : "false"),
                "GET /api/v1/focuser/1/maxstep" => Value(MaxStep.ToString()),
                "GET /api/v1/focuser/1/maxincrement" => Value(MaxIncrement.ToString()),
                "GET /api/v1/focuser/1/position" => Value(Position.ToString()),
                "GET /api/v1/focuser/1/ismoving" => Value(Moving ? "true" : "false"),
                _ => throw new InvalidOperationException($"Unexpected request: {key}")
            };
        }

        private static HttpResponseMessage Value(string value) => Json($"{{\"ErrorNumber\":0,\"Value\":{value}}}");

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };
    }
}
