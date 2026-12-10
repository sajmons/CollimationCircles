using CollimationCircles.Models;
using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class DeviceStatusViewModelTests
{
    [Fact]
    public async Task CancelledMonitor_ReleasesGroupGateButRetainsDeviceLockUntilLateReadFinishes()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new UncooperativeStatus();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var oldCamera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 1, ConnectionStatus = false };
            var newCamera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 2 };
            var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            newCamera.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(DiscoveredDevice.ConnectionStatus)) updated.TrySetResult(); };
            try
            {
                viewModel.CameraList.Add(oldCamera);
                viewModel.FirstServer().IsConnected = true;
                await status.OldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                viewModel.FirstServer().IsConnected = false;
                viewModel.CameraList.Clear();
                viewModel.CameraList.Add(newCamera);
                viewModel.FirstServer().IsConnected = true;
                await updated.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(newCamera.ConnectionStatus);

                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var command = (Task)method.Invoke(viewModel, [oldCamera, true])!;
                Assert.False(command.IsCompleted);
                Assert.Equal(0, status.Commands);
                viewModel.FirstServer().IsConnected = false;
                await command.WaitAsync(TimeSpan.FromSeconds(5));
                status.ReleaseOld.TrySetResult();
                await status.OldReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var locks = (ConditionalWeakTable<DiscoveredDevice, SemaphoreSlim>)typeof(StreamViewModel)
                    .GetField("deviceStatusLocks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewModel)!;
                var oldLock = locks.GetValue(oldCamera, _ => new SemaphoreSlim(1, 1));
                await oldLock.WaitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                oldLock.Release();
                Assert.False(oldCamera.ConnectionStatus);
                Assert.Equal(0, status.Commands);
            }
            finally
            {
                status.ReleaseOld.TrySetResult();
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class UncooperativeStatus : IDeviceStatusService
    {
        public TaskCompletionSource OldStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OldReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Commands { get; private set; }
        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
            Commands++;
            return Task.CompletedTask;
        }
        public async Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            if (number == 1)
            {
                OldStarted.TrySetResult();
                await ReleaseOld.Task;
                OldReturned.TrySetResult();
                return true;
            }
            return false;
        }
        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => Task.FromResult(false);
    }

    [Fact]
    public async Task ConnectionChange_UsesRegisteredProviderFeatureAndConfirmsState()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            Assert.IsType<ProviderRoutedDeviceStatusService>(Ioc.Default.GetRequiredService<IDeviceStatusService>());
            Assert.Contains(AlpacaDeviceProvider.Id, Ioc.Default.GetRequiredService<IDeviceProviderRegistry>().ProviderIds);
            var handler = new ConnectionHandler(true);
            using var http = new HttpClient(handler);
            var provider = new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.Zero);
            var status = new ProviderRoutedDeviceStatusService(new DeviceProviderRegistry([provider]),
                new DeviceFeatureRegistry<IDeviceStatusFeature>([new AlpacaDeviceStatusFeatureAdapter()]));
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [camera, true])!).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(new[] { "PUT /api/v1/camera/7/connected", "GET /api/v1/camera/7/connected" }, handler.Requests);
                Assert.True(camera.ConnectionStatus);
                Assert.False(camera.OperationError);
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
    public async Task ConnectionChange_CancelledBeforeLockPreservesKnownStateWithoutSendingCommand()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new CancelledStatus(false, false);
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false };
            var field = typeof(StreamViewModel).GetField("deviceStatusLocks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var locks = (ConditionalWeakTable<DiscoveredDevice, SemaphoreSlim>)field.GetValue(viewModel)!;
            var deviceLock = locks.GetValue(camera, _ => new SemaphoreSlim(1, 1));
            await deviceLock.WaitAsync();
            try
            {
                viewModel.FirstServer().IsConnected = true;
                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var operation = (Task)method.Invoke(viewModel, [camera, true])!;
                Assert.False(operation.IsCompleted);
                viewModel.FirstServer().IsConnected = false;
                await operation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(camera.ConnectionStatus);
                Assert.False(camera.OperationError);
                Assert.False(camera.ConnectionChangeInProgress);
                Assert.False(status.Started.Task.IsCompleted);
            }
            finally
            {
                deviceLock.Release();
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task ConnectionChange_CancelledAfterDispatchLeavesUnknownEvenIfServiceReturnsLate(bool pauseRead, bool ignoreCancellation, bool connect)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new CancelledStatus(pauseRead, ignoreCancellation);
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = !connect };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var operation = (Task)method.Invoke(viewModel, [camera, connect])!;
                await status.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                viewModel.FirstServer().IsConnected = false;
                status.Release.TrySetResult();
                await operation.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(camera.ConnectionStatus);
                Assert.True(camera.OperationError);
                Assert.False(camera.ConnectionChangeInProgress);
                Assert.Equal(pauseRead ? 1 : 0, status.Reads);
                var target = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 8, ConnectionStatus = false };
                var result = await new DeviceGroupConnectionCoordinator().EnsureExclusiveConnectAsync(target, [camera, target],
                    _ => throw new InvalidOperationException("Unknown peer must not be disconnected blindly"));
                Assert.Equal(ExclusiveConnectOutcome.Conflict, result.Outcome);
            }
            finally
            {
                status.Release.TrySetResult();
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectionChange_AlpacaAdapterRequiresReadback(bool reportedConnected)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var handler = new ConnectionHandler(reportedConnected);
            using var http = new HttpClient(handler);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()))
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [camera, true])!).WaitAsync(TimeSpan.FromSeconds(5));
                var expected = new List<string> { "PUT /api/v1/camera/7/connected", "GET /api/v1/camera/7/connected" };
                if (!reportedConnected) expected.AddRange(Enumerable.Repeat("GET /api/v1/camera/7/connected", 4));
                Assert.Equal(expected, handler.Requests);
                Assert.Equal(reportedConnected, camera.ConnectionStatus);
                Assert.Equal(!reportedConnected, camera.OperationError);
                if (reportedConnected) Assert.Empty(notifications.Errors);
                else Assert.Contains("AlpacaDeviceConnectionFailure", notifications.Errors);
            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("delayed")]
    [InlineData("mismatch")]
    [InlineData("command-error")]
    [InlineData("read-error")]
    public async Task ConnectionChange_UsesAdapterAndRequiresFreshConfirmedState(string outcome)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new FakeStatus(outcome);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var cameraService = new CameraService(new FrameLifecycleTests.FakeControl());
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(), status, cameraService)
            {
                DeviceConnectionConfirmationDelay = TimeSpan.Zero
            };
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [camera, true])!).WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(DeviceStatusKind.Camera, status.Kind);
                Assert.Equal(7, status.Number);
                Assert.True(status.RequestedConnection);
                Assert.Equal(outcome switch { "command-error" => 0, "mismatch" => 5, "delayed" => 3, _ => 1 }, status.Reads);
                Assert.False(camera.ConnectionChangeInProgress);
                if (outcome is "success" or "delayed")
                {
                    Assert.True(camera.ConnectionStatus);
                    Assert.False(camera.OperationError);
                    Assert.Empty(notifications.Errors);
                }
                else
                {
                    if (outcome == "mismatch") Assert.False(camera.ConnectionStatus);
                    else Assert.Null(camera.ConnectionStatus);
                    Assert.True(camera.OperationError);
                    Assert.Contains("AlpacaDeviceConnectionFailure", notifications.Errors);
                }

            }
            finally
            {
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("busy")]
    [InlineData("activity-error")]
    [InlineData("read-error")]
    public async Task Monitoring_PreservesKnownConnectionWhenActivityCannotBeRead(string outcome)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new FakeStatus(outcome);
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(),
                new UnselectedTelescopeControl(), status, new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false, IsPlaying = true };
            using var concurrency = new SemaphoreSlim(1);
            try
            {
                var method = typeof(StreamViewModel).GetMethod("RefreshDeviceStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [camera, DeviceStatusKind.Camera, "localhost", 11111, concurrency, CancellationToken.None])!)
                    .WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(1, status.Reads);
                Assert.Equal(outcome == "read-error" ? 0 : 1, status.ActivityReads);
                if (outcome == "read-error") Assert.Null(camera.ConnectionStatus);
                else Assert.True(camera.ConnectionStatus);
                Assert.Equal(outcome is "activity-error" or "read-error", camera.StatusError);
                Assert.Equal(outcome == "busy", camera.ActivityInProgress);
                Assert.Equal(1, concurrency.CurrentCount);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Monitoring_IgnoresServerExposureStateWhenCameraIsNotCapturing()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new FakeStatus("busy");
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(),
                new UnselectedTelescopeControl(), status, new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, APIType = APIType.Alpaca, DeviceNumber = 7, ConnectionStatus = false, IsPlaying = false };
            using var concurrency = new SemaphoreSlim(1);
            try
            {
                var method = typeof(StreamViewModel).GetMethod("RefreshDeviceStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [camera, DeviceStatusKind.Camera, "localhost", 11111, concurrency, CancellationToken.None])!)
                    .WaitAsync(TimeSpan.FromSeconds(5));

                Assert.True(camera.ConnectionStatus);
                Assert.False(camera.ActivityInProgress);
                Assert.True(camera.IsDeviceOk);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class CancelledStatus(bool pauseRead, bool ignoreCancellation) : IDeviceStatusService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }

        public async Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
            if (!pauseRead) await WaitAsync(token);
        }

        public async Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            Reads++;
            if (pauseRead) await WaitAsync(token);
            return true;
        }

        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) =>
            throw new InvalidOperationException("Unexpected activity read");

        private async Task WaitAsync(CancellationToken token)
        {
            Started.TrySetResult();
            if (ignoreCancellation) await Release.Task;
            else await Release.Task.WaitAsync(token);
        }
    }

    private sealed class FakeStatus(string outcome) : IDeviceStatusService
    {
        public DeviceStatusKind Kind { get; private set; }
        public int Number { get; private set; }
        public bool RequestedConnection { get; private set; }
        public int Reads { get; private set; }
        public int ActivityReads { get; private set; }

        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
            Kind = kind;
            Number = number;
            RequestedConnection = connected;
            if (outcome == "command-error") throw new DeviceStatusException("Command failed");
            return Task.CompletedTask;
        }

        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            Reads++;
            if (outcome == "read-error") throw new DeviceStatusException("Read failed");
            return Task.FromResult(outcome == "delayed" ? Reads > 2 : outcome != "mismatch");
        }

        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            ActivityReads++;
            if (outcome == "activity-error") throw new DeviceStatusException("Activity read failed");
            return Task.FromResult(outcome == "busy");
        }
    }

    private sealed class ConnectionHandler(bool connected) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            string value = connected ? "true" : "false";
            string body = request.Method == HttpMethod.Put ? "{\"ErrorNumber\":0}" : $"{{\"ErrorNumber\":0,\"Value\":{value}}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}