using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using CollimationCircles.Controls;
using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class TelescopeMotionCommandTests
{
    // The view model's default speed is 64x the sidereal rate.
    private static readonly string DefaultRate =
        "Rate=" + DefaultSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static double DefaultSpeed => TelescopeSpeedScale.ToDegreesPerSecond(64d);

    // A long poll interval keeps discovery to its first snapshot so it does not interfere with the requests under test.
    private static ProviderTelescopeControlService CreateClient(HttpClient http) => new(
        new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
        new DeviceFeatureRegistry<IMountStateFeature>([new AlpacaMountStateFeatureAdapter()]),
        new DeviceFeatureRegistry<IMountInfoFeature>([new AlpacaMountInfoFeatureAdapter()]),
        new DeviceFeatureRegistry<IMountMotionCommands>([new AlpacaMountMotionFeatureAdapter(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1))]),
        TimeSpan.FromMinutes(10));

    [Fact]
    public void TelescopeSpeeds_AreSiderealMultiplesUpToMaximum()
    {
        var viewModel = new StreamViewModel(new TestNotifications(), CreateClient(new HttpClient(new MotionHandler())), new AlpacaDeviceStatusService(new HttpClient(new PausedStatusHandler())));
        Assert.Equal(1d, viewModel.TelescopeSpeeds.First());
        Assert.Equal(800d, viewModel.TelescopeSpeeds.Last());
        Assert.Contains(viewModel.SelectedTelescopeSpeed, viewModel.TelescopeSpeeds);
        Assert.Equal(3.344d, TelescopeSpeedScale.ToDegreesPerSecond(800d), 5);
    }

    [Fact]
    public Task ReleaseDuringStart_WaitsForStartAndStopsAlreadyStartedMotion() =>
        RunOnUiThread(ReleaseDuringStartAsync);

    private static async Task ReleaseDuringStartAsync()
    {
        var handler = new MotionHandler { PauseFirstMove = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            Assert.True(viewModel.StartTelescopeMotionCommand.CanExecute(TelescopeDirection.UpRight));

            var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.UpRight);
            await handler.FirstMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(viewModel.IsTelescopeBusy);
            Assert.True(viewModel.StopTelescopeMotionCommand.CanExecute(null));

            var stop = viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            Assert.False(stop.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew");
            handler.CompleteFirstMove.TrySetResult();
            await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5));

            var movement = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
            Assert.Equal(4, movement.Length);
            Assert.Contains("Axis=0", movement[0].Body.Split('&'));
            Assert.Contains(DefaultRate, movement[0].Body.Split('&'));
            // The released start undoes its first axis before the stop zeroes both axes.
            Assert.Contains("Axis=0", movement[1].Body.Split('&'));
            Assert.Contains("Rate=0", movement[1].Body.Split('&'));
            Assert.Contains("Axis=0", movement[2].Body.Split('&'));
            Assert.Contains("Rate=0", movement[2].Body.Split('&'));
            Assert.Contains("Axis=1", movement[3].Body.Split('&'));
            Assert.Contains("Rate=0", movement[3].Body.Split('&'));
            Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(viewModel.IsTelescopeBusy);
            Assert.False(mount.OperationError);
            Assert.False(mount.LocalOperationInProgress);
        }
        finally
        {
            handler.CompleteFirstMove.TrySetResult();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task ConnectionLossDuringStart_CancelsAndStopsWithoutAView() => RunOnUiThread(ConnectionLossDuringStartAsync);

    private static async Task ConnectionLossDuringStartAsync()
    {
        var handler = new MotionHandler { PauseFirstMove = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.UpRight);
            await handler.FirstMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            mount.ConnectionStatus = null;
            Assert.False(start.IsCompleted);
            handler.CompleteFirstMove.TrySetResult();
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
            Assert.Equal(4, moves.Length);
            Assert.Contains(DefaultRate, moves[0].Body.Split('&'));
            Assert.All(moves.Skip(1), move => Assert.Contains("Rate=0", move.Body.Split('&')));
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
        }
        finally
        {
            handler.CompleteFirstMove.TrySetResult();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task ReleaseBeforeMovement_PreventsStartAndCompletesStop() =>
        RunOnUiThread(ReleaseBeforeMovementAsync);

    private static async Task ReleaseBeforeMovementAsync()
    {
        var handler = new MotionHandler { PauseStartParkRead = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
            await handler.StartParkReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(handler.CompleteStartParkRead.Task.IsCompleted);

            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "abortslew" || request.Endpoint == "pulseguide");
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(viewModel.IsTelescopeBusy);
            Assert.False(mount.OperationError);
            Assert.False(mount.LocalOperationInProgress);
        }
        finally
        {
            handler.CompleteStartParkRead.TrySetResult();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task ReleaseWhileReadingConnection_DoesNotWaitForResponse() => RunOnUiThread(ReleaseWhileReadingConnectionAsync);

    private static async Task ReleaseWhileReadingConnectionAsync()
    {
        var handler = new MotionHandler();
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var notifications = new TestNotifications();
        var viewModel = new StreamViewModel(notifications, client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            handler.PauseConnectionRead = true;
            var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
            await handler.ConnectionReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(handler.CompleteConnectionRead.Task.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "abortslew" || request.Endpoint == "pulseguide");
            Assert.False(mount.OperationError);
            Assert.Empty(notifications.Errors);
        }
        finally
        {
            handler.CompleteConnectionRead.TrySetResult();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Theory]
    [InlineData(TelescopeDirection.Up, 1)]
    [InlineData(TelescopeDirection.UpRight, 1)]
    public Task ReleaseWhileReadingRates_DoesNotSendLateMovement(TelescopeDirection direction, int blockedAxis) =>
        RunOnUiThread(() => ReleaseWhileReadingRatesAsync(direction, blockedAxis));

    private static async Task ReleaseWhileReadingRatesAsync(TelescopeDirection direction, int blockedAxis)
    {
        var handler = new MotionHandler { PauseAxisRates = blockedAxis };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var notifications = new TestNotifications();
        var viewModel = new StreamViewModel(notifications, client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            var start = viewModel.StartTelescopeMotionCommand.ExecuteAsync(direction);
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stop = viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            await Task.WhenAll(start, stop).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(handler.CompleteAxisRates.Task.IsCompleted);
            // All axis limits are read before the first movement is sent, so a release during the read sends nothing.
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "abortslew");
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(viewModel.IsTelescopeBusy);
            Assert.False(mount.OperationError);
            Assert.Empty(notifications.Errors);
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public Task Start_RejectsRemoteOrUnknownMotionWithoutAborting(
        bool isSlewing, bool isPulseGuiding, bool pulseStateNotImplemented, bool pulseCapabilityNotImplemented) =>
        RunOnUiThread(() => StartRejectsRemoteMotionAsync(isSlewing, isPulseGuiding, pulseStateNotImplemented, pulseCapabilityNotImplemented));

    private static async Task StartRejectsRemoteMotionAsync(bool isSlewing, bool isPulseGuiding, bool pulseStateNotImplemented, bool pulseCapabilityNotImplemented)
    {
        var handler = new MotionHandler
        {
            IsSlewing = isSlewing,
            IsPulseGuiding = isPulseGuiding,
            PulseStateNotImplemented = pulseStateNotImplemented,
            PulseCapabilityNotImplemented = pulseCapabilityNotImplemented,
            CanPulseGuide = true
        };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);

            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Any(parameter => parameter.StartsWith("Rate=", StringComparison.Ordinal) && parameter != "Rate=0"));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(viewModel.IsTelescopeBusy);
            Assert.True(mount.OperationError);
            Assert.False(mount.LocalOperationInProgress);
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public async Task Start_WhenPulseGuideIsUnsupportedDoesNotRequirePulseState()
    {
        var handler = new MotionHandler { CanPulseGuide = false, PulseStateNotImplemented = true };
        using var http = new HttpClient(handler);
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);

        await client.StartMotion(TelescopeDirection.Up, DefaultSpeed, CancellationToken.None);

        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains(DefaultRate));
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "ispulseguiding");
        await client.StopMotion();
    }

    [Fact]
    public async Task Start_WhenPulseStateIsNotImplementedStillStartsMotion()
    {
        var handler = new MotionHandler { CanPulseGuide = true, PulseStateNotImplemented = true, Tracking = true };
        using var http = new HttpClient(handler);
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);

        await client.StartMotion(TelescopeDirection.Up, DefaultSpeed, CancellationToken.None);
        await handler.PulseGuideStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(handler.Requests, request => request.Endpoint == "pulseguide");
        await client.StopMotion();
    }

    [Fact]
    public async Task Start_WhenMountIsNotTrackingUsesMoveAxisInsteadOfPulseGuide()
    {
        var handler = new MotionHandler { CanPulseGuide = true, PulseStateNotImplemented = true, Tracking = false };
        using var http = new HttpClient(handler);
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);

        await client.StartMotion(TelescopeDirection.Up, DefaultSpeed, CancellationToken.None);

        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains(DefaultRate));
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide");
        await client.StopMotion();
    }

    [Fact]
    public Task ParkedMount_DisablesDirectionButtons() =>
        RunOnUiThread(ParkedMountDisablesDirectionButtonsAsync);

    private static async Task ParkedMountDisablesDirectionButtonsAsync()
    {
        var handler = new MotionHandler();
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            Assert.True(viewModel.CanHoldTelescopeDirection);

            viewModel.TelescopeParked = true;
            Assert.False(viewModel.CanHoldTelescopeDirection);

            viewModel.TelescopeParked = false;
            Assert.True(viewModel.CanHoldTelescopeDirection);
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task RejectedPark_RevertsParkedToggle() =>
        RunOnUiThread(RejectedParkRevertsParkedToggleAsync);

    private static async Task RejectedParkRevertsParkedToggleAsync()
    {
        // The server rejects the park request, so the toggle must return to its previous state.
        var handler = new MotionHandler { RejectPark = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);

            viewModel.TelescopeParked = true;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (viewModel.TelescopeParked && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            Assert.False(viewModel.TelescopeParked);
            Assert.Contains(handler.Requests, request => request.Endpoint == "park");
            Assert.True(viewModel.CanHoldTelescopeDirection);
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task IgnoredTrackingRequest_RevertsTrackingToggle() =>
        RunOnUiThread(IgnoredTrackingRequestRevertsTrackingToggleAsync);

    private static async Task IgnoredTrackingRequestRevertsTrackingToggleAsync()
    {
        // The mount accepts the request but keeps reporting tracking=false, so the toggle must show the real state.
        var handler = new MotionHandler { Tracking = false };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);

            viewModel.TelescopeTracking = true;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (viewModel.TelescopeTracking && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            Assert.False(viewModel.TelescopeTracking);
            Assert.Contains(handler.Requests, request => request.Endpoint == "tracking" && request.Body.Split('&').Contains("Tracking=true"));
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task StartThenRelease_UpdatesMovementStateAndStopsMotion() =>
        RunOnUiThread(StartThenReleaseAsync);

    private static async Task StartThenReleaseAsync()
    {
        var handler = new MotionHandler();
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
            Assert.True(viewModel.IsTelescopeMoving);
            Assert.True(mount.LocalOperationInProgress);
            Assert.True(viewModel.StopTelescopeMotionCommand.CanExecute(null));
            Assert.False(viewModel.StartTelescopeMotionCommand.CanExecute(TelescopeDirection.Up));

            await viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(viewModel.IsTelescopeBusy);
            Assert.False(mount.LocalOperationInProgress);
            Assert.False(mount.OperationError);
            Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task UnconfirmedStop_ReportsDangerAndAllowsRetry() => RunOnUiThread(UnconfirmedStopAsync);

    private static async Task UnconfirmedStopAsync()
    {
        var handler = new MotionHandler { FailAxisOneStop = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var notifications = new TestNotifications();
        var viewModel = new StreamViewModel(notifications, client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, mount);
            await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
            await viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsTelescopeMoving);
            Assert.True(mount.OperationError);
            Assert.True(mount.LocalOperationInProgress);
            Assert.Contains(notifications.Errors, error => error.Message == "TelescopeStopUnconfirmed");
            Assert.True(viewModel.StopTelescopeMotionCommand.CanExecute(null));
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(viewModel.FirstServer());
            Assert.True(viewModel.IsServerConnected);
            Assert.True(viewModel.IsTelescopeMoving);
            Assert.Same(mount, viewModel.SelectedTelescopeMount);
            viewModel.FirstServer().IsConnected = false;
            Assert.False(viewModel.CanControlTelescope);
            Assert.True(viewModel.CanStopTelescope);

            handler.FailAxisOneStop = false;
            await viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            Assert.False(viewModel.CanStopTelescope);
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.False(mount.LocalOperationInProgress);
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Fact]
    public Task HoldingDirectionButton_ContinuesUntilPointerRelease() => RunOnUiThread(HoldingDirectionButtonAsync);

    private static async Task HoldingDirectionButtonAsync()
    {
        var handler = new MotionHandler { RejectMoveAxisWithInvocationError = true, CanPulseGuide = true, Tracking = true };
        using var http = new HttpClient(handler);
        using var statusHttp = new HttpClient(new PausedStatusHandler());
        var client = CreateClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        mount.ConnectionStatus = true;
        var viewModel = new StreamViewModel(new TestNotifications(), client, new AlpacaDeviceStatusService(statusHttp));
        IPointer? capturedPointer = null;
        var button = new Button { Width = 100, Height = 60, DataContext = viewModel };
        button.AddHandler(InputElement.PointerPressedEvent, (_, args) => capturedPointer = args.Pointer, handledEventsToo: true);
        button.Bind(InputElement.IsEnabledProperty, new Binding(nameof(StreamViewModel.CanHoldTelescopeDirection)));
        PointerHoldCommand.SetPressedCommand(button, viewModel.StartTelescopeMotionCommand);
        PointerHoldCommand.SetPressedCommandParameter(button, TelescopeDirection.Up);
        PointerHoldCommand.SetReleasedCommand(button, viewModel.StopTelescopeMotionCommand);
        PointerHoldCommand.SetIsEnabled(button, true);
        var window = new Window { Width = 150, Height = 100, Content = button };
        try
        {
            await SelectMountAsync(viewModel, mount);
            window.Show();
            window.MouseDown(new Point(20, 20), MouseButton.Left);
            await handler.PulseGuideStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.StartTelescopeMotionCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(viewModel.IsTelescopeMoving);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis");
            Assert.Contains(handler.Requests, request => request.Endpoint == "pulseguide");
            Assert.NotNull(capturedPointer);
            Assert.Same(button, capturedPointer!.Captured);

            window.MouseUp(new Point(20, 20), MouseButton.Left);
            await viewModel.StopTelescopeMotionCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(viewModel.IsTelescopeMoving);
            Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
        }
        finally
        {
            window.Close();
            viewModel.FirstServer().IsConnected = false;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SwitchingDevice_RequiresConfirmedDisconnect(bool confirmDisconnect) =>
        RunOnUiThread(() => SwitchingDeviceAsync(confirmDisconnect));

    private static async Task SwitchingDeviceAsync(bool confirmDisconnect)
    {
        var motion = new MotionHandler();
        var status = new SwitchStatusHandler { ConfirmDisconnect = confirmDisconnect };
        using var http = new HttpClient(motion);
        using var statusHttp = new HttpClient(status);
        var client = CreateClient(http);
        var previous = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        previous.ConnectionStatus = true;
        var target = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "Second mount", DeviceNumber = 1, ConnectionStatus = false };
        var notifications = new TestNotifications();
        var viewModel = new StreamViewModel(notifications, client, new AlpacaDeviceStatusService(statusHttp));
        try
        {
            await SelectMountAsync(viewModel, previous);
            viewModel.TelescopeMounts.Add(target);
            await viewModel.ConnectDeviceCommand.ExecuteAsync(target).WaitAsync(TimeSpan.FromSeconds(5));

            var requests = status.Requests.ToArray();
            Assert.Equal(("PUT", 0, "Connected=false"), requests[0]);
            Assert.Equal(("GET", 0, ""), requests[1]);
            if (confirmDisconnect)
            {
                Assert.Equal(4, requests.Length);
                Assert.Equal(("PUT", 1, "Connected=true"), requests[2]);
                Assert.Equal(("GET", 1, ""), requests[3]);
                Assert.False(previous.IsConnected);
                Assert.True(target.IsConnected);
                Assert.Same(target, viewModel.SelectedTelescopeMount);
                Assert.Empty(notifications.Errors);
            }
            else
            {
                Assert.Equal(2, requests.Length);
                Assert.True(previous.IsConnectionUnknown);
                Assert.True(previous.OperationError);
                Assert.False(target.IsConnected);
                Assert.Same(previous, viewModel.SelectedTelescopeMount);
                Assert.NotEmpty(notifications.Errors);
            }
        }
        finally
        {
            viewModel.FirstServer().IsConnected = false;
        }
    }

    private static async Task RunOnUiThread(Func<Task> test)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            await test();
            return true;
        }, CancellationToken.None);
    }

    private static async Task SelectMountAsync(StreamViewModel viewModel, TelescopeMount mount)
    {
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(StreamViewModel.IsTelescopeBusy) && !viewModel.IsTelescopeBusy)
                selected.TrySetResult();
        }

        viewModel.FirstServer().IsConnected = true;
        viewModel.TelescopeMounts.Add(mount);
        viewModel.PropertyChanged += OnPropertyChanged;
        try
        {
            viewModel.SelectedTelescopeMount = mount;
            await selected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(mount.OperationError);
        }
        finally
        {
            viewModel.PropertyChanged -= OnPropertyChanged;
        }
    }

    private sealed class PausedStatusHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Status monitoring should have been cancelled.");
        }
    }

    private sealed class SwitchStatusHandler : HttpMessageHandler
    {
        public bool ConfirmDisconnect { get; init; }
        public ConcurrentQueue<(string Method, int Device, string Request)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var device = int.Parse(request.RequestUri!.Segments[^2].TrimEnd('/'));
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(token);
            var operation = body.Split('&').FirstOrDefault(part => part.StartsWith("Connected=")) ?? string.Empty;
            Requests.Enqueue((request.Method.Method, device, operation));
            if (request.Method == HttpMethod.Get && device == 0 && !ConfirmDisconnect)
                throw new HttpRequestException("Connection status unavailable");

            var json = request.Method == HttpMethod.Put ? "{\"ErrorNumber\":0}" :
                device == 0 ? "{\"Value\":false,\"ErrorNumber\":0}" : "{\"Value\":true,\"ErrorNumber\":0}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class MotionHandler : HttpMessageHandler
    {
        private int parkReads;
        public bool PauseFirstMove { get; init; }
        public bool PauseStartParkRead { get; init; }
        public bool PauseConnectionRead { get; set; }
        public int? PauseAxisRates { get; init; }
        public bool FailAxisOneStop { get; set; }
        public bool RejectMoveAxisWithInvocationError { get; init; }
        public bool CanPulseGuide { get; init; }
        public bool Tracking { get; init; }
        public bool RejectPark { get; init; }
        public bool IsSlewing { get; init; }
        public bool IsPulseGuiding { get; init; }
        public bool PulseStateNotImplemented { get; init; }
        public bool PulseCapabilityNotImplemented { get; init; }
        public TaskCompletionSource PulseGuideStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ConnectionReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteConnectionRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstMoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteFirstMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Avalonia.Input.IPointer? CapturedPointer { get; private set; }
        public TaskCompletionSource StartParkReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteStartParkRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AxisRatesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteAxisRates { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(string Endpoint, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var endpoint = request.RequestUri!.Segments[^1];
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((endpoint, body));
            if (request.Method == HttpMethod.Get && endpoint == "ispulseguiding" && PulseStateNotImplemented)
                return Json("{\"ErrorNumber\":1025,\"ErrorMessage\":\"Method not implemented\"}", HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Get && endpoint == "canpulseguide" && PulseCapabilityNotImplemented)
                return Json("{\"ErrorNumber\":1025,\"ErrorMessage\":\"Method not implemented\"}", HttpStatusCode.BadRequest);
            if (endpoint == "park" && RejectPark)
                return Json("{\"ErrorNumber\":1035,\"ErrorMessage\":\"Park rejected\"}");
            if (endpoint == "moveaxis" && RejectMoveAxisWithInvocationError && !body.Split('&').Contains("Rate=0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":-2146233069,\"ErrorMessage\":\"Exception has been thrown by the target of an invocation.\"}", Encoding.UTF8, "application/json") };
            if (endpoint == "moveaxis" && FailAxisOneStop && body.Split('&').Contains("Axis=1") && body.Split('&').Contains("Rate=0"))
                throw new HttpRequestException("Stop response unavailable");
            if (endpoint == "connected" && request.Method == HttpMethod.Get && PauseConnectionRead)
            {
                ConnectionReadStarted.TrySetResult();
                await CompleteConnectionRead.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "atpark" && Interlocked.Increment(ref parkReads) == 2 && PauseStartParkRead)
            {
                StartParkReadStarted.TrySetResult();
                await CompleteStartParkRead.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "moveaxis" && PauseFirstMove && FirstMoveStarted.TrySetResult())
                await CompleteFirstMove.Task.WaitAsync(cancellationToken);
            if (endpoint == "axisrates" && PauseAxisRates is int axis &&
                request.RequestUri.Query.Contains($"Axis={axis}", StringComparison.Ordinal))
            {
                AxisRatesStarted.TrySetResult();
                await CompleteAxisRates.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "pulseguide")
                PulseGuideStarted.TrySetResult();

            var json = endpoint switch
            {
                "configureddevices" => "{\"Value\":[{\"DeviceType\":\"Telescope\",\"DeviceName\":\"Test mount\",\"DeviceNumber\":0,\"UniqueID\":\"mount-0\"}],\"ErrorNumber\":0}",
                "connected" or "canmoveaxis" => "{\"Value\":true,\"ErrorNumber\":0}",
                "tracking" => $"{{\"Value\":{(Tracking ? "true" : "false")},\"ErrorNumber\":0}}",
                "atpark" => "{\"Value\":false,\"ErrorNumber\":0}",
                "slewing" => $"{{\"Value\":{(IsSlewing ? "true" : "false")},\"ErrorNumber\":0}}",
                "ispulseguiding" => $"{{\"Value\":{(IsPulseGuiding ? "true" : "false")},\"ErrorNumber\":0}}",
                "canpulseguide" => $"{{\"Value\":{(CanPulseGuide ? "true" : "false")},\"ErrorNumber\":0}}",
                "focallength" or "aperturediameter" => "{\"Value\":1.0,\"ErrorNumber\":0}",
                "axisrates" => "{\"Value\":[{\"Minimum\":0.1,\"Maximum\":2.0}],\"ErrorNumber\":0}",
                "moveaxis" or "abortslew" or "pulseguide" or "park" or "unpark" => "{\"ErrorNumber\":0}",
                _ => throw new InvalidOperationException($"Unexpected request: {endpoint}.")
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        private static HttpResponseMessage Json(string content, HttpStatusCode statusCode = HttpStatusCode.OK) =>
            new(statusCode) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    }

    private sealed class TestNotifications : INotificationService
    {
        public List<(string Title, string Message)> Errors { get; } = [];
        public void Initialize(WindowNotificationManager manager) { }
        public void ShowInfo(string title, string message) { }
        public void ShowSuccess(string title, string message) { }
        public void ShowWarning(string title, string message) { }
        public void ShowError(string title, string message) => Errors.Add((title, message));
    }
}
