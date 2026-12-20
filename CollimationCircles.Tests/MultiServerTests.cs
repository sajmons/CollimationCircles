using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System.Collections.Concurrent;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class MultiServerTests
{
    private const string AddressA = "a.test";
    private const int PortA = 1111;
    private const string AddressB = "b.test";
    private const int PortB = 2222;

    [Fact]
    public void DeviceServerMatching_IgnoresAddressCaseAndBracketsButNotPort()
    {
        var camera = new Camera { ServerAddress = "Host.Test", ServerPort = 11111 };

        Assert.True(camera.IsOnServer("host.test", 11111));
        Assert.True(camera.IsOnServer(" [host.test] ", 11111));
        Assert.False(camera.IsOnServer("host.test", 11112));
        Assert.False(camera.IsOnServer("other.test", 11111));
        Assert.Equal("Host.Test:11111", camera.ServerLabel);
        Assert.False(new Camera { ProviderId = Camera.ScreenCaptureProvider }.HasServer);
    }

    [Fact]
    public async Task SameNumberAndUniqueId_OnTwoServers_AreDistinctDevicesOnTheirOwnServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                await harness.ConnectBothAsync();

                Assert.Equal(2, harness.Vm.DeviceCameras.Count());
                Assert.Equal(2, harness.Vm.TelescopeMounts.Count);
                Assert.Equal(2, harness.Vm.Focusers.Count);
                Assert.NotSame(harness.CameraA, harness.CameraB);
                Assert.Equal((harness.CameraA.DeviceNumber, harness.CameraA.AlpacaUniqueId), (harness.CameraB.DeviceNumber, harness.CameraB.AlpacaUniqueId));
                Assert.True(harness.CameraA.IsOnServer(AddressA, PortA));
                Assert.True(harness.CameraB.IsOnServer(AddressB, PortB));
                Assert.True(harness.MountB.IsOnServer(AddressB, PortB));
                Assert.True(harness.FocuserB.IsOnServer(AddressB, PortB));
                Assert.True(harness.Vm.HasMultipleConnectedServers);

                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.CameraB);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountB);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.FocuserB);

                Assert.Equal(
                    [(AddressB, PortB, DeviceStatusKind.Camera, 1, true), (AddressB, PortB, DeviceStatusKind.Telescope, 1, true), (AddressB, PortB, DeviceStatusKind.Focuser, 1, true)],
                    harness.Status.Sets.ToArray());
                Assert.Contains(harness.Status.Reads, read => read.Address == AddressA);
                Assert.Contains(harness.Status.Reads, read => read.Address == AddressB);
                Assert.True(harness.CameraB.IsConnected);
                Assert.False(harness.CameraA.IsConnected);
                Assert.Same(harness.CameraB, harness.Vm.SelectedCamera);
                Assert.Same(harness.MountB, harness.Vm.SelectedTelescopeMount);
                Assert.Same(harness.FocuserB, harness.Vm.SelectedFocuser);
                Assert.Same(harness.MountB, harness.Telescopes.Selected);
                Assert.Same(harness.FocuserB, harness.Focusers.Selected);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectingOnAnotherServer_DisconnectsTheActiveDeviceOfEachFunction()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                await harness.ConnectBothAsync();
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.CameraA);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountA);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.FocuserA);
                Assert.True(harness.CameraA.IsConnected && harness.MountA.IsConnected && harness.FocuserA.IsConnected);
                harness.Status.Sets.Clear();

                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.CameraB);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountB);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.FocuserB);

                Assert.Equal(
                [
                    (AddressA, PortA, DeviceStatusKind.Camera, 1, false), (AddressB, PortB, DeviceStatusKind.Camera, 1, true),
                    (AddressA, PortA, DeviceStatusKind.Telescope, 1, false), (AddressB, PortB, DeviceStatusKind.Telescope, 1, true),
                    (AddressA, PortA, DeviceStatusKind.Focuser, 1, false), (AddressB, PortB, DeviceStatusKind.Focuser, 1, true)
                ], harness.Status.Sets.ToArray());
                Assert.Single(harness.Vm.CameraList, camera => camera.IsConnected);
                Assert.Same(harness.CameraB, harness.Vm.SelectedCamera);
                Assert.Same(harness.MountB, harness.Vm.SelectedTelescopeMount);
                Assert.Same(harness.FocuserB, harness.Vm.SelectedFocuser);
                Assert.False(harness.CameraA.IsConnected || harness.MountA.IsConnected || harness.FocuserA.IsConnected);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ConnectingOnAnotherServer_WhenTheActiveDeviceCannotBeDisconnected_ReportsTheConflict()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                await harness.ConnectBothAsync();
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountA);
                Assert.True(harness.MountA.IsConnected);
                harness.Status.Sets.Clear();
                harness.Status.FailDisconnectOn = AddressA;

                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountB);

                Assert.DoesNotContain(harness.Status.Sets, set => set.Address == AddressB);
                Assert.False(harness.MountB.IsConnected);
                Assert.True(harness.MountB.OperationError || harness.MountA.OperationError);
                Assert.Contains("DeviceGroupConflict", harness.Notifications.Errors);
                Assert.Same(harness.MountA, harness.Vm.SelectedTelescopeMount);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DisconnectingOneServer_KeepsTheOtherServersDevicesMonitorAndSelection()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                await harness.ConnectBothAsync();
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.CameraA);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountB);
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.FocuserA);
                var monitorB = Assert.IsType<CancellationTokenSource>(harness.ServerB.MonitorCancellation);
                harness.Status.Sets.Clear();

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);

                Assert.False(harness.ServerA.IsConnected);
                Assert.True(harness.ServerB.IsConnected);
                Assert.Null(harness.ServerA.MonitorCancellation);
                Assert.Same(monitorB, harness.ServerB.MonitorCancellation);
                Assert.False(monitorB.IsCancellationRequested);
                Assert.Same(harness.CameraB, Assert.Single(harness.Vm.DeviceCameras));
                Assert.Same(harness.MountB, Assert.Single(harness.Vm.TelescopeMounts));
                Assert.Same(harness.FocuserB, Assert.Single(harness.Vm.Focusers));
                Assert.Null(harness.Vm.SelectedCamera);
                Assert.Null(harness.Vm.SelectedFocuser);
                Assert.Same(harness.MountB, harness.Vm.SelectedTelescopeMount);
                Assert.Same(harness.MountB, harness.Telescopes.Selected);
                Assert.True(harness.MountB.IsConnected);
                Assert.Equal([(AddressA, PortA)], harness.Servers.Disconnects.ToArray());
                Assert.Equal([(AddressA, PortA)], harness.Telescopes.Released.ToArray());
                Assert.Equal([(AddressA, PortA)], harness.Focusers.Released.ToArray());
                Assert.All(harness.Status.Sets, set => Assert.Equal(AddressA, set.Address));
                Assert.Contains(harness.Status.Sets, set => set.Kind == DeviceStatusKind.Camera && !set.Value);
                Assert.Contains(harness.Status.Sets, set => set.Kind == DeviceStatusKind.Focuser && !set.Value);
                Assert.False(harness.Vm.HasMultipleConnectedServers);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DisconnectingTheServerOfTheSelectedMount_ClearsTheSelectionAndReleasesOnlyThatServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                await harness.ConnectBothAsync();
                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.MountA);
                Assert.Same(harness.MountA, harness.Vm.SelectedTelescopeMount);

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);

                Assert.Null(harness.Vm.SelectedTelescopeMount);
                Assert.Null(harness.Telescopes.Selected);
                Assert.Same(harness.MountB, Assert.Single(harness.Vm.TelescopeMounts));
                Assert.Equal([(AddressA, PortA)], harness.Telescopes.Released.ToArray());
                Assert.True(harness.ServerB.IsConnected);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerButton_IsPerServerAndIgnoresReentrantPresses()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                harness.Servers.ConnectGates[(AddressA, PortA)] = gate;

                var first = harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);
                await WaitForAsync(() => harness.Servers.Connects.Count == 1);
                Assert.True(harness.ServerA.IsBusy);
                Assert.False(harness.ServerA.CanEdit);
                Assert.True(harness.Vm.ToggleServerConnectionCommand.CanExecute(harness.ServerA));

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(harness.Servers.Connects);
                Assert.False(harness.ServerA.IsConnected);

                Assert.False(harness.ServerB.IsBusy);
                Assert.True(harness.Vm.ToggleServerConnectionCommand.CanExecute(harness.ServerB));
                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerB).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(harness.ServerB.IsConnected);
                Assert.True(harness.ServerA.IsBusy);
                Assert.True(harness.Vm.IsServerConnected);

                gate.SetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(harness.ServerA.IsConnected);
                Assert.False(harness.ServerA.IsBusy);
                Assert.Equal([(AddressA, PortA), (AddressB, PortB)], harness.Servers.Connects.ToArray());
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DisconnectingAServer_StopsItsPlayingCameraBeforeDisconnecting_ButNotAnotherServersCamera()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                harness.Status.Seed(AddressA, PortA, DeviceStatusKind.Camera, 1, true);
                await harness.ConnectBothAsync();
                Assert.True(harness.CameraA.IsConnected);
                harness.Vm.SelectedCamera = harness.CameraA;
                await harness.CameraService.Play(harness.CameraA);
                harness.Vm.IsPlaying = true;

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerB);

                Assert.Empty(harness.CameraControl.Stopped);
                Assert.True(harness.CameraA.IsPlaying);
                Assert.Same(harness.CameraA, harness.Vm.SelectedCamera);
                Assert.True(harness.ServerA.IsConnected);

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);

                Assert.Equal(FrameLifecycleTests.FakeControl.SourceOf(harness.CameraA), Assert.Single(harness.CameraControl.Stopped));
                Assert.Equal([0, 1], harness.Servers.StopsSeenAtDisconnect.ToArray());
                Assert.Contains(harness.Status.Sets, set => set.Address == AddressA && set.Kind == DeviceStatusKind.Camera && !set.Value);
                Assert.Null(harness.Vm.SelectedCamera);
                Assert.Empty(harness.Vm.DeviceCameras);
                Assert.False(harness.ServerA.IsConnected);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MixedSources_ScreenCaptureAndDeviceCamerasOfTwoServers_DoNotMixIdentityOrSelection()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            var screen = new Camera { Name = "Screen", ProviderId = Camera.ScreenCaptureProvider, ConnectionStatus = false };
            try
            {
                harness.Vm.CameraList.Insert(0, screen);
                await harness.ConnectBothAsync();
                Assert.Equal(3, harness.Vm.CameraList.Count);
                Assert.False(screen.IsOnServer(AddressA, PortA));
                Assert.False(screen.HasServer);

                harness.Vm.SelectedCamera = screen;
                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);
                Assert.Same(screen, harness.Vm.SelectedCamera);
                Assert.Equal([screen, harness.CameraB], harness.Vm.CameraList.ToArray());

                await harness.Vm.ConnectDeviceCommand.ExecuteAsync(harness.CameraB);
                Assert.Same(harness.CameraB, harness.Vm.SelectedCamera);
                Assert.False(screen.IsConnected);

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);
                Assert.Same(harness.CameraB, harness.Vm.SelectedCamera);
                Assert.True(harness.ServerA.IsConnected);
                Assert.Equal(3, harness.Vm.CameraList.Count);

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerB);
                Assert.Null(harness.Vm.SelectedCamera);
                Assert.Same(screen, harness.Vm.CameraList.Single(camera => camera.IsScreenCapture));
                Assert.Equal([AddressA, AddressB], harness.Servers.Disconnects.Select(server => server.Address).ToArray());
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EditingAServerAddressOrPort_UpdatesTheSettingsServerList()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var saved = (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort);
            var harness = new Harness();
            try
            {
                harness.ServerA.Address = "edited.test";
                harness.ServerA.Port = 5555;
                harness.ServerB.Address = "edited-b.test";

                Assert.Equal([("edited.test", 5555), ("edited-b.test", PortB)], settings.GetDeviceServers().Select(server => (server.Address, server.Port)).ToArray());
            }
            finally
            {
                harness.Dispose();
                (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort) = saved;
            }
            return Task.FromResult(true);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerList_RejectsDuplicatesCaseInsensitivelyAndKeepsConnectedServersFromBeingRemoved()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var harness = new Harness();
            try
            {
                Assert.False(harness.Vm.TryAddServer("A.TEST", PortA));
                Assert.Contains("DuplicateServer", harness.Notifications.Errors);
                Assert.Equal(2, harness.Vm.DeviceServers.Count);
                Assert.True(harness.Vm.TryAddServer("a.test", PortA + 1));
                Assert.Equal(3, harness.Vm.DeviceServers.Count);

                harness.Vm.AddServerCommand.Execute(null);
                harness.Vm.AddServerCommand.Execute(null);
                Assert.Equal(["127.0.0.1:11111", "127.0.0.1:11112"], harness.Vm.DeviceServers.Skip(3).Select(server => $"{server.Address}:{server.Port}").ToArray());

                harness.ServerB.Address = "A.test";
                harness.ServerB.Port = PortA;
                harness.Notifications.Errors.Clear();
                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerB);
                Assert.Contains("DuplicateServer", harness.Notifications.Errors);
                Assert.False(harness.ServerB.IsConnected);
                Assert.Empty(harness.Servers.Connects);
                harness.ServerB.Address = AddressB;
                harness.ServerB.Port = PortB;

                await harness.Vm.ToggleServerConnectionCommand.ExecuteAsync(harness.ServerA);
                var count = harness.Vm.DeviceServers.Count;
                harness.Vm.RemoveServerCommand.Execute(harness.ServerA);
                Assert.Equal(count, harness.Vm.DeviceServers.Count);
                harness.Vm.RemoveServerCommand.Execute(harness.ServerB);
                Assert.Equal(count - 1, harness.Vm.DeviceServers.Count);
                Assert.DoesNotContain(harness.ServerB, harness.Vm.DeviceServers);
            }
            finally
            {
                harness.Dispose();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ServerList_IsBuiltFromSettingsAndMigratedFromTheSingleServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var saved = (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort);
            StreamViewModel? single = null;
            StreamViewModel? list = null;
            try
            {
                settings.DeviceServers = null;
                settings.DeviceServerAddress = "legacy.test";
                settings.DeviceServerPort = 4321;
                single = new StreamViewModel(new CameraCommandLifecycleTests.Notifications());
                var migrated = Assert.Single(single.DeviceServers);
                Assert.Equal(("legacy.test", 4321), (migrated.Address, migrated.Port));

                settings.SetDeviceServers([new DeviceServerSetting(AddressA, PortA), new DeviceServerSetting("A.TEST", PortA), new DeviceServerSetting(AddressB, PortB)]);
                list = new StreamViewModel(new CameraCommandLifecycleTests.Notifications());
                Assert.Equal([(AddressA, PortA), (AddressB, PortB)], list.DeviceServers.Select(server => (server.Address, server.Port)).ToArray());
            }
            finally
            {
                (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort) = saved;
                if (single is not null) WeakReferenceMessenger.Default.UnregisterAll(single);
                if (list is not null) WeakReferenceMessenger.Default.UnregisterAll(list);
            }
            return Task.FromResult(true);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsFile_WithoutServerList_YieldsTheSingleLegacyServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var legacy = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>("""{"deviceServerAddress":"legacy.test","deviceServerPort":4321}"""));
            var server = Assert.Single(legacy.GetDeviceServers());
            Assert.Equal(("legacy.test", 4321), (server.Address, server.Port));

            var listed = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>(
                """{"deviceServerAddress":"legacy.test","deviceServerPort":4321,"deviceServers":[{"Address":"a.test","Port":1111},{"Address":"b.test","Port":2222}]}"""));
            Assert.Equal([("a.test", 1111), ("b.test", 2222)], listed.GetDeviceServers().Select(item => (item.Address, item.Port)).ToArray());

            var empty = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>("""{"deviceServers":[]}"""));
            Assert.Empty(empty.GetDeviceServers());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SettingsServerList_RoundTripsAndMirrorsTheFirstServerAddress()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = new SettingsViewModel();
            settings.SetDeviceServers([new DeviceServerSetting(AddressB, PortB), new DeviceServerSetting(AddressA, PortA)]);

            var restored = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>(AppService.Serialize(settings)));

            Assert.Equal([(AddressB, PortB), (AddressA, PortA)], restored.GetDeviceServers().Select(item => (item.Address, item.Port)).ToArray());
            Assert.Equal((AddressB, PortB), (restored.DeviceServerAddress, restored.DeviceServerPort));
        }, CancellationToken.None);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(10);
        }
    }

    private sealed class Harness
    {
        private readonly SettingsViewModel settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
        private readonly (List<DeviceServerSetting>? Servers, string Address, int Port) savedSettings;

        public Harness()
        {
            savedSettings = (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort);
            CameraControl = new FrameLifecycleTests.FakeControl();
            CameraService = new CameraService(CameraControl);
            Servers = new MultiCameraControl(CameraControl);
            Vm = TestViewModel.Create(Notifications, Telescopes, Status, CameraService, Focusers, Servers);
            Vm.DeviceServers.Clear();
            foreach (var camera in Vm.CameraList.Where(camera => camera.IsScreenCapture).ToArray())
            {
                Vm.CameraList.Remove(camera);
            }
            ServerA = new DeviceServerItem(AddressA, PortA);
            ServerB = new DeviceServerItem(AddressB, PortB);
            Vm.DeviceServers.Add(ServerA);
            Vm.DeviceServers.Add(ServerB);

            CameraA = Servers.Add(AddressA, PortA, NewCamera(AddressA, PortA));
            CameraB = Servers.Add(AddressB, PortB, NewCamera(AddressB, PortB));
            MountA = Telescopes.Add(AddressA, PortA, new TelescopeMount { Name = "Mount", DeviceNumber = 1, UniqueId = "mount-uid" });
            MountB = Telescopes.Add(AddressB, PortB, new TelescopeMount { Name = "Mount", DeviceNumber = 1, UniqueId = "mount-uid" });
            FocuserA = Focusers.Add(AddressA, PortA, new Focuser { Name = "Focuser", DeviceNumber = 1, UniqueId = "focuser-uid" });
            FocuserB = Focusers.Add(AddressB, PortB, new Focuser { Name = "Focuser", DeviceNumber = 1, UniqueId = "focuser-uid" });
        }

        public CameraCommandLifecycleTests.Notifications Notifications { get; } = new();
        public MultiStatus Status { get; } = new();
        public MultiTelescopes Telescopes { get; } = new();
        public MultiFocusers Focusers { get; } = new();
        public FrameLifecycleTests.FakeControl CameraControl { get; }
        public CameraService CameraService { get; }
        public MultiCameraControl Servers { get; }
        public StreamViewModel Vm { get; }
        public DeviceServerItem ServerA { get; }
        public DeviceServerItem ServerB { get; }
        public Camera CameraA { get; }
        public Camera CameraB { get; }
        public TelescopeMount MountA { get; }
        public TelescopeMount MountB { get; }
        public Focuser FocuserA { get; }
        public Focuser FocuserB { get; }

        public async Task ConnectBothAsync()
        {
            await Vm.ToggleServerConnectionCommand.ExecuteAsync(ServerA);
            await Vm.ToggleServerConnectionCommand.ExecuteAsync(ServerB);
            Assert.True(ServerA.IsConnected && ServerB.IsConnected);
            await WaitForAsync(() => new DiscoveredDevice[] { CameraA, CameraB, MountA, MountB, FocuserA, FocuserB }.All(device => device.ConnectionStatus is not null));
        }

        public void Dispose()
        {
            ServerA.IsConnected = false;
            ServerB.IsConnected = false;
            WeakReferenceMessenger.Default.UnregisterAll(Vm);
            WeakReferenceMessenger.Default.UnregisterAll(CameraService);
            (settings.DeviceServers, settings.DeviceServerAddress, settings.DeviceServerPort) = savedSettings;
        }

        private static Camera NewCamera(string address, int port) =>
            new() { Name = "Camera", DeviceNumber = 1, AlpacaUniqueId = "camera-uid", ServerAddress = address, ServerPort = port };
    }

    // Every device the fake status service has not been told about reads as disconnected.
    private sealed class MultiStatus : IDeviceStatusService
    {
        private readonly ConcurrentDictionary<(string, int, DeviceStatusKind, int), bool> state = new();
        public ConcurrentQueue<(string Address, int Port, DeviceStatusKind Kind, int Number, bool Value)> Sets { get; } = new();
        public ConcurrentQueue<(string Address, int Port, DeviceStatusKind Kind, int Number)> Reads { get; } = new();
        public string? FailDisconnectOn { get; set; }

        public void Seed(string address, int port, DeviceStatusKind kind, int number, bool value) => state[(address, port, kind, number)] = value;

        public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
        {
            Sets.Enqueue((address, port, kind, number, connected));
            if (!connected && address == FailDisconnectOn) throw new DeviceStatusException("Disconnect failed");
            state[(address, port, kind, number)] = connected;
            return Task.CompletedTask;
        }

        public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
        {
            Reads.Enqueue((address, port, kind, number));
            return Task.FromResult(state.GetValueOrDefault((address, port, kind, number)));
        }

        public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) => Task.FromResult(false);
    }

    private sealed class MultiCameraControl(FrameLifecycleTests.FakeControl stopper) : IAlpacaServerService
    {
        private readonly Dictionary<(string, int), List<Camera>> cameras = new();
        public Dictionary<(string, int), TaskCompletionSource> ConnectGates { get; } = new();
        public List<(string Address, int Port)> Connects { get; } = [];
        public List<(string Address, int Port)> Disconnects { get; } = [];
        public List<int> StopsSeenAtDisconnect { get; } = [];

        public Camera Add(string address, int port, Camera camera)
        {
            if (!cameras.TryGetValue((address, port), out var list)) cameras[(address, port)] = list = [];
            list.Add(camera);
            return camera;
        }

        public async Task<List<Camera>> ConnectAsync(string address, int port)
        {
            Connects.Add((address, port));
            if (ConnectGates.TryGetValue((address, port), out var gate)) await gate.Task;
            return cameras.GetValueOrDefault((address, port))?.ToList() ?? [];
        }

        public Task DisconnectAsync(string address, int port)
        {
            Disconnects.Add((address, port));
            StopsSeenAtDisconnect.Add(stopper.Stops);
            return Task.CompletedTask;
        }
    }

    private sealed class MultiTelescopes : ITelescopeControlService
    {
        private readonly Dictionary<(string, int), List<TelescopeMount>> mounts = new();
        public TelescopeMount? Selected { get; private set; }
        public List<(string Address, int Port)> Released { get; } = [];

        public TelescopeMount Add(string address, int port, TelescopeMount mount)
        {
            mount.ServerAddress = address;
            mount.ServerPort = port;
            if (!mounts.TryGetValue((address, port), out var list)) mounts[(address, port)] = list = [];
            list.Add(mount);
            return mount;
        }

        public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) =>
            Task.FromResult(mounts.GetValueOrDefault((address, port))?.ToList() ?? []);
        public void SelectMount(TelescopeMount mount) => Selected = mount;
        public void ClearSelectedMount() => Selected = null;

        public Task ReleaseServerAsync(string address, int port)
        {
            Released.Add((address, port));
            if (Selected?.IsOnServer(address, port) is true) Selected = null;
            return Task.CompletedTask;
        }

        public Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token) => Task.CompletedTask;
        public Task StopMotion() => Task.CompletedTask;
        public Task<bool> GetTrackingAsync() => Task.FromResult(false);
        public Task SetTrackingAsync(bool tracking) => Task.CompletedTask;
        public Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync() => Task.FromResult<(double?, double?)>((null, null));
        public Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync() => Task.FromResult<(double?, double?)>((null, null));
        public Task<bool> GetParkedAsync() => Task.FromResult(false);
        public Task ParkAsync() => Task.CompletedTask;
        public Task UnparkAsync() => Task.CompletedTask;
    }

    private sealed class MultiFocusers : IFocuserControlService
    {
        private readonly Dictionary<(string, int), List<Focuser>> focusers = new();
        public Focuser? Selected { get; private set; }
        public List<(string Address, int Port)> Released { get; } = [];

        public Focuser Add(string address, int port, Focuser focuser)
        {
            focuser.ServerAddress = address;
            focuser.ServerPort = port;
            if (!focusers.TryGetValue((address, port), out var list)) focusers[(address, port)] = list = [];
            list.Add(focuser);
            return focuser;
        }

        public Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) =>
            Task.FromResult(focusers.GetValueOrDefault((address, port))?.ToList() ?? []);

        public Task<int?> SelectFocuserAsync(Focuser focuser)
        {
            Selected = focuser;
            return Task.FromResult<int?>(100);
        }

        public void ClearSelectedFocuser() => Selected = null;

        public Task ReleaseServerAsync(string address, int port)
        {
            Released.Add((address, port));
            if (Selected?.IsOnServer(address, port) is true) Selected = null;
            return Task.CompletedTask;
        }

        public Task<int?> MoveByAsync(int steps) => Task.FromResult<int?>(100);
        public Task HaltAsync() => Task.CompletedTask;
    }
}
