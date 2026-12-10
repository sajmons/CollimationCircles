using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class DeviceEndpointChangeTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Reconcile_DoesNotSwitchAwayFromActiveCameraWithUnknownConnection(bool playing, bool opening)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new PausedStatus("unused", false);
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var selected = Camera(1);
            var peer = Camera(2);
            selected.ConnectionStatus = null;
            selected.LocalOperationInProgress = opening;
            peer.ConnectionStatus = true;
            try
            {
                viewModel.CameraList.Add(selected);
                viewModel.CameraList.Add(peer);
                viewModel.SelectedCamera = selected;
                selected.IsPlaying = playing;
                var method = typeof(StreamViewModel).GetMethod("ReconcileConnectedDevicesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                await ((Task)method.Invoke(viewModel, [])!).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(selected, viewModel.SelectedCamera);
                Assert.True(peer.ConnectionStatus);
                Assert.Empty(status.Numbers);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("command", false, false)]
    [InlineData("confirmation", false, false)]
    [InlineData("confirmation", true, false)]
    [InlineData("connection", false, false)]
    [InlineData("connection", true, false)]
    [InlineData("activity", false, false)]
    [InlineData("activity", true, false)]
    [InlineData("command", false, true)]
    [InlineData("confirmation", false, true)]
    [InlineData("connection", false, true)]
    [InlineData("activity", false, true)]
    public async Task RenumberDuringStatusRequest_NeverAppliesOldResultToNewEndpoint(string stage, bool fail, bool returnOriginal)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new PausedStatus(stage, fail);
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = Camera(1);
            using var concurrency = new SemaphoreSlim(1);
            try
            {
                Task operation;
                if (stage is "command" or "confirmation")
                {
                    camera.ConnectionStatus = false;
                    viewModel.FirstServer().IsConnected = true;
                    var method = typeof(StreamViewModel).GetMethod("SetDeviceConnectionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    operation = (Task)method.Invoke(viewModel, [camera, true])!;
                }
                else
                {
                    camera.ConnectionStatus = false;
                    var method = typeof(StreamViewModel).GetMethod("RefreshDeviceStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    operation = (Task)method.Invoke(viewModel, [camera, DeviceStatusKind.Camera, "localhost", 11111, concurrency, CancellationToken.None])!;
                }

                await status.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                AlpacaCameraIdentity.UpdateEndpoint(camera, 8);
                if (returnOriginal) AlpacaCameraIdentity.UpdateEndpoint(camera, 1);
                status.Release.TrySetResult();
                await operation.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Null(camera.ConnectionStatus);
                Assert.False(camera.StatusError);
                Assert.False(camera.ActivityInProgress);
                Assert.False(camera.ConnectionChangeInProgress);
                Assert.All(status.Numbers, number => Assert.Equal(1, number));
                if (stage is "command" or "confirmation")
                {
                    Assert.True(camera.OperationError);
                    Assert.Contains("AlpacaDeviceConnectionFailure", notifications.Errors);
                }
                else Assert.False(camera.OperationError);
                Assert.Equal(1, concurrency.CurrentCount);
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

    [Fact]
    public async Task Poll_IsolatedContradictingConnectionReadsDoNotFlipKnownState()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var status = new SequenceStatus(true, false, true, false, false, false);
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(), status,
                new CameraService(new FrameLifecycleTests.FakeControl()));
            var camera = Camera(1);
            camera.ConnectionStatus = null;
            using var concurrency = new SemaphoreSlim(1);
            try
            {
                var method = typeof(StreamViewModel).GetMethod("RefreshDeviceStatusAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var observed = new List<bool?>();
                for (int i = 0; i < 6; i++)
                {
                    await ((Task)method.Invoke(viewModel, [camera, DeviceStatusKind.Camera, "localhost", 11111, concurrency, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
                    observed.Add(camera.ConnectionStatus);
                }

                Assert.Equal(new bool?[] { true, true, true, true, true, false }, observed);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private static Camera Camera(int number) => new()
    {
        APIType = APIType.Alpaca,
        DeviceNumber = number,
        AlpacaUniqueId = "same-camera",
        ServerAddress = "localhost",
        ServerPort = 11111
    };

    private sealed class SequenceStatus(params bool[] reads) : IDeviceStatusService
    {
        private int index;

        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token) => throw new InvalidOperationException();

        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) =>
            Task.FromResult(reads[index++]);

        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => Task.FromResult(false);
    }

    private sealed class PausedStatus(string stage, bool fail) : IDeviceStatusService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<int> Numbers { get; } = [];

        public async Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
            Numbers.Add(number);
            if (stage == "command") await Pause();
        }

        public async Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            Numbers.Add(number);
            if (stage is "connection" or "confirmation") await Pause();
            return true;
        }

        public async Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            Numbers.Add(number);
            if (stage == "activity") await Pause();
            return true;
        }

        private async Task Pause()
        {
            Started.TrySetResult();
            await Release.Task;
            if (fail) throw new DeviceStatusException("Old endpoint failed");
        }
    }
}