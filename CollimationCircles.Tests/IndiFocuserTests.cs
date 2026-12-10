using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Tests;

[Collection("FocuserQuarantine")]
public sealed class IndiFocuserTests
{
    private const string AbortSwitch = "<defSwitchVector device=\"Focuser Simulator\" name=\"FOCUS_ABORT_MOTION\" state=\"Idle\"><defSwitch name=\"ABORT\">Off</defSwitch></defSwitchVector>";

    private static readonly DeviceFeatureRegistry<IFocuserMotionCommands> MotionRegistry = new([new IndiFocuserMotionFeatureAdapter()]);
    private static readonly DeviceFeatureRegistry<IFocuserPositionFeature> PositionRegistry = new([new IndiFocuserPositionFeatureAdapter()]);

    private static async Task<IDeviceProviderConnection> OpenAsync(IndiProviderTests.FakeIndiServer server) =>
        await new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5)).OpenConnectionAsync(server.Identity, CancellationToken.None);

    private static IndiServerService CreateService() =>
        new(new DeviceProviderRegistry([new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5))]));

    private static IndiFocuserControlService CreateFocuserService(IIndiServerService servers) =>
        new(servers, MotionRegistry, PositionRegistry) { MovePollInterval = TimeSpan.FromMilliseconds(20), MoveTimeout = TimeSpan.FromSeconds(10) };

    private static async Task<DeviceIdentity> FocuserAsync(IDeviceProviderConnection connection)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var change in connection.ReadChangesAsync(cts.Token))
        {
            var snapshot = Assert.IsType<DeviceChange.Snapshot>(change);
            if (snapshot.States.Any(s => s.Name == "Focuser Simulator")) return snapshot.States.Single(s => s.Name == "Focuser Simulator").Identity;
        }

        throw new InvalidOperationException("Discovery ended.");
    }

    [Fact]
    public async Task PositionFeature_ReadsFreshPositionAndLimits_AndIsOnlyOfferedForFocusers()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 42 };
        await using var connection = await OpenAsync(server);
        var focuser = await FocuserAsync(connection);

        Assert.True(PositionRegistry.TryCreate(connection, focuser, out var position));
        var first = await position!.Value.ReadAsync(CancellationToken.None);
        server.FocusPosition = 57;
        var second = await position.Value.ReadAsync(CancellationToken.None);

        Assert.Equal(42, first.Position);
        Assert.Equal(57, second.Position);
        Assert.True(second.IsAbsolute);
        Assert.Equal(0, second.Limits.MinimumPosition);
        Assert.Equal(100, second.Limits.MaximumPosition);
        Assert.False(PositionRegistry.TryCreate(connection, new DeviceIdentity(connection.Connection, "CCD Simulator"), out _));
    }

    [Fact]
    public async Task MotionFeature_AbsoluteOnlyDriver_MovesRelativelyThroughFreshPosition()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 20 };
        await using var connection = await OpenAsync(server);
        var focuser = await FocuserAsync(connection);
        Assert.True(MotionRegistry.TryCreate(connection, focuser, out var motion));

        var inward = await motion!.Value.RequestMoveAsync(new FocuserMoveRequest.Relative(FocuserDirection.Inward, 5), CancellationToken.None);

        Assert.Equal(DeviceCommandDispatch.Accepted, inward);
        for (var i = 0; i < 100 && server.FocusPosition != 15; i++) await Task.Delay(20);
        Assert.Equal(15, server.FocusPosition);
        Assert.Equal(FocuserMotionObservation.Moving, await motion.Value.ObserveMotionAsync(CancellationToken.None));
        Assert.Equal(FocuserMotionObservation.Moving, await motion.Value.ObserveMotionAsync(CancellationToken.None));
        Assert.Equal(FocuserMotionObservation.Stopped, await motion.Value.ObserveQuiescenceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MotionFeature_QuarantinedFocuserRefusesMovesUntilSafelyReadopted()
    {
        var settle = FocuserQuarantine.SettleTime;
        var interval = FocuserQuarantine.ProbeInterval;
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 20 };
        await using var connection = await OpenAsync(server);
        var focuser = await FocuserAsync(connection);
        Assert.True(MotionRegistry.TryCreate(connection, focuser, out var motion));
        var request = new FocuserMoveRequest.Relative(FocuserDirection.Inward, 5);
        try
        {
            FocuserQuarantine.Mark(focuser);
            Assert.Equal(DeviceCommandDispatch.NotSent, await motion!.Value.RequestMoveAsync(request, CancellationToken.None));

            FocuserQuarantine.SettleTime = TimeSpan.FromMinutes(5);
            Assert.Equal(FocuserMotionObservation.Unknown, await motion.Value.ObserveMotionAsync(CancellationToken.None));
            Assert.True(FocuserQuarantine.IsQuarantined(focuser));

            FocuserQuarantine.SettleTime = TimeSpan.Zero;
            FocuserQuarantine.ProbeInterval = TimeSpan.FromMilliseconds(1);
            Assert.Equal(FocuserMotionObservation.Stopped, await motion.Value.ObserveMotionAsync(CancellationToken.None));
            Assert.False(FocuserQuarantine.IsQuarantined(focuser));
            Assert.Equal(DeviceCommandDispatch.Accepted, await motion.Value.RequestMoveAsync(request, CancellationToken.None));
        }
        finally
        {
            FocuserQuarantine.SettleTime = settle;
            FocuserQuarantine.ProbeInterval = interval;
            FocuserQuarantine.Clear(focuser);
        }
    }

    [Fact]
    public async Task MotionFeature_HaltNeedsTheAbortProperty_AndSendsIt()
    {
        await using (var without = new IndiProviderTests.FakeIndiServer())
        {
            await using var connection = await OpenAsync(without);
            var focuser = await FocuserAsync(connection);
            Assert.True(MotionRegistry.TryCreate(connection, focuser, out var motion));
            Assert.Equal(DeviceCommandDispatch.NotSent, await motion!.Value.RequestHaltAsync(CancellationToken.None));
        }

        await using var server = new IndiProviderTests.FakeIndiServer { FocuserExtras = AbortSwitch };
        await using var withAbort = await OpenAsync(server);
        var identity = await FocuserAsync(withAbort);
        Assert.True(MotionRegistry.TryCreate(withAbort, identity, out var feature));

        Assert.Equal(DeviceCommandDispatch.Accepted, await feature!.Value.RequestHaltAsync(CancellationToken.None));
        for (var i = 0; i < 100 && !server.Received().Contains("name=\"ABORT\">On<"); i++) await Task.Delay(20);
        Assert.Contains("name=\"FOCUS_ABORT_MOTION\"", server.Received());
        Assert.Contains("name=\"ABORT\">On<", server.Received());
    }

    [Fact]
    public async Task ControlService_MovesWithinLimits_WaitsForTheEnd_AndRefusesOutOfRange()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 20 };
        var servers = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await servers.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        var service = CreateFocuserService(servers);
        var focuser = new Focuser { Name = "Focuser Simulator", ServerAddress = "127.0.0.1", ServerPort = port, ProviderId = AlpacaServerSetting.IndiProvider };

        Assert.Equal(20, await service.SelectFocuserAsync(focuser));
        server.BusyQueries = 0;
        Assert.Equal(30, await service.MoveByAsync(10));
        Assert.Equal(25, await service.MoveByAsync(-5));
        await Assert.ThrowsAsync<FocuserMoveRefusedException>(() => service.MoveByAsync(200));
        Assert.Equal(25, server.FocusPosition);

        await servers.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task ControlService_RequiresAnOpenServerAndASelection()
    {
        var servers = CreateService();
        var service = CreateFocuserService(servers);
        var focuser = new Focuser { Name = "Focuser Simulator", ServerAddress = "127.0.0.1", ServerPort = 1, ProviderId = AlpacaServerSetting.IndiProvider };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectFocuserAsync(focuser));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveByAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HaltAsync());
    }

    [Fact]
    public async Task ViewModel_SelectsAFocuserThatTheServerAlreadyReportsConnected()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 50, FocuserConnected = true };
        var port = new Uri(server.Identity.ConnectionId).Port;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            var focusers = new RoutedFocuserControlService(Ioc.Default.GetRequiredService<IFocuserControlService>(), CreateFocuserService(servers));
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()),
                new CameraService(new FrameLifecycleTests.FakeControl()),
                focusers, null, servers);
            viewModel.AddServerCommand.Execute(AlpacaServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);

            for (var i = 0; i < 100 && (viewModel.IsFocuserBusy || viewModel.FocuserPosition is null); i++) await Task.Delay(50);
            Assert.Same(viewModel.Focusers.Single(), viewModel.SelectedFocuser);
            Assert.Equal(50, viewModel.FocuserPosition);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_SelectsAnIndiFocuser_MovesAndHaltsIt_AndReleasesItWithTheServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new IndiProviderTests.FakeIndiServer { FocusPosition = 50, FocuserExtras = AbortSwitch };
        var port = new Uri(server.Identity.ConnectionId).Port;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            var focusers = new RoutedFocuserControlService(Ioc.Default.GetRequiredService<IFocuserControlService>(), CreateFocuserService(servers));
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), new UnselectedTelescopeControl(),
                new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()),
                new CameraService(new FrameLifecycleTests.FakeControl()),
                focusers, null, servers);
            viewModel.AddServerCommand.Execute(AlpacaServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            var focuser = Assert.Single(viewModel.Focusers);

            await viewModel.ConnectDeviceCommand.ExecuteAsync(focuser);
            for (var i = 0; i < 100 && viewModel.IsFocuserBusy; i++) await Task.Delay(50);

            Assert.Same(focuser, viewModel.SelectedFocuser);
            Assert.Equal(50, viewModel.FocuserPosition);
            Assert.True(viewModel.CanControlFocuser);

            viewModel.SelectedFocuserStep = 10;
            await viewModel.MoveFocuserOutCommand.ExecuteAsync(null);
            Assert.Equal(60, viewModel.FocuserPosition);
            Assert.False(viewModel.IsFocuserMoving);

            await viewModel.MoveFocuserInCommand.ExecuteAsync(null);
            Assert.Equal(50, viewModel.FocuserPosition);
            Assert.False(focuser.OperationError);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.False(added.IsConnected);
            Assert.Null(viewModel.SelectedFocuser);
            Assert.Empty(viewModel.Focusers);
            Assert.Null(viewModel.FocuserPosition);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }
}
