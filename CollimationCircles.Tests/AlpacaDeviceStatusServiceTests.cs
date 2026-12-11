using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaDeviceStatusServiceTests
{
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

    private sealed class Handler(Func<HttpRequestMessage, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response(request)) });
        }
    }
}