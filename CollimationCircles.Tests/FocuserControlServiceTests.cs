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
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new AlpacaTelescopeClient(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { DeviceNumber = 4, ConnectionStatus = true };
            try
            {
                viewModel.IsServerConnected = true;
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
                viewModel.IsServerConnected = false;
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
            var vm = new StreamViewModel(notifications, new AlpacaTelescopeClient(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ConnectionStatus = true };
            try
            {
                vm.IsServerConnected = true;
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
                var other = new Focuser { DeviceNumber = 9, ConnectionStatus = true };
                vm.Focusers.Add(other);
                var reconcile = typeof(StreamViewModel).GetMethod("ReconcileConnectedDevicesAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                await (Task)reconcile.Invoke(vm, null)!;
                Assert.Same(focuser, vm.SelectedFocuser);

                await vm.ToggleServerConnectionCommand.ExecuteAsync(null);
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
                vm.IsServerConnected = false;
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
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new AlpacaTelescopeClient(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var first = new Focuser { DeviceNumber = 1, ConnectionStatus = true };
            var second = new Focuser { DeviceNumber = 2, ConnectionStatus = true };
            try
            {
                vm.IsServerConnected = true;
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
                vm.IsServerConnected = false;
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
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new AlpacaTelescopeClient(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.IsServerConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                var move = vm.MoveFocuserOutCommand.ExecuteAsync(null);
                await vm.ToggleServerConnectionCommand.ExecuteAsync(null);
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
                vm.IsServerConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(vm);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Reset_WhenFocuserCannotBeReleasedPreservesSelectionAndMotionState()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(() =>
        {
            var service = new FakeFocuserControl { FailClear = true };
            var vm = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new AlpacaTelescopeClient(),
                new BlockingStatusControl(), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                vm.IsFocuserMoving = true;
                var reset = typeof(StreamViewModel).GetMethod("ResetFocuserState", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var error = Assert.Throws<System.Reflection.TargetInvocationException>(() => reset.Invoke(vm, null));
                Assert.IsType<FocuserMotionUnconfirmedException>(error.InnerException);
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
            return Task.FromResult(true);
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
            var vm = new StreamViewModel(notifications, new AlpacaTelescopeClient(), new BlockingStatusControl(),
                new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { DeviceNumber = 1, ConnectionStatus = true };
            try
            {
                vm.IsServerConnected = true;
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
                vm.IsServerConnected = false;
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
            var vm = new StreamViewModel(notifications, new AlpacaTelescopeClient(), new BlockingStatusControl(),
                new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { DeviceNumber = 1, ConnectionStatus = true };
            var selectionFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                vm.IsServerConnected = true;
                vm.Focusers.Add(focuser);
                vm.SelectedFocuser = focuser;
                Assert.True(vm.IsFocuserBusy);
                await vm.ToggleServerConnectionCommand.ExecuteAsync(null);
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
                vm.IsServerConnected = false;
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
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new AlpacaTelescopeClient(),
                new AlpacaDeviceStatusService(http), new CameraService(new FrameLifecycleTests.FakeControl()), service);
            var focuser = new Focuser { ConnectionStatus = true };
            try
            {
                viewModel.IsServerConnected = true;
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
                viewModel.IsServerConnected = false;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AlpacaAdapter_DiscoverSelectMoveAndHaltUseExistingProtocol()
    {
        var handler = new FocuserHandler();
        using var http = new HttpClient(handler);
        IFocuserControlService service = new AlpacaFocuserClient(http);

        var focuser = Assert.Single(await service.DiscoverFocusersAsync("localhost", 11111));
        Assert.Equal(4, focuser.DeviceNumber);
        Assert.Equal("Test focuser", focuser.Name);
        Assert.Equal(100, await service.SelectFocuserAsync(focuser));
        Assert.Equal(110, await service.MoveByAsync(10));
        await service.HaltAsync();
        Assert.Contains(handler.Requests, request => request.StartsWith("PUT /api/v1/focuser/4/move ", StringComparison.Ordinal) && request.Contains("Position=110", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, request => request.StartsWith("PUT /api/v1/focuser/4/halt ", StringComparison.Ordinal));
        Assert.Contains("GET /api/v1/focuser/4/ismoving", handler.Requests);
        service.ClearSelectedFocuser();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveByAsync(10));
    }

    [Theory]
    [InlineData(true, 995, 10, 1000)]
    [InlineData(false, 100, -150, -100)]
    public async Task AlpacaAdapter_PreservesAbsoluteAndRelativeMoveLimits(bool absolute, int position, int steps, int expectedTarget)
    {
        var handler = new FocuserHandler(absolute, position, expectedTarget);
        using var http = new HttpClient(handler);
        IFocuserControlService service = new AlpacaFocuserClient(http);
        var focuser = Assert.Single(await service.DiscoverFocusersAsync("localhost", 11111));
        Assert.Equal(absolute ? position : null, await service.SelectFocuserAsync(focuser));
        Assert.Equal(absolute ? expectedTarget : null, await service.MoveByAsync(steps));
        Assert.Contains(handler.Requests, request => request.StartsWith("PUT /api/v1/focuser/4/move ", StringComparison.Ordinal) &&
            request.Contains($"Position={expectedTarget}", StringComparison.Ordinal));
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

    private sealed class FocuserHandler(bool absolute = true, int initialPosition = 100, int expectedTarget = 110) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        private int position = initialPosition;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add($"{request.Method} {path}" + (body.Length > 0 ? $" {body}" : ""));
            string value = path switch
            {
                "/management/v1/configureddevices" => "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Test focuser\"}]",
                "/api/v1/focuser/4/connected" => "true",
                "/api/v1/focuser/4/absolute" => absolute ? "true" : "false",
                "/api/v1/focuser/4/maxstep" => "1000",
                "/api/v1/focuser/4/maxincrement" => "100",
                "/api/v1/focuser/4/position" => position.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "/api/v1/focuser/4/ismoving" => "false",
                "/api/v1/focuser/4/move" when body.Contains($"Position={expectedTarget}", StringComparison.Ordinal) => SetPosition(),
                "/api/v1/focuser/4/halt" => "null",
                _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {path} {body}")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}") };
        }

        private string SetPosition() { position = expectedTarget; return "null"; }
    }
}