using System.Collections.Concurrent;
using System.Net;
using CollimationCircles.Controls;
using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

public class AlpacaMountMotionFeatureTests
{
    [Theory]
    [InlineData(1d, 50)]
    [InlineData(800d, 400)]
    public void PulseDuration_FollowsTheSpeedScaleWithinTheCycle(double multiplier, int expected) =>
        Assert.Equal(expected, AlpacaMountMotionFeatureAdapter.GetPulseDurationMilliseconds(TelescopeSpeedScale.ToDegreesPerSecond(multiplier)));

    [Fact]
    public void PulseDuration_GrowsWithTheSpeed()
    {
        var slow = AlpacaMountMotionFeatureAdapter.GetPulseDurationMilliseconds(TelescopeSpeedScale.ToDegreesPerSecond(8));
        var fast = AlpacaMountMotionFeatureAdapter.GetPulseDurationMilliseconds(TelescopeSpeedScale.ToDegreesPerSecond(128));

        Assert.True(slow < fast);
    }

    [Fact]
    public async Task Start_OnTrackingMountWithPulseGuide_UsesPulsesAndNoAxisMovement()
    {
        await using var harness = new Harness { Handler = { CanPulseGuide = true } };
        await harness.SelectAsync();

        await harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None);
        await harness.Service.StopMotion();

        Assert.Contains("pulseguide", harness.Handler.Endpoints);
        Assert.DoesNotContain(harness.Handler.Bodies, b => b.StartsWith("Rate=", StringComparison.Ordinal) && b != "Rate=0");
    }

    [Fact]
    public async Task Start_WhenParked_IsRefusedWithoutMovement()
    {
        await using var harness = new Harness { Handler = { Parked = true } };
        await harness.SelectAsync();

        await Assert.ThrowsAsync<MotionNotStartedException>(() => harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None));

        Assert.DoesNotContain("moveaxis", harness.Handler.Endpoints);
        Assert.DoesNotContain("pulseguide", harness.Handler.Endpoints);
    }

    [Fact]
    public async Task Start_WhenAlreadyPulseGuiding_IsRefused()
    {
        await using var harness = new Harness { Handler = { CanPulseGuide = true, PulseGuiding = true } };
        await harness.SelectAsync();

        await Assert.ThrowsAsync<MotionNotStartedException>(() => harness.Service.StartMotion(TelescopeDirection.Left, Speed, CancellationToken.None));

        Assert.DoesNotContain("pulseguide", harness.Handler.Endpoints);
    }

    [Fact]
    public async Task Start_ClampsTheRateToTheAxisLimit()
    {
        await using var harness = new Harness { Handler = { AxisMaximum = 0.01 } };
        await harness.SelectAsync();

        await harness.Service.StartMotion(TelescopeDirection.Up, TelescopeSpeedScale.ToDegreesPerSecond(800), CancellationToken.None);

        Assert.Contains("Rate=0.01", harness.Handler.Bodies);
        await harness.Service.StopMotion();
    }

    [Fact]
    public async Task Start_Diagonal_MovesBothAxesAndStopZeroesBoth()
    {
        await using var harness = new Harness();
        await harness.SelectAsync();

        await harness.Service.StartMotion(TelescopeDirection.UpRight, Speed, CancellationToken.None);
        Assert.Equal(2, harness.Handler.Moves.Count(m => !m.Split('&').Contains("Rate=0")));

        await harness.Service.StopMotion();

        Assert.Equal(2, harness.Handler.Bodies.Count(b => b == "Rate=0"));
        Assert.Contains("abortslew", harness.Handler.Endpoints);
    }

    [Fact]
    public async Task Start_WhenAnAxisIsNotImplemented_FallsBackToTheOtherAxis()
    {
        await using var harness = new Harness { Handler = { NotImplementedAxes = { 1 } } };
        await harness.SelectAsync();

        await harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None);

        var started = harness.Handler.Moves.Where(m => !m.Split('&').Contains("Rate=0")).ToArray();
        Assert.Contains(started, m => m.Contains("Axis=0", StringComparison.Ordinal));
        await harness.Service.StopMotion();
    }

    [Fact]
    public async Task Start_WhenNoAxisAcceptsMovement_IsReportedAsNotStarted()
    {
        await using var harness = new Harness { Handler = { NotImplementedAxes = { 0, 1 } } };
        await harness.SelectAsync();

        await Assert.ThrowsAsync<MotionNotStartedException>(() => harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None));
    }

    [Fact]
    public async Task Start_WhenTransportFailsAfterDispatch_BlocksNewMotionUntilReconnect()
    {
        await using var harness = new Harness { Handler = { FailMoveWithTransportError = true } };
        await harness.SelectAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None));
        harness.Handler.FailMoveWithTransportError = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());

        await Assert.ThrowsAsync<MotionNotStartedException>(() => harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None));
    }

    [Fact]
    public async Task Stop_IsNotConfirmed_WhileTheMountStillSlews()
    {
        await using var harness = new Harness();
        await harness.SelectAsync();
        await harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None);
        harness.Handler.Slewing = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());

        harness.Handler.Slewing = false;
        await harness.Service.StopMotion();
    }

    [Fact]
    public async Task Stop_RejectedByTheDevice_IsNotConfirmed()
    {
        await using var harness = new Harness();
        await harness.SelectAsync();
        await harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None);
        harness.Handler.RejectStop = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());

        harness.Handler.RejectStop = false;
        await harness.Service.StopMotion();
    }

    [Fact]
    public async Task Stop_WithoutAnyStart_SendsNothing()
    {
        await using var harness = new Harness();
        await harness.SelectAsync();
        var before = harness.Handler.Endpoints.Count;

        await harness.Service.StopMotion();

        Assert.Equal(before, harness.Handler.Endpoints.Count);
    }

    [Fact]
    public async Task Stop_AfterDisconnect_StillStopsTheMovingMount()
    {
        await using var harness = new Harness();
        await harness.SelectAsync();
        await harness.Service.StartMotion(TelescopeDirection.Up, Speed, CancellationToken.None);

        harness.Service.ClearSelectedMount();
        await harness.Service.StopMotion();

        Assert.Contains("abortslew", harness.Handler.Endpoints);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.StopMotion());
    }

    private static double Speed => TelescopeSpeedScale.ToDegreesPerSecond(64);

    private sealed class Harness : IAsyncDisposable
    {
        private readonly HttpClient http;
        private ProviderTelescopeControlService? service;

        public Harness() => http = new HttpClient(Handler);

        public Handler Handler { get; } = new();

        public ProviderTelescopeControlService Service => service ??= new ProviderTelescopeControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
            new DeviceFeatureRegistry<IMountStateFeature>([new AlpacaMountStateFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountInfoFeature>([new AlpacaMountInfoFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountMotionCommands>([new AlpacaMountMotionFeatureAdapter(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500))]),
            TimeSpan.FromMinutes(10));

        public async Task SelectAsync()
        {
            var mount = Assert.Single(await Service.DiscoverMountsAsync("first.test", 1111));
            Service.SelectMount(mount);
        }

        public async ValueTask DisposeAsync()
        {
            if (service is not null) await service.DisposeAsync();
            http.Dispose();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<string> EndpointsQueue { get; } = new();
        public ConcurrentQueue<string> BodiesQueue { get; } = new();
        public ConcurrentQueue<string> MovesQueue { get; } = new();
        public HashSet<int> NotImplementedAxes { get; } = [];

        public IReadOnlyCollection<string> Endpoints => EndpointsQueue.ToArray();
        public IReadOnlyCollection<string> Bodies => BodiesQueue.ToArray();
        public IReadOnlyCollection<string> Moves => MovesQueue.ToArray();

        public bool CanPulseGuide { get; set; }
        public bool PulseGuiding { get; set; }
        public bool Parked { get; set; }
        public volatile bool Slewing;
        public double AxisMaximum { get; set; } = 4.0;
        public volatile bool FailMoveWithTransportError;
        public volatile bool RejectStop;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var parts = body.Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith("Client", StringComparison.Ordinal)).ToArray();
            var property = uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];
            EndpointsQueue.Enqueue(property);
            foreach (var part in parts) BodiesQueue.Enqueue(part);

            if (uri.AbsolutePath == "/management/v1/configureddevices")
                return Ok("[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":2,\"DeviceName\":\"Test mount\"}]", raw: true);

            if (property == "moveaxis")
            {
                MovesQueue.Enqueue(string.Join('&', parts));
                var axis = int.Parse(parts.Single(p => p.StartsWith("Axis=", StringComparison.Ordinal))[5..]);
                var stopping = parts.Contains("Rate=0");
                if (stopping && RejectStop) return Error(1025);
                if (!stopping && FailMoveWithTransportError) throw new HttpRequestException("connection lost");
                if (!stopping && NotImplementedAxes.Contains(axis)) return Error(0x400);
                return Ok("null");
            }
            if (property == "abortslew") return RejectStop ? Error(1025) : Ok("null");

            var value = property switch
            {
                "connected" => "true",
                "tracking" => "true",
                "atpark" => Parked ? "true" : "false",
                "slewing" => Slewing ? "true" : "false",
                "canpulseguide" => CanPulseGuide ? "true" : "false",
                "ispulseguiding" => PulseGuiding ? "true" : "false",
                "axisrates" => $"[{{\"Minimum\":0.0,\"Maximum\":{AxisMaximum.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]",
                "pulseguide" => "null",
                "focallength" => "2.0",
                "aperturediameter" => "0.2",
                "aperturearea" => "0.0314159265358979",
                "rightascension" => "5.5",
                "declination" => "-10.25",
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return Ok(value);
        }

        private static HttpResponseMessage Ok(string value, bool raw = false) =>
            new(HttpStatusCode.OK) { Content = new StringContent(raw ? value : $"{{\"ErrorNumber\":0,\"Value\":{value}}}") };

        private static HttpResponseMessage Error(int number) =>
            new(HttpStatusCode.OK) { Content = new StringContent($"{{\"ErrorNumber\":{number},\"ErrorMessage\":\"error\"}}") };
    }
}
