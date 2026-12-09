using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace CollimationCircles.Tests;

public class AlpacaPulseGuideStopTests
{
    [Theory]
    [InlineData(1d, 50)]
    [InlineData(28.2842712474619d, 200)]
    [InlineData(800d, 400)]
    public void PulseDuration_ScalesWithSpeed(double multiplier, int expectedMilliseconds) =>
        Assert.Equal(expectedMilliseconds, AlpacaTelescopeClient.GetPulseDurationMilliseconds(multiplier * 0.00418d));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_WaitsForInFlightPulseAndRequiresValidIdleStatus(bool validIdleStatus)
    {
        var handler = new PulseHandler { ValidIdleStatus = validIdleStatus };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await handler.PulseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var stop = client.StopMotion();
            Assert.False(stop.IsCompleted);
            Assert.Single(handler.Requests, endpoint => endpoint == "ispulseguiding");
            handler.CompletePulse.TrySetResult();
            if (validIdleStatus)
                await stop.WaitAsync(TimeSpan.FromSeconds(5));
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Single(handler.Requests, endpoint => endpoint == "pulseguide");
            Assert.Equal(2, handler.Requests.Count(endpoint => endpoint == "ispulseguiding"));
            Assert.Single(handler.Requests, endpoint => endpoint == "abortslew");
            Assert.Equal(2, handler.Requests.Count(endpoint => endpoint == "moveaxis"));
        }
        finally
        {
            handler.CompletePulse.TrySetResult();
        }
    }

    [Fact]
    public async Task Stop_WhenInFlightPulseTimesOut_ReportsUnconfirmedStop()
    {
        var handler = new PulseHandler { ValidIdleStatus = true, FailPulse = true };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await handler.PulseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = client.StopMotion();
        handler.CompletePulse.TrySetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(handler.Requests, endpoint => endpoint == "ispulseguiding");
        Assert.Single(handler.Requests, endpoint => endpoint == "abortslew");
    }

    [Fact]
    public async Task ServerChangesDuringPulseAndStop_UseOriginalEndpointUntilIdle()
    {
        var handler = new PulseHandler { ValidIdleStatus = true };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await handler.PulseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var other = Assert.Single(await client.DiscoverMountsAsync("otherhost", 22222));
            client.SelectMount(other);
            var stop = client.StopMotion();
            await client.DiscoverMountsAsync("localhost", 11111);
            client.SelectMount(mount);
            handler.CompletePulse.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
            var commands = handler.Addresses.Where(uri => uri.AbsolutePath.EndsWith("/pulseguide") ||
                uri.AbsolutePath.EndsWith("/abortslew") || uri.AbsolutePath.EndsWith("/moveaxis") ||
                uri.AbsolutePath.EndsWith("/ispulseguiding")).ToArray();
            Assert.NotEmpty(commands);
            Assert.All(commands, uri =>
            {
                Assert.Equal("localhost", uri.Host);
                Assert.Equal(11111, uri.Port);
                Assert.StartsWith("/api/v1/telescope/0/", uri.AbsolutePath);
            });
            Assert.Single(handler.Requests, endpoint => endpoint == "pulseguide");
        }
        finally
        {
            handler.CompletePulse.TrySetResult();
        }
    }

    private sealed class PulseHandler : HttpMessageHandler
    {
        public bool ValidIdleStatus { get; init; }
        public bool FailPulse { get; init; }
        public TaskCompletionSource PulseStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompletePulse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<Uri> Addresses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var endpoint = request.RequestUri!.Segments[^1];
            Requests.Enqueue(endpoint);
            Addresses.Enqueue(request.RequestUri);
            if (endpoint == "pulseguide")
            {
                PulseStarted.TrySetResult();
                await CompletePulse.Task.WaitAsync(token);
                if (FailPulse)
                    throw new TaskCanceledException("Pulse response timed out");
            }
            var json = endpoint switch
            {
                "configureddevices" => "{\"Value\":[{\"DeviceType\":\"Telescope\",\"DeviceName\":\"Test mount\",\"DeviceNumber\":0,\"UniqueID\":\"mount-0\"}],\"ErrorNumber\":0}",
                "connected" or "canpulseguide" => "{\"Value\":true,\"ErrorNumber\":0}",
                "atpark" or "slewing" => "{\"Value\":false,\"ErrorNumber\":0}",
                "axisrates" => "{\"Value\":[],\"ErrorNumber\":0}",
                "moveaxis" or "abortslew" => "{\"ErrorNumber\":1024,\"ErrorMessage\":\"Not implemented\"}",
                "pulseguide" => "{\"ErrorNumber\":0}",
                "ispulseguiding" when !PulseStarted.Task.IsCompleted || ValidIdleStatus => "{\"Value\":false,\"ErrorNumber\":0}",
                "ispulseguiding" => "{\"Value\":null,\"ErrorNumber\":0}",
                _ => throw new InvalidOperationException($"Unexpected request: {endpoint}")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
