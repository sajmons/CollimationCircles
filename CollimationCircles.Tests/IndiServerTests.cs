using System.Net;
using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Tests;

public sealed class IndiServerTests
{
    private static IndiServerService CreateService() =>
        new(new DeviceProviderRegistry([new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5))]));

    [Fact]
    public async Task Service_ConnectReportsDevices_AndDisconnectIsIdempotent()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;

        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(IReadOnlyList<IndiDeviceInfo> found)
        {
            if (found.Any(d => d.Name == "CCD Simulator" && d.Kind == DeviceKind.Camera) &&
                found.Any(d => d.Name == "Focuser Simulator" && d.Kind == DeviceKind.Focuser)) complete.TrySetResult();
        }

        // The first snapshot can hold only part of the devices; the rest arrive as changes.
        var devices = await service.ConnectAsync("127.0.0.1", port, Check, () => { }, CancellationToken.None);
        Check(devices);

        await complete.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.DisconnectAsync("127.0.0.1", port);
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_SetDeviceConnection_WaitsForPropertiesTheDriverDefinesAfterConnecting()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        server.LateCameraDefinition = "<defNumberVector device=\"CCD Simulator\" name=\"CCD_EXPOSURE\" state=\"Idle\"><defNumber name=\"CCD_EXPOSURE_VALUE\" min=\"0\" max=\"100\">0</defNumber></defNumberVector>";
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);

        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None);

        var indi = Assert.IsType<IndiConnection>(service.GetConnection("127.0.0.1", port));
        Assert.NotNull(indi.TryGetProperty(new DeviceIdentity(server.Identity, "CCD Simulator"), "CCD_EXPOSURE"));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_SetDeviceConnection_IsConfirmedAndPushedToListeners()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        var connectedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.ConnectAsync("127.0.0.1", port,
            devices => { if (devices.Any(d => d.Name == "CCD Simulator" && d.Connected is true)) connectedSeen.TrySetResult(); }, () => { }, CancellationToken.None);

        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None);

        await connectedSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", false, CancellationToken.None);
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task DisconnectContract_ConfirmsADisconnectTheServerReports_AndKeepsNotSentForUnknownDevices()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None);
        var indi = Assert.IsType<IndiConnection>(service.GetConnection("127.0.0.1", port));

        var camera = new IndiDeviceConnectionCommands(indi, new DeviceIdentity(server.Identity, "CCD Simulator"), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50));
        var unknown = new IndiDeviceConnectionCommands(indi, new DeviceIdentity(server.Identity, "Nope"), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50));

        Assert.Equal(DeviceDisconnectOutcome.Confirmed, await DeviceDisconnectCoordinator.DisconnectAsync(camera, CancellationToken.None));
        Assert.Equal(DeviceConnectionState.Disconnected, await camera.ObserveConnectionAsync(CancellationToken.None));
        Assert.Equal(DeviceDisconnectOutcome.NotSent, await DeviceDisconnectCoordinator.DisconnectAsync(unknown, CancellationToken.None));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_Disconnect_IsUnconfirmedWhenTheDriverIgnoresIt()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { IgnoreDisconnect = true };
        var service = CreateService();
        service.ConfirmationTimeout = TimeSpan.FromMilliseconds(600);
        service.ConfirmationDelay = TimeSpan.FromMilliseconds(50);
        var port = new Uri(server.Identity.ConnectionId).Port;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None);

        var failure = await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", false, CancellationToken.None));

        Assert.Contains("in time", failure.Message);
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_Disconnect_FailsFastWhenTheDriverReportsAnAlert()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { AlertOnDisconnect = true };
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        await service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None);

        var started = DateTime.UtcNow;
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", false, CancellationToken.None));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_SetDeviceConnection_FailsFastWithTheDriverMessage_WhenTheDriverReportsAnAlert()
    {
        await using var server = new IndiProviderTests.FakeIndiServer { FailConnect = true };
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);

        var started = DateTime.UtcNow;
        var failure = await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None));

        Assert.Contains("Serial port is busy", failure.Message);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_SetDeviceConnection_FailsWithoutSessionOrForUnknownDevice()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;

        await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetDeviceConnectionAsync("127.0.0.1", port, "CCD Simulator", true, CancellationToken.None));

        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        await Assert.ThrowsAsync<DeviceStatusException>(() => service.SetDeviceConnectionAsync("127.0.0.1", port, "Nope", true, CancellationToken.None));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_ReportsLostConnection_ButNotAnExplicitDisconnect()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => lost.TrySetResult(), CancellationToken.None);

        server.DropClient();

        await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task Service_ExplicitDisconnectDoesNotReportLoss()
    {
        await using var server = new IndiProviderTests.FakeIndiServer();
        var service = CreateService();
        var port = new Uri(server.Identity.ConnectionId).Port;
        var reported = 0;
        await service.ConnectAsync("127.0.0.1", port, _ => { }, () => Interlocked.Increment(ref reported), CancellationToken.None);

        await service.DisconnectAsync("127.0.0.1", port);
        await Task.Delay(200);

        Assert.Equal(0, reported);
    }

    [Fact]
    public async Task Service_ConnectFailsWhenNothingListens()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        await Assert.ThrowsAnyAsync<Exception>(() => CreateService().ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None));
    }

    [Fact]
    public void Item_SameEndpointOnDifferentProvidersIsNotADuplicate()
    {
        var alpaca = new AlpacaServerItem("host", 7624);
        var indi = new AlpacaServerItem("HOST", 7624, DeviceServerSetting.IndiProvider);

        Assert.True(alpaca.IsAlpaca);
        Assert.True(indi.IsIndi);
        Assert.False(alpaca.IsSameEndpoint("host", 7624, DeviceServerSetting.IndiProvider));
        Assert.True(indi.IsSameEndpoint("host", 7624, DeviceServerSetting.IndiProvider));
        Assert.Equal(DeviceServerSetting.AlpacaProvider, new DeviceServerSetting().Provider);
    }

    [Fact]
    public async Task ViewModel_AddsIndiServerWithItsDefaultPort_AndConnectsAndDisconnects()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new IndiProviderTests.FakeIndiServer();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var notifications = new CameraCommandLifecycleTests.Notifications();
            var viewModel = TestViewModel.Create(notifications, indiServers: CreateService());

            viewModel.AddServerCommand.Execute(DeviceServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            Assert.Equal(DeviceServerSetting.DefaultIndiPort, added.Port);
            Assert.Contains(viewModel.SettingsViewModel.GetAlpacaServers(), s => s.Provider == DeviceServerSetting.IndiProvider);

            added.Address = "127.0.0.1";
            added.Port = port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.True(added.IsConnected);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.False(added.IsConnected);

            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_ListsIndiDevices_ConnectsAndDisconnectsThem_AndClearsThemWithTheServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new IndiProviderTests.FakeIndiServer();
        var port = new Uri(server.Identity.ConnectionId).Port;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var viewModel = TestViewModel.Create(new CameraCommandLifecycleTests.Notifications(), indiServers: CreateService());
            viewModel.AddServerCommand.Execute(DeviceServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = port;

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);

            var camera = Assert.Single(viewModel.CameraList, c => c.IsIndi);
            var focuser = Assert.Single(viewModel.Focusers);
            Assert.Equal("CCD Simulator", camera.Name);
            Assert.Equal("Focuser Simulator", focuser.Name);
            Assert.True(camera.IsDisconnected);
            Assert.Empty(viewModel.TelescopeMounts);

            await viewModel.ConnectDeviceCommand.ExecuteAsync(camera);
            Assert.True(camera.IsConnected);
            Assert.False(camera.OperationError);
            for (var i = 0; i < 100 && viewModel.SelectedCamera is null; i++) await Task.Delay(50);
            Assert.Same(camera, viewModel.SelectedCamera);
            Assert.True(viewModel.CanControlCamera);

            await viewModel.DisconnectDeviceCommand.ExecuteAsync(camera);
            Assert.True(camera.IsDisconnected);
            Assert.Null(viewModel.SelectedCamera);

            await viewModel.ConnectDeviceCommand.ExecuteAsync(focuser);
            Assert.True(focuser.IsConnected);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.False(added.IsConnected);
            Assert.True(focuser.IsDisconnected);
            Assert.DoesNotContain(viewModel.CameraList, c => c.IsIndi);
            Assert.Empty(viewModel.Focusers);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public void IndiDevice_IsNotServedByAnAlpacaServerOnTheSameEndpoint()
    {
        var indi = new Focuser { Name = "F", ServerAddress = "host", ServerPort = 7624, ProviderId = DeviceServerSetting.IndiProvider };
        var alpaca = new Focuser { Name = "F", ServerAddress = "host", ServerPort = 7624 };

        Assert.False(indi.IsOnServer("host", 7624));
        Assert.True(indi.IsOnIndiServer("HOST", 7624));
        Assert.True(alpaca.IsOnServer("host", 7624));
        Assert.False(alpaca.IsOnIndiServer("host", 7624));
    }
}
