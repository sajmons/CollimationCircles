using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaDeviceStatusServiceTests
{
    [Theory]
    [InlineData((int)DeviceStatusKind.Camera, "camera", "camerastate", "2", true)]
    [InlineData((int)DeviceStatusKind.Camera, "camera", "camerastate", "0", false)]
    [InlineData((int)DeviceStatusKind.Telescope, "telescope", "slewing", "true", true)]
    [InlineData((int)DeviceStatusKind.Focuser, "focuser", "ismoving", "false", false)]
    public async Task ReadActivity_MapsDeviceAndValue(int kindValue, string type, string property, string value, bool expected)
    {
        var kind = (DeviceStatusKind)kindValue;
        var handler = new Handler(_ => $"{{\"ErrorNumber\":0,\"Value\":{value}}}");
        using var http = new HttpClient(handler);
        var service = new AlpacaDeviceStatusService(http);

        Assert.Equal(expected, await service.ReadActivityAsync("localhost", 11111, kind, 3, CancellationToken.None));
        Assert.Equal($"/api/v1/{type}/3/{property}", handler.Path);
        Assert.Contains("ClientID=7342", handler.Query);
        Assert.Contains("ClientTransactionID=", handler.Query);
    }

    [Theory]
    [InlineData("5")]
    [InlineData("6")]
    [InlineData("-1")]
    [InlineData("true")]
    public async Task ReadActivity_RejectsInvalidOrErrorCameraState(string value)
    {
        using var http = new HttpClient(new Handler(_ => $"{{\"ErrorNumber\":0,\"Value\":{value}}}"));
        var service = new AlpacaDeviceStatusService(http);
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.ReadActivityAsync("localhost", 11111, DeviceStatusKind.Camera, 0, CancellationToken.None));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ErrorNumber\":1,\"Value\":true}")]
    [InlineData("{\"ErrorNumber\":0,\"Value\":1}")]
    [InlineData("not-json")]
    public async Task ReadConnection_RejectsMissingInvalidAndFailedResponses(string json)
    {
        using var http = new HttpClient(new Handler(_ => json));
        var service = new AlpacaDeviceStatusService(http);
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.ReadConnectionAsync("localhost", 11111, DeviceStatusKind.Focuser, 2, CancellationToken.None));
    }

    [Fact]
    public async Task SetConnection_SendsCommandAndReadConnectionUsesFreshObservation()
    {
        var handler = new Handler(request => request.Method == HttpMethod.Put ? "{\"errornumber\":0}" : "{\"errornumber\":0,\"value\":false}");
        using var http = new HttpClient(handler);
        var service = new AlpacaDeviceStatusService(http);
        await service.SetConnectionAsync("localhost", 11111, DeviceStatusKind.Telescope, 4, true, CancellationToken.None);
        Assert.Equal(HttpMethod.Put, handler.Method);
        Assert.Equal("/api/v1/telescope/4/connected", handler.Path);
        Assert.Contains("Connected=true", handler.Body);
        Assert.Contains("ClientID=7342", handler.Body);
        Assert.Contains("ClientTransactionID=", handler.Body);
        Assert.False(await service.ReadConnectionAsync("localhost", 11111, DeviceStatusKind.Telescope, 4, CancellationToken.None));
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal(2, handler.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ErrorNumber\":1025}")]
    [InlineData("{\"ErrorNumber\":\"0\"}")]
    [InlineData("not-json")]
    public async Task SetConnection_RejectsInvalidOrUnsuccessfulResponses(string json)
    {
        using var http = new HttpClient(new Handler(_ => json));
        var service = new AlpacaDeviceStatusService(http);
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetConnectionAsync("localhost", 11111, DeviceStatusKind.Camera, 0, true, CancellationToken.None));
    }

    [Fact]
    public async Task HttpFailureAndInvalidAddressAreReportedAsStatusErrors()
    {
        var handler = new Handler(_ => "{}", HttpStatusCode.ServiceUnavailable);
        using var http = new HttpClient(handler);
        var service = new AlpacaDeviceStatusService(http);
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.ReadConnectionAsync("localhost", 11111, DeviceStatusKind.Camera, 0, CancellationToken.None));
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetConnectionAsync("localhost", -2, DeviceStatusKind.Camera, 0, true, CancellationToken.None));
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public async Task CancelledRequest_PropagatesCancellation()
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Request should not run")));
        var service = new AlpacaDeviceStatusService(http);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadConnectionAsync("localhost", 11111, DeviceStatusKind.Camera, 0, cancelled.Token));
    }

    private sealed class Handler(Func<HttpRequestMessage, string> response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string Path { get; private set; } = "";
        public string Query { get; private set; } = "";
        public string Body { get; private set; } = "";
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            Query = request.RequestUri.Query;
            Body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response(request)) };
        }
    }
}