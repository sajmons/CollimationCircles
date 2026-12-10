using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class FocuserControlServiceTests
{
    [Theory]
    [InlineData(false, 10)]
    [InlineData(true, -10)]
    public async Task ViewModel_UsesInjectedControlForSelectionMovementAndHalt(bool invert, int expectedSteps)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl();
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 4, ConnectionStatus = true };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.Focusers.Add(focuser);
                viewModel.SelectedFocuser = focuser;
                viewModel.InvertFocuserDirection = invert;
                Assert.Same(focuser, service.Selected);
                Assert.Equal(100, viewModel.FocuserPosition);
                Assert.True(viewModel.CanMoveFocuser);

                var move = viewModel.MoveFocuserOutCommand.ExecuteAsync(null);
                Assert.Equal(expectedSteps, service.Steps);
                Assert.True(viewModel.IsFocuserMoving);
                Assert.True(viewModel.CanHaltFocuser);
                Assert.False(viewModel.CanMoveFocuser);
                await viewModel.HaltFocuserCommand.ExecuteAsync(null);
                Assert.Equal(1, service.Halts);
                Assert.True(viewModel.IsFocuserMoving);
                Assert.False(viewModel.CanMoveFocuser);

                service.MoveResult.SetResult(110);
                await move;
                Assert.Equal(100, viewModel.FocuserPosition);
                Assert.False(viewModel.IsFocuserMoving);
                Assert.False(focuser.OperationError);
            }
            finally
            {
                service.MoveResult.TrySetResult(null);
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task UnconfirmedMove_BlocksDisconnectAndKeepsHaltAvailableUntilConfirmed()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl { FailHalt = true };
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var vm = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                vm.FirstServer().IsConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                var move = vm.MoveFocuserOutCommand.ExecuteAsync(null);
                service.MoveResult.SetException(new FocuserMotionUnconfirmedException("Move outcome unknown"));
                await move;
                Assert.True(vm.IsFocuserMoving);
                Assert.True(focuser.LocalOperationInProgress);
                Assert.True(focuser.OperationError);
                Assert.Single(notifications.Errors);
                Assert.False(vm.CanMoveFocuser);
                focuser.ConnectionStatus = null;
                Assert.True(vm.CanHaltFocuser);
                var other = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 9, ConnectionStatus = true };
                vm.Focusers.Add(other);
                var reconcile = typeof(StreamViewModel).GetMethod("ReconcileConnectedDevicesAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                await (Task)reconcile.Invoke(vm, null)!;
                Assert.Same(focuser, vm.SelectedFocuser);

                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());
                Assert.True(vm.IsServerConnected);
                Assert.True(vm.IsFocuserMoving);
                Assert.Same(focuser, vm.SelectedFocuser);
                Assert.Equal(1, service.Halts);
                Assert.Equal(2, notifications.Errors.Count);

                service.FailHalt = false;
                await vm.HaltFocuserCommand.ExecuteAsync(null);
                Assert.Equal(2, service.Halts);
                Assert.False(vm.IsFocuserMoving);
                Assert.False(focuser.LocalOperationInProgress);
            }
            finally
            {
                service.MoveResult.TrySetResult(null);
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Selection_LateOldResultDoesNotOverwriteNewDevice()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new DelayedSelectionControl();
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var first = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            var second = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 2, ConnectionStatus = true };
            try
            {
                vm.FirstServer().IsConnected = true;
                vm.Focusers.Add(first);
                vm.Focusers.Add(second);
                vm.SelectedFocuser = first;
                vm.SelectedFocuser = second;
                Assert.True(vm.IsFocuserBusy);
                Assert.True(second.LocalOperationInProgress);
                var secondObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var firstObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.FocuserPosition) && vm.FocuserPosition == 200)
                        secondObserved.TrySetResult();
                };
                first.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(first.LocalOperationInProgress) && !first.LocalOperationInProgress)
                        firstObserved.TrySetResult();
                };
                service.Second.SetResult(200);
                await secondObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(200, vm.FocuserPosition);
                Assert.False(vm.IsFocuserBusy);
                service.First.SetResult(100);
                await firstObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(200, vm.FocuserPosition);
                Assert.Same(second, vm.SelectedFocuser);
                Assert.False(first.LocalOperationInProgress);
            }
            finally
            {
                service.First.TrySetResult(null);
                service.Second.TrySetResult(null);
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerDisconnect_WaitsForInFlightMoveAfterHaltIsConfirmed()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl();
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.FirstServer().IsConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                var move = vm.MoveFocuserOutCommand.ExecuteAsync(null);
                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());
                Assert.Equal(1, service.Halts);
                Assert.True(vm.IsServerConnected);
                Assert.True(vm.IsFocuserMoving);
                Assert.True(focuser.LocalOperationInProgress);
                service.MoveResult.SetResult(110);
                await move;
                Assert.False(vm.IsFocuserMoving);
                Assert.Equal(100, vm.FocuserPosition);
            }
            finally
            {
                service.MoveResult.TrySetResult(null);
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Reset_WhenFocuserCannotBeReleasedPreservesSelectionAndMotionState()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl { FailClear = true };
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                vm.IsFocuserMoving = true;
                var reset = typeof(StreamViewModel).GetMethod("ReleaseFocuserServerAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var released = await (Task<bool>)reset.Invoke(vm, [AlpacaServerTestExtensions.TestServerAddress, AlpacaServerTestExtensions.TestServerPort])!;
                Assert.False(released);
                Assert.Same(focuser, vm.SelectedFocuser);
                Assert.Contains(focuser, vm.Focusers);
                Assert.True(vm.IsFocuserMoving);
                Assert.True(focuser.LocalOperationInProgress);
            }
            finally
            {
                vm.IsFocuserMoving = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task HaltInProgress_DoesNotReportUnconfirmedMoveBeforeStopFinishes()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var haltBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new FakeFocuserControl { HaltBlock = haltBlock };
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var vm = new StreamViewModel(notifications, new UnselectedTelescopeControl(), new BlockingStatusControl(),
                new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.FirstServer().IsConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                var move = vm.MoveFocuserOutCommand.ExecuteAsync(null);
                var halt = vm.HaltFocuserCommand.ExecuteAsync(null);
                service.MoveResult.SetException(new FocuserMotionUnconfirmedException("Halt pending"));
                await move;
                Assert.True(vm.IsFocuserMoving);
                Assert.False(focuser.OperationError);
                Assert.Empty(notifications.Errors);
                haltBlock.SetResult();
                await halt;
                Assert.False(vm.IsFocuserMoving);
                Assert.Empty(notifications.Errors);
            }
            finally
            {
                haltBlock.TrySetResult();
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerDisconnect_WhileSelectingFocuserDoesNotClearSession()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new DelayedSelectionControl();
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var vm = new StreamViewModel(notifications, new UnselectedTelescopeControl(), new BlockingStatusControl(),
                new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, DeviceNumber = 1, ConnectionStatus = true };
            var selectionFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                vm.FirstServer().IsConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                Assert.True(vm.IsFocuserBusy);
                await vm.ToggleServerConnectionCommand.ExecuteAsync(vm.FirstServer());
                Assert.True(vm.IsServerConnected);
                Assert.Same(focuser, vm.SelectedFocuser);
                Assert.True(vm.IsFocuserBusy);
                Assert.Single(notifications.Errors);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.IsFocuserBusy) && !vm.IsFocuserBusy)
                        selectionFinished.TrySetResult();
                };
                service.First.SetResult(100);
                await selectionFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(100, vm.FocuserPosition);
            }
            finally
            {
                service.First.TrySetResult(null);
                vm.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_MoveFailureSetsDeviceErrorAndReleasesBusyState()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl();
            using var http = new HttpClient();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.Focusers.Add(focuser);
                viewModel.SelectedFocuser = focuser;
                var move = viewModel.MoveFocuserInCommand.ExecuteAsync(null);
                Assert.Equal(-10, service.Steps);
                service.MoveResult.SetException(new InvalidOperationException("Move failed"));
                await move;
                Assert.True(focuser.OperationError);
                Assert.False(viewModel.IsFocuserMoving);
                Assert.Equal(100, viewModel.FocuserPosition);
            }
            finally
            {
                service.MoveResult.TrySetResult(null);
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_RefusedMoveShowsNotificationWithoutDeviceError()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var service = new FakeFocuserControl();
            using var http = new HttpClient();
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = new StreamViewModel(notifications, new UnselectedTelescopeControl(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, ConnectionStatus = true };
            try
            {
                viewModel.FirstServer().IsConnected = true;
                viewModel.Focusers.Add(focuser);
                viewModel.SelectedFocuser = focuser;
                var move = viewModel.MoveFocuserOutCommand.ExecuteAsync(null);
                service.MoveResult.SetException(new FocuserMoveRefusedException("Out of range"));
                await move;
                Assert.Contains("FocuserMoveOutOfRange", notifications.Errors);
                Assert.False(focuser.OperationError);
                Assert.False(viewModel.IsFocuserMoving);
            }
            finally
            {
                service.MoveResult.TrySetResult(null);
                viewModel.FirstServer().IsConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class BlockingStatusControl : IDeviceStatusService
    {
        private readonly TaskCompletionSource<bool> never = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token) => throw new InvalidOperationException();
        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => never.Task.WaitAsync(token);
        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => never.Task.WaitAsync(token);
    }

    private sealed class DelayedSelectionControl : IFocuserControlService
    {
        public TaskCompletionSource<int?> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int?> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) => throw new InvalidOperationException();
        public Task<int?> SelectFocuserAsync(Focuser focuser) => focuser.DeviceNumber == 1 ? First.Task : Second.Task;
        public void ClearSelectedFocuser() { }
        public Task ReleaseServerAsync(string address, int port) => Task.CompletedTask;
        public Task<int?> MoveByAsync(int steps) => throw new InvalidOperationException();
        public Task HaltAsync() => throw new InvalidOperationException();
    }

    private sealed class FakeFocuserControl : IFocuserControlService
    {
        public Focuser? Selected { get; private set; }
        public int? Steps { get; private set; }
        public int Halts { get; private set; }
        public bool FailHalt { get; set; }
        public bool FailClear { get; set; }
        public TaskCompletionSource? HaltBlock { get; set; }
        public TaskCompletionSource<int?> MoveResult { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) => throw new InvalidOperationException("Unexpected discovery");
        public Task<int?> SelectFocuserAsync(Focuser focuser) { Selected = focuser; return Task.FromResult<int?>(100); }
        public Task ReleaseServerAsync(string address, int port)
        {
            if (FailClear) throw new FocuserMotionUnconfirmedException("Focuser still active");
            if (Selected is { } focuser && focuser.IsOnServer(address, port)) Selected = null;
            return Task.CompletedTask;
        }
        public void ClearSelectedFocuser()
        {
            if (FailClear) throw new FocuserMotionUnconfirmedException("Focuser still active");
            Selected = null;
        }
        public Task<int?> MoveByAsync(int steps) { Steps = steps; return MoveResult.Task; }
        public async Task HaltAsync()
        {
            Halts++;
            if (HaltBlock is not null) await HaltBlock.Task;
            if (FailHalt) throw new InvalidOperationException("Halt failed");
        }
    }

    }