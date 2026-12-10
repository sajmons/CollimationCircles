using CollimationCircles.ViewModels;

namespace CollimationCircles.Tests;

internal static class AlpacaServerTestExtensions
{
    // Hand-made test devices are stamped with this server; FirstServer() points the first list item at it.
    public const string TestServerAddress = "localhost";
    public const int TestServerPort = 11111;

    public static AlpacaServerItem FirstServer(this StreamViewModel viewModel)
    {
        if (viewModel.AlpacaServers.Count == 0)
        {
            viewModel.AlpacaServers.Add(new AlpacaServerItem(TestServerAddress, TestServerPort));
        }
        var server = viewModel.AlpacaServers[0];
        if (!server.IsConnected && !server.IsBusy)
        {
            server.Address = TestServerAddress;
            server.Port = TestServerPort;
        }
        return server;
    }
}
