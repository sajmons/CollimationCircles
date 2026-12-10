using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using CollimationCircles.Controls;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.DependencyInjection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class CameraCommandLifecycleTests
{
    [Fact]
    public async Task CameraButton_StartsThenStopsAndKeepsPlayingIconAfterStopFailure()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var resources = Application.Current!.Resources;
            resources.Add("IconData.Stop", Geometry.Parse("M 0,0 L 10,10"));
            resources.Add("IconData.Play", Geometry.Parse("M 0,0 L 10,10"));
            var control = Ioc.Default.GetRequiredService<FrameLifecycleTests.FakeControl>();
            var service = Ioc.Default.GetRequiredService<CameraService>();
            var notifications = Ioc.Default.GetRequiredService<Notifications>();
            var viewModel = Ioc.Default.GetRequiredService<StreamViewModel>();
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.ScreenCapture, ConnectionStatus = true };
            var window = new Window { Width = 400, Height = 400 };
            try
            {
                viewModel.SelectedCamera = camera;
                window.Content = new AlpacaCameraUserControl();
                window.Show();
                var button = window.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, viewModel.PlayPauseCommand));
                var icons = ((Panel)button.Content!).Children.OfType<PathIcon>().ToArray();
                Assert.Equal(2, icons.Length);
                Assert.False(icons[0].IsVisible);
                Assert.True(icons[1].IsVisible);
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                void Click()
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }

                Click();
                await viewModel.PlayPauseCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(camera, Assert.Single(control.StartedCameras));
                Assert.Empty(control.StoppedCameras);
                Assert.True(viewModel.IsPlaying);
                Assert.True(icons[0].IsVisible);
                Assert.False(icons[1].IsVisible);
                Assert.DoesNotContain("VideoSourceStopped", notifications.Infos);

                control.FailStop = true;
                Click();
                await viewModel.PlayPauseCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(viewModel.IsPlaying);
                Assert.True(icons[0].IsVisible);
                Assert.False(icons[1].IsVisible);
                Assert.Contains("CaptureStopUnconfirmed", notifications.Errors);
                Assert.DoesNotContain("VideoSourceStopped", notifications.Infos);

                control.FailStop = false;
                Click();
                await viewModel.PlayPauseCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(2, control.StoppedCameras.Count);
                Assert.False(viewModel.IsPlaying);
                Assert.False(icons[0].IsVisible);
                Assert.True(icons[1].IsVisible);
                Assert.Contains("VideoSourceStopped", notifications.Infos);
            }
            finally
            {
                control.FailStop = false;
                if (viewModel.IsPlaying) await service.Stop(camera);
                window.Close();
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
                WeakReferenceMessenger.Default.UnregisterAll(Ioc.Default.GetRequiredService<CameraControlsViewModel>());
                resources.Remove("IconData.Stop");
                resources.Remove("IconData.Play");
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PlayingAndStopped_NotifyCommandWhenBusyFlagChangesWithoutPlayingChange()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(new Notifications(), new UnselectedTelescopeControl(), new AlpacaDeviceStatusService(http), service);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.ScreenCapture, ConnectionStatus = true };
            try
            {
                viewModel.SelectedCamera = camera;
                viewModel.IsPlaying = true;
                camera.LocalOperationInProgress = true;
                Assert.False(viewModel.PlayPauseCommand.CanExecute(null));
                int notifications = 0;
                viewModel.PlayPauseCommand.CanExecuteChanged += (_, _) => notifications++;
                WeakReferenceMessenger.Default.Send(new CameraStateMessage(CameraState.Playing));
                Assert.True(viewModel.PlayPauseCommand.CanExecute(null));
                Assert.True(notifications > 0);

                viewModel.IsPlaying = false;
                camera.LocalOperationInProgress = true;
                Assert.False(viewModel.PlayPauseCommand.CanExecute(null));
                notifications = 0;
                WeakReferenceMessenger.Default.Send(new CameraStateMessage(CameraState.Stopped));
                Assert.True(viewModel.PlayPauseCommand.CanExecute(null));
                Assert.True(notifications > 0);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PlayPause_StopFailureDoesNotEscapeCommandOrClaimStopped()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.ScreenCapture, ConnectionStatus = true };
            await service.Play(camera);
            var notifications = new Notifications();
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(), new AlpacaDeviceStatusService(http), service);
            try
            {
                viewModel.SelectedCamera = camera;
                viewModel.IsPlaying = true;
                control.FailStop = true;
                await viewModel.PlayPauseCommand.ExecuteAsync(null);
                Assert.Equal("CaptureStopUnconfirmed", Assert.Single(notifications.Errors));
                Assert.True(viewModel.IsPlaying);
                Assert.True(camera.IsPlaying);
                Assert.True(camera.OperationError);
                Assert.False(camera.LocalOperationInProgress);
                Assert.True(viewModel.PlayPauseCommand.CanExecute(null));
                Assert.True(camera.ConnectionStatus);
                Assert.False(camera.CanChangeConnection);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
                control.FailStop = false;
                await service.Stop(camera);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SwitchDisconnect_StopFailureRetainsSelectedConnectedSource()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.ScreenCapture, ConnectionStatus = true };
            await service.Play(camera);
            var notifications = new Notifications();
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(), new AlpacaDeviceStatusService(http), service);
            try
            {
                viewModel.SelectedCamera = camera;
                viewModel.IsPlaying = true;
                control.FailStop = true;
                var method = typeof(StreamViewModel).GetMethod("DisconnectForSwitchAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var disconnected = (Task<bool>)method.Invoke(viewModel, [camera])!;
                Assert.False(await disconnected);
                Assert.Same(camera, viewModel.SelectedCamera);
                Assert.True(camera.ConnectionStatus);
                Assert.True(camera.IsPlaying);
                Assert.True(camera.OperationError);
                Assert.False(camera.ConnectionChangeInProgress);
                Assert.NotEmpty(notifications.Errors);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
                control.FailStop = false;
                await service.Stop(camera);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerDisconnect_StopFailurePreservesConnectionAndMonitoring()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.Alpaca, ConnectionStatus = true };
            await service.Play(camera);
            var notifications = new Notifications();
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(), new AlpacaDeviceStatusService(http), service);
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.CameraList.Add(camera);
                viewModel.SelectedCamera = camera;
                viewModel.IsPlaying = true;
                var server = viewModel.FirstServer();
                var monitoring = Assert.IsType<CancellationTokenSource>(server.MonitorCancellation);
                control.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
                control.FailStop = true;
                var method = typeof(StreamViewModel).GetMethod("ToggleServerConnection", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var disconnect = (Task)method.Invoke(viewModel, [server])!;
                Assert.False(disconnect.IsCompleted);
                Assert.True(viewModel.IsServerConnected);
                Assert.Same(monitoring, server.MonitorCancellation);
                Assert.False(monitoring.IsCancellationRequested);
                control.StopBlock.SetResult();
                await disconnect;
                Assert.True(viewModel.IsServerConnected);
                Assert.False(server.IsBusy);
                Assert.Same(monitoring, server.MonitorCancellation);
                Assert.False(monitoring.IsCancellationRequested);
                Assert.Same(camera, viewModel.SelectedCamera);
                Assert.Contains(camera, viewModel.CameraList);
                Assert.True(camera.ConnectionStatus);
                Assert.True(camera.IsPlaying);
                Assert.Contains("CaptureStopUnconfirmed", notifications.Errors);
            }
            finally
            {
                control.StopBlock?.TrySetResult();
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
                control.FailStop = false;
                await service.Stop(camera);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerDisconnect_UnconfirmedServerStopKeepsSessionAndAllowsRetry()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var notifications = new Notifications();
            var server = new FailingServerControl();
            var status = new BlockingStatusService();
            var cameraService = new CameraService(new FrameLifecycleTests.FakeControl());
            var vm = new StreamViewModel(notifications, new UnselectedTelescopeControl(), status, cameraService,
                Ioc.Default.GetRequiredService<IFocuserControlService>(), server);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.Alpaca, ConnectionStatus = true };
            vm.ServerDisconnectDevicesTimeout = TimeSpan.FromMilliseconds(200);
            try
            {
                vm.CameraList.Add(camera);
                vm.SelectedCamera = camera;
                vm.FirstServer().IsConnected = true;
                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());
                Assert.True(vm.IsServerConnected);
                Assert.Same(camera, vm.SelectedCamera);
                Assert.Contains(camera, vm.CameraList);
                Assert.Null(camera.ConnectionStatus);
                Assert.True(camera.OperationError);
                Assert.Contains("AlpacaServerDisconnectionFailure", notifications.Errors);
                Assert.Equal(1, server.Disconnects);

                server.FailDisconnect = false;
                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());
                Assert.False(vm.IsServerConnected);
                Assert.Null(vm.SelectedCamera);
                Assert.DoesNotContain(camera, vm.CameraList);
                Assert.Equal(2, server.Disconnects);
            }
            finally
            {
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
                WeakReferenceMessenger.Default.UnregisterAll(cameraService);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerButton_StaysEnabledWhilePlayingAndDisconnectsDevicesBeforeTheServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var server = new FailingServerControl { FailDisconnect = false };
            var status = new RecordingStatusService();
            var cameraService = new CameraService(new FrameLifecycleTests.FakeControl());
            var vm = new StreamViewModel(new Notifications(), new UnselectedTelescopeControl(), status, cameraService,
                Ioc.Default.GetRequiredService<IFocuserControlService>(), server);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "test", APIType = APIType.Alpaca, ConnectionStatus = true };
            try
            {
                vm.CameraList.Add(camera);
                vm.Focusers.Add(focuser);
                vm.FirstServer().IsConnected = true;
                vm.IsPlaying = true;
                Assert.True(vm.ToggleServerConnectionCommand.CanExecute(vm.FirstServer()));

                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());

                Assert.False(vm.IsServerConnected);
                Assert.Equal(1, server.Disconnects);
                Assert.Contains((DeviceStatusKind.Focuser, 1), status.Disconnected);
                Assert.Contains((DeviceStatusKind.Camera, camera.DeviceNumber), status.Disconnected);
            }
            finally
            {
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
                WeakReferenceMessenger.Default.UnregisterAll(cameraService);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class RecordingStatusService : IDeviceStatusService
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(DeviceStatusKind, int), bool> connected = new();
        public System.Collections.Concurrent.ConcurrentBag<(DeviceStatusKind, int)> Disconnected { get; } = [];
        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool value, CancellationToken token)
        {
            connected[(kind, number)] = value;
            if (!value) Disconnected.Add((kind, number));
            return Task.CompletedTask;
        }
        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) =>
            Task.FromResult(connected.GetValueOrDefault((kind, number), true));
        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => Task.FromResult(false);
    }

    private sealed class FailingServerControl : ICameraControlService
    {
        public bool FailDisconnect { get; set; } = true;
        public int Disconnects { get; private set; }
        public bool IsServerConnected => true;
        public Task<List<Camera>> ConnectServer(string address, int port) => throw new InvalidOperationException();
        public bool IsServerConnectedTo(string address, int port) => true;
        public Task DisconnectServer(string address, int port)
        {
            Disconnects++;
            if (FailDisconnect) throw new InvalidOperationException("Disconnect failed");
            return Task.CompletedTask;
        }
        public Task StartCamera(Camera camera, long generation) => throw new InvalidOperationException();
        public Task StopCamera(Camera camera) => throw new InvalidOperationException();
        public void Set(ControlType propertyname, double value, Camera camera) => throw new InvalidOperationException();
        public void SetAuto(ControlType propertyname, bool isAuto, Camera camera) => throw new InvalidOperationException();
    }

    private sealed class BlockingStatusService : IDeviceStatusService
    {
        private readonly TaskCompletionSource<bool> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token) => throw new InvalidOperationException();
        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => never.Task.WaitAsync(token);
        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => never.Task.WaitAsync(token);
    }

    internal sealed class Notifications : INotificationService
    {
        public List<string> Errors { get; } = [];
        public List<string> Infos { get; } = [];
        public void Initialize(WindowNotificationManager manager) { }
        public void ShowInfo(string title, string message) => Infos.Add(message);
        public void ShowSuccess(string title, string message) { }
        public void ShowWarning(string title, string message) { }
        public void ShowError(string title, string message) => Errors.Add(message);
    }
}
