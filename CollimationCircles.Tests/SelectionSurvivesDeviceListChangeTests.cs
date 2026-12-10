using System.Net;
using CollimationCircles.Devices;
using CollimationCircles.Services.Alpaca;

namespace CollimationCircles.Tests;

public class SelectionSurvivesDeviceListChangeTests
{
    [Fact]
    public async Task Mount_KeepsWorkingAfterTheServerDeviceListChanges()
    {
        using var handler = new ListHandler();
        using var http = new HttpClient(handler);
        await using var service = new ProviderTelescopeControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMilliseconds(20))]),
            new DeviceFeatureRegistry<IMountStateFeature>([new AlpacaMountStateFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountInfoFeature>([new AlpacaMountInfoFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountMotionCommands>([new AlpacaMountMotionFeatureAdapter(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500))]),
            TimeSpan.FromMinutes(10));
        var mount = Assert.Single(await service.DiscoverMountsAsync("first.test", 1111));
        service.SelectMount(mount);
        Assert.True(await service.GetTrackingAsync());

        await handler.ChangeDeviceListAsync();

        Assert.True(await service.GetTrackingAsync());
        Assert.True(await service.GetParkedAsync() is false);
    }

    [Fact]
    public async Task Focuser_KeepsWorkingAfterTheServerDeviceListChanges()
    {
        using var handler = new ListHandler();
        using var http = new HttpClient(handler);
        await using var service = new ProviderFocuserControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMilliseconds(20))]),
            new DeviceFeatureRegistry<IFocuserMotionCommands>([new AlpacaFocuserMotionFeatureAdapter()]),
            new DeviceFeatureRegistry<IFocuserPositionFeature>([new AlpacaFocuserPositionFeatureAdapter()]),
            TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(10));
        var focuser = Assert.Single(await service.DiscoverFocusersAsync("first.test", 1111));
        Assert.Equal(10, await service.SelectFocuserAsync(focuser));

        await handler.ChangeDeviceListAsync();

        Assert.Equal(10, await service.MoveByAsync(0));
    }

    private sealed class ListHandler : HttpMessageHandler
    {
        private int listRequests;
        private volatile bool extraDevice;

        public async Task ChangeDeviceListAsync()
        {
            extraDevice = true;
            int start = Volatile.Read(ref listRequests);
            while (Volatile.Read(ref listRequests) < start + 4) await Task.Delay(10).WaitAsync(TimeSpan.FromSeconds(5));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/management/v1/configureddevices")
            {
                Interlocked.Increment(ref listRequests);
                var extra = extraDevice
                    ? ",{\"DeviceType\":\"Camera\",\"DeviceNumber\":0,\"DeviceName\":\"Camera\",\"UniqueID\":\"cam\"}"
                    : string.Empty;
                return Task.FromResult(Json("[{\"DeviceType\":\"Telescope\",\"DeviceNumber\":2,\"DeviceName\":\"Mount\",\"UniqueID\":\"mount-uid\"}," +
                    "{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Focuser\",\"UniqueID\":\"focuser-uid\"}" + extra + "]"));
            }
            var value = path[(path.LastIndexOf('/') + 1)..] switch
            {
                "connected" or "tracking" or "absolute" => "true",
                "maxstep" => "1000",
                "maxincrement" => "100",
                "position" => "10",
                _ => "false"
            };
            return Task.FromResult(Json($"{{\"ErrorNumber\":0,\"Value\":{value}}}"));
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}
