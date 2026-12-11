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
    public async Task Move_AbsoluteRequestOnRelativeOnlyDeviceSendsNothing()
    {
        var server = new FocuserServer { Absolute = false };
        await using var fixture = await Fixture.OpenAsync(server);

        Assert.Equal(DeviceCommandDispatch.NotSent, await fixture.Focuser.RequestMoveAsync(new FocuserMoveRequest.Absolute(50), CancellationToken.None));
        Assert.DoesNotContain("PUT /api/v1/focuser/1/move", server.Requests);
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
            FocuserQuarantine.Clear(AlpacaDeviceProvider.Identity(Identity, DeviceStatusKind.Focuser, 1));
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
