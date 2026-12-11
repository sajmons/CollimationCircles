using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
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
            var viewModel = TestViewModel.Create(new CameraCommandLifecycleTests.Notifications(), status: status);
            var oldCamera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = false };
            var newCamera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 2 };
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
            var viewModel = TestViewModel.Create(new CameraCommandLifecycleTests.Notifications(), status: status);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 7, ConnectionStatus = !connect };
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
                var target = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 8, ConnectionStatus = false };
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
            var viewModel = TestViewModel.Create(new CameraCommandLifecycleTests.Notifications(), status: status);
            var camera = new Camera { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 7, ConnectionStatus = false, IsPlaying = true };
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
        public int Reads { get; private set; }
        public int ActivityReads { get; private set; }

        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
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
}