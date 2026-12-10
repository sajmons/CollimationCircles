using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System.Net.Http;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class TelescopeControlServiceTests
{
    [Fact]
    public async Task DefaultComposition_ResolvesAlpacaControlAndConstructsViewModel()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            Assert.IsType<ProviderTelescopeControlService>(Ioc.Default.GetRequiredService<ITelescopeControlService>());
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications());
            WeakReferenceMessenger.Default.UnregisterAll(viewModel);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_UsesInjectedControlForSelectionInvertedMovementAndStop()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeTelescopeControl();
            service.StartResult.SetResult();
            using var http = new HttpClient(new PausedStatusHandler());
            var viewModel = CreateViewModel(service, http, new CameraCommandLifecycleTests.Notifications());
            var mount = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                Select(viewModel, mount);
                viewModel.InvertTelescopeLeftRight = true;
                viewModel.InvertTelescopeUpDown = true;
                Assert.Same(mount, service.Selected);
                Assert.True(viewModel.StartTelescopeMotionCommand.CanExecute(TelescopeDirection.UpRight));

                await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.UpRight);
                Assert.Equal(TelescopeDirection.DownLeft, service.Direction);
                Assert.Equal(TelescopeSpeedScale.ToDegreesPerSecond(64d), service.Speed);
                Assert.True(viewModel.IsTelescopeMoving);
                await viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
                Assert.Equal(1, service.Stops);
                Assert.False(viewModel.IsTelescopeMoving);
                Assert.False(mount.OperationError);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_StopDuringStartCancelsAndWaitsForInjectedControl()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeTelescopeControl();
            using var http = new HttpClient(new PausedStatusHandler());
            var viewModel = CreateViewModel(service, http, new CameraCommandLifecycleTests.Notifications());
            var mount = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                Select(viewModel, mount);
                var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
                var stop = viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
                Assert.True(service.StartToken.IsCancellationRequested);
                Assert.False(stop.IsCompleted);
                Assert.Equal(0, service.Stops);
                service.StartResult.SetResult();
                await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, service.Stops);
                Assert.False(viewModel.IsTelescopeMoving);
                Assert.False(mount.OperationError);
            }
            finally
            {
                service.StartResult.TrySetResult();
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true, false, 0, false)]
    [InlineData(false, false, 1, false)]
    [InlineData(false, true, 1, true)]
    public async Task ViewModel_DistinguishesNotStartedFromUncertainMovement(bool notStarted, bool stopFails, int stops, bool moving)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeTelescopeControl { StopFails = stopFails };
            service.StartResult.SetException(notStarted ? new MotionNotStartedException("No movement sent") : new InvalidOperationException("Unknown movement"));
            using var http = new HttpClient(new PausedStatusHandler());
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = CreateViewModel(service, http, notifications);
            var mount = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                Select(viewModel, mount);
                await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
                Assert.Equal(stops, service.Stops);
                Assert.Equal(moving, viewModel.IsTelescopeMoving);
                Assert.True(mount.OperationError);
                if (stopFails) Assert.Contains("TelescopeStopUnconfirmed", notifications.Errors);
                else Assert.Empty(notifications.Errors);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private static StreamViewModel CreateViewModel(ITelescopeControlService service, HttpClient http, CameraCommandLifecycleTests.Notifications notifications) =>
        new(notifications, service, new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()));

    private static void Select(StreamViewModel viewModel, TelescopeMount mount)
    {
        viewModel.FirstServer().IsConnected = true;
        viewModel.TelescopeMounts.Add(mount);
        viewModel.SelectedTelescopeMount = mount;
        Assert.False(viewModel.IsTelescopeBusy);
        Assert.False(mount.OperationError);
    }

    private sealed class FakeTelescopeControl : ITelescopeControlService
    {
        public TelescopeMount? Selected { get; private set; }
        public TelescopeDirection? Direction { get; private set; }
        public double? Speed { get; private set; }
        public CancellationToken StartToken { get; private set; }
        public int Stops { get; private set; }
        public bool StopFails { get; init; }
        public TaskCompletionSource StartResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) => throw new InvalidOperationException("Unexpected discovery");
        public void SelectMount(TelescopeMount mount) => Selected = mount;
        public void ClearSelectedMount() => Selected = null;
        public Task ReleaseServerAsync(string address, int port)
        {
            if (Selected is { } selected && selected.IsOnServer(address, port)) Selected = null;
            return Task.CompletedTask;
        }
        public Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token)
        {
            Direction = direction;
            Speed = speed;
            StartToken = token;
            return StartResult.Task;
        }
        public Task StopMotion()
        {
            Stops++;
            if (StopFails) throw new InvalidOperationException("Stop failed");
            return Task.CompletedTask;
        }
        public Task<bool> GetTrackingAsync() => Task.FromResult(false);
        public Task SetTrackingAsync(bool tracking) => throw new InvalidOperationException("Unexpected tracking change");
        public Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync() => Task.FromResult<(double?, double?)>((null, null));
        public Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync() => Task.FromResult<(double?, double?)>((null, null));
        public Task<bool> GetParkedAsync() => Task.FromResult(false);
        public Task ParkAsync() => throw new InvalidOperationException("Unexpected park");
        public Task UnparkAsync() => throw new InvalidOperationException("Unexpected unpark");
    }

    private sealed class PausedStatusHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Status monitoring should have been cancelled");
        }
    }
}