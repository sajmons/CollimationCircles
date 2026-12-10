using System.Net;
using System.Text.RegularExpressions;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;

namespace CollimationCircles.Tests;

public class CameraSwitchAfterStopTests
{
    [Fact]
    public async Task ConnectingAnotherCamera_AfterStop_DisconnectsTheStoppedCameraEvenIfTheServerStillReportsExposure()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var handler = new StatefulHandler([1, 2]);
            using var http = new HttpClient(handler);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()))
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var stopped = CreateCamera(1, true);
            var other = CreateCamera(2, false);
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.CameraList.Add(stopped);
                viewModel.CameraList.Add(other);
                viewModel.SelectedCamera = stopped;
                await viewModel.PlayPauseCommand.ExecuteAsync(null);
                await Task.Delay(200);
                Assert.True(viewModel.IsPlaying);
                stopped.ActivityInProgress = true;
                await viewModel.PlayPauseCommand.ExecuteAsync(null);
                await Task.Delay(200);
                Assert.False(viewModel.IsPlaying);
                Assert.False(stopped.LocalOperationInProgress);

                // Stopping closes the video window, which raises OnClosed on the view model.
                viewModel.OnClosed();
                Assert.NotNull(viewModel.FirstServer().MonitorCancellation);

                await viewModel.ConnectDeviceCommand.ExecuteAsync(other);

                Assert.DoesNotContain("DeviceGroupConflict", notifications.Errors);
                Assert.True(stopped.IsDisconnected);
                Assert.True(other.IsConnected);
                Assert.Same(other, viewModel.SelectedCamera);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private static Camera CreateCamera(int number, bool connected) => new()
    {
        ServerAddress = AlpacaServerTestExtensions.TestServerAddress,
        ServerPort = AlpacaServerTestExtensions.TestServerPort,
        APIType = APIType.Alpaca,
        DeviceNumber = number,
        ConnectionStatus = connected
    };

    private sealed class StatefulHandler(int[] numbers) : HttpMessageHandler
    {
        private readonly Dictionary<int, bool> connected = numbers.ToDictionary(number => number, _ => false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var match = Regex.Match(path, @"/(?<n>\d+)/(?<p>\w+)$");
            int number = int.Parse(match.Groups["n"].Value);
            string property = match.Groups["p"].Value;
            string body;
            lock (connected)
            {
                if (request.Method == HttpMethod.Put) body = "{\"ErrorNumber\":0}";
                else body = property == "connected"
                    ? $"{{\"ErrorNumber\":0,\"Value\":{(connected[number] ? "true" : "false")}}}"
                    : "{\"ErrorNumber\":0,\"Value\":2}";
            }
            if (request.Method == HttpMethod.Put)
            {
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (connected) connected[number] = form.Contains("Connected=true", StringComparison.OrdinalIgnoreCase);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}
