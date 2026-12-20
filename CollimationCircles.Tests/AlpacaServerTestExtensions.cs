using CollimationCircles.ViewModels;

namespace CollimationCircles.Tests;

internal static class AlpacaServerTestExtensions
{
    // Hand-made test devices are stamped with this server; FirstServer() points the first list item at it.
    public const string TestServerAddress = "localhost";
    public const int TestServerPort = 11111;

    public static DeviceServerItem FirstServer(this StreamViewModel viewModel)
    {
        if (viewModel.DeviceServers.Count == 0)
        {
            viewModel.DeviceServers.Add(new DeviceServerItem(TestServerAddress, TestServerPort));
        }
        var server = viewModel.DeviceServers[0];
        if (!server.IsConnected && !server.IsBusy)
        {
            server.Address = TestServerAddress;
            server.Port = TestServerPort;
        }
        return server;
    }
}
