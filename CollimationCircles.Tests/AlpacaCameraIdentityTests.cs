using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaCameraIdentityTests
{
    [Fact]
    public void Resolve_UsesUniqueIdentityRatherThanSameNameOrOldNumber()
    {
        var selected = Camera(1, "id-a", "Same name");
        selected.ConnectionStatus = true;
        var wrong = Camera(1, "id-b", "Same name");
        var right = Camera(4, "id-a", "Renamed");
        var match = AlpacaCameraIdentity.Resolve(selected, [wrong, right]);
        Assert.Same(right, match);
        AlpacaCameraIdentity.UpdateEndpoint(selected, match);
        Assert.Equal(4, selected.DeviceNumber);
        Assert.Null(selected.ConnectionStatus);
        Assert.Equal("id-a", selected.AlpacaUniqueId);
        Assert.Equal("Same name", selected.Name);
    }

    [Fact]
    public void Resolve_WithoutUniqueIdKeepsOriginalEndpointEvenWhenNameMatchesElsewhere()
    {
        var selected = Camera(1, "", "Camera");
        var wrong = Camera(4, "", "Camera");
        var right = Camera(1, "", "Renamed");
        Assert.Same(right, AlpacaCameraIdentity.Resolve(selected, [wrong, right]));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.Resolve(selected, [wrong]));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.UpdateEndpoint(selected, wrong));
        Assert.Equal(1, selected.DeviceNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CameraClient_StartRejectsDifferentOrUnverifiableIdentityBeforeConnectingDevice(bool discoveryFails)
    {
        var handler = new ChangingDiscoveryHandler(discoveryFails);
        using var http = new HttpClient(handler);
        var client = new AlpacaCameraClient(http);
        var camera = Assert.Single(await client.Connect("localhost", 11111));
        Assert.Equal("id-a", camera.AlpacaUniqueId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.Start(camera, 1));
        Assert.Equal(2, handler.Requests);
        Assert.Equal(1, camera.DeviceNumber);
        Assert.Equal("id-a", camera.AlpacaUniqueId);
    }

    [Fact]
    public void Resolve_RejectsMissingDuplicateOrOtherServerIdentity()
    {
        var selected = Camera(1, "id-a", "Camera");
        var differentId = Camera(1, "id-b", "Camera");
        var duplicate1 = Camera(2, "id-a", "Camera");
        var duplicate2 = Camera(3, "id-a", "Camera");
        var otherServer = Camera(4, "id-a", "Camera");
        otherServer.ServerAddress = "other-host";
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.Resolve(selected, [differentId]));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.Resolve(selected, [duplicate1, duplicate2]));
        Assert.Throws<InvalidOperationException>(() => AlpacaCameraIdentity.Resolve(selected, [otherServer]));
        Assert.Equal(1, selected.DeviceNumber);
    }

    [Fact]
    public async Task Retry_UsesSameUniqueIdentityAndNeverFirstOrSameName()
    {
        var selected = Camera(1, "id-a", "Camera");
        var client = new RetryClient([Camera(1, "id-b", "Camera"), Camera(4, "id-a", "Renamed")]);
        var service = new CameraControlService(client, null);
        await service.StartCamera(selected, 7);
        Assert.Equal(new[] { 1, 4 }, client.StartedNumbers);
        Assert.Equal(4, selected.DeviceNumber);
        Assert.Equal("id-a", selected.AlpacaUniqueId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_RejectsUnrelatedDeviceAndDoesNotStartIt(bool hasUniqueId)
    {
        var selected = Camera(1, hasUniqueId ? "id-a" : "", "Camera");
        var client = new RetryClient([Camera(3, "id-b", "Camera")]);
        var service = new CameraControlService(client, null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartCamera(selected, 7));
        Assert.Equal(new[] { 1 }, client.StartedNumbers);
        Assert.Equal(1, selected.DeviceNumber);
    }

    private static Camera Camera(int number, string id, string name) => new()
    {
        APIType = APIType.Alpaca,
        ServerAddress = "localhost",
        ServerPort = 11111,
        DeviceNumber = number,
        AlpacaUniqueId = id,
        Name = name
    };

    private sealed class RetryClient(List<Camera> discovered) : IAlpacaCameraClient
    {
        public List<int> StartedNumbers { get; } = [];
        public bool IsConnected => true;
        public Task<List<Camera>> Connect(string address, int port)
        {
            Assert.Equal("localhost", address);
            Assert.Equal(11111, port);
            return Task.FromResult(discovered);
        }
        public Task Disconnect() => throw new InvalidOperationException("Unexpected disconnect");
        public Task Start(Camera camera, long generation)
        {
            StartedNumbers.Add(camera.DeviceNumber);
            if (StartedNumbers.Count == 1) throw new InvalidOperationException("Device not found");
            return Task.CompletedTask;
        }
        public Task Stop(Camera camera) => Task.CompletedTask;
        public void SetControl(Camera camera, ControlType controlName, double value) => throw new InvalidOperationException("Unexpected control");
    }

    private sealed class ChangingDiscoveryHandler(bool failSecond) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/management/v1/configureddevices", request.RequestUri!.AbsolutePath);
            Requests++;
            if (Requests == 2 && failSecond)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            string id = Requests == 1 ? "id-a" : "id-b";
            string json = $"{{\"ErrorNumber\":0,\"Value\":[{{\"DeviceType\":\"Camera\",\"DeviceNumber\":1,\"DeviceName\":\"Camera\",\"UniqueID\":\"{id}\"}}]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}