using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace CollimationCircles.Tests;

public sealed class IndiMountTests
{
    private const string MountName = "EQMod Mount";

    private static readonly DeviceFeatureRegistry<IMountStateFeature> StateRegistry = new([new IndiMountStateFeatureAdapter()]);
    private static readonly DeviceFeatureRegistry<IMountInfoFeature> InfoRegistry = new([new IndiMountInfoFeatureAdapter()]);
    private static readonly DeviceFeatureRegistry<IMountMotionCommands> MotionRegistry = new([new IndiMountMotionFeatureAdapter()]);

    private static IndiDeviceProvider CreateProvider() => new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));

    private static async Task<IDeviceProviderConnection> OpenAsync(FakeMountServer server) =>
        await CreateProvider().OpenConnectionAsync(server.Identity, CancellationToken.None);

    private static IndiServerService CreateService() => new(new DeviceProviderRegistry([CreateProvider()]));

    private static IndiTelescopeControlService CreateMountService(IIndiServerService servers) =>
        new(servers, StateRegistry, InfoRegistry, MotionRegistry);

    private static async Task<DeviceIdentity> MountAsync(IDeviceProviderConnection connection)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var change in connection.ReadChangesAsync(cts.Token))
        {
            var snapshot = Assert.IsType<DeviceChange.Snapshot>(change);
            if (snapshot.States.Any(s => s.Name == MountName)) return snapshot.States.Single(s => s.Name == MountName).Identity;
        }

        throw new InvalidOperationException("Discovery ended.");
    }

    private static TelescopeMount NewMount(int port) =>
        new() { Name = MountName, UniqueId = MountName, ServerAddress = "127.0.0.1", ServerPort = port, ProviderId = AlpacaServerSetting.IndiProvider };

    [Fact]
    public async Task StateAndInfoFeatures_ReadAndChangeTheMount_AndAreOnlyOfferedForMounts()
    {
        await using var server = new FakeMountServer();
        await using var connection = await OpenAsync(server);
        var mount = await MountAsync(connection);

        Assert.True(StateRegistry.TryCreate(connection, mount, out var state));
        Assert.True(InfoRegistry.TryCreate(connection, mount, out var info));
        Assert.False(StateRegistry.TryCreate(connection, new DeviceIdentity(connection.Connection, "Unknown"), out _));

        Assert.False(await state!.Value.ReadTrackingAsync(CancellationToken.None));
        await state.Value.SetTrackingAsync(true, CancellationToken.None);
        Assert.True(await state.Value.ReadTrackingAsync(CancellationToken.None));

        Assert.False(await state.Value.ReadParkedAsync(CancellationToken.None));
        await state.Value.ParkAsync(CancellationToken.None);
        Assert.True(await state.Value.ReadParkedAsync(CancellationToken.None));
        await state.Value.UnparkAsync(CancellationToken.None);
        Assert.False(await state.Value.ReadParkedAsync(CancellationToken.None));

        var optics = await info!.Value.ReadOpticsAsync(CancellationToken.None);
        Assert.Equal(1000, optics.FocalLengthMm);
        Assert.Equal(200, optics.ApertureMm);
        var coordinates = await info.Value.ReadCoordinatesAsync(CancellationToken.None);
        Assert.Equal(5.5, coordinates.RightAscensionHours);
        Assert.Equal(45.25, coordinates.DeclinationDegrees);
    }

    [Fact]
    public async Task StateAndInfoFeatures_MissingProperties_ReadAsUnknown_AndRefuseChanges()
    {
        await using var server = new FakeMountServer("TELESCOPE_TRACK_STATE", "TELESCOPE_PARK", "TELESCOPE_INFO", "EQUATORIAL_EOD_COORD");
        await using var connection = await OpenAsync(server);
        var mount = await MountAsync(connection);
        Assert.True(StateRegistry.TryCreate(connection, mount, out var state));
        Assert.True(InfoRegistry.TryCreate(connection, mount, out var info));

        Assert.False(await state!.Value.ReadTrackingAsync(CancellationToken.None));
        Assert.False(await state.Value.ReadParkedAsync(CancellationToken.None));
        await Assert.ThrowsAsync<DeviceStatusException>(() => state.Value.SetTrackingAsync(true, CancellationToken.None));
        await Assert.ThrowsAsync<DeviceStatusException>(() => state.Value.ParkAsync(CancellationToken.None));
        var optics = await info!.Value.ReadOpticsAsync(CancellationToken.None);
        Assert.Null(optics.FocalLengthMm);
        Assert.Null(optics.ApertureMm);
        var coordinates = await info.Value.ReadCoordinatesAsync(CancellationToken.None);
        Assert.Null(coordinates.RightAscensionHours);
        Assert.Null(coordinates.DeclinationDegrees);
    }

    [Fact]
    public async Task MotionFeature_StartsMapsTheSlewRate_AndStopsBothAxes()
    {
        await using var server = new FakeMountServer();
        await using var connection = await OpenAsync(server);
        var mount = await MountAsync(connection);
        Assert.True(MotionRegistry.TryCreate(connection, mount, out var motion));

        var catalog = await motion!.Value.GetMotionRatesAsync(CancellationToken.None);
        Assert.Equal(TelescopeSpeedScale.Multipliers.Length, catalog.Rates.Length);
        var fastest = catalog.Rates[^1].Id;

        Assert.Equal(MountManualMotionObservation.Stopped, await motion.Value.ObserveManualMotionAsync(CancellationToken.None));
        var dispatch = await motion.Value.RequestStartAsync(catalog.CreateRequest(MountNorthSouthDirection.North, MountEastWestDirection.East, fastest), CancellationToken.None);

        Assert.Equal(DeviceCommandDispatch.Accepted, dispatch);
        Assert.Equal(MountManualMotionObservation.Moving, await motion.Value.ObserveManualMotionAsync(CancellationToken.None));
        await server.WaitForElementAsync("TELESCOPE_MOTION_NS", "MOTION_NORTH");
        await server.WaitForElementAsync("TELESCOPE_MOTION_WE", "MOTION_EAST");
        await server.WaitForElementAsync("TELESCOPE_SLEW_RATE", "SLEW_MAX");

        Assert.Equal(DeviceCommandDispatch.Accepted, await motion.Value.RequestStopAsync(CancellationToken.None));
        Assert.Equal(MountManualMotionObservation.Stopped, await motion.Value.ObserveManualMotionAsync(CancellationToken.None));

        await motion.Value.RequestStartAsync(catalog.CreateRequest(MountNorthSouthDirection.South, MountEastWestDirection.None, catalog.Rates[0].Id), CancellationToken.None);
        await server.WaitForElementAsync("TELESCOPE_MOTION_NS", "MOTION_SOUTH");
        await server.WaitForElementAsync("TELESCOPE_SLEW_RATE", "SLEW_GUIDE");
    }

    [Fact]
    public async Task MotionFeature_RefusesStaleRevisionsAndMissingAxes_WithoutSendingAnything()
    {
        await using var server = new FakeMountServer("TELESCOPE_MOTION_NS");
        await using var connection = await OpenAsync(server);
        var mount = await MountAsync(connection);
        Assert.True(MotionRegistry.TryCreate(connection, mount, out var motion));
        var catalog = await motion!.Value.GetMotionRatesAsync(CancellationToken.None);

        var stale = new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, catalog.Rates[0].Id, catalog.Revision + 1);
        Assert.Equal(DeviceCommandDispatch.Rejected, await motion.Value.RequestStartAsync(stale, CancellationToken.None));
        var noAxis = catalog.CreateRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, catalog.Rates[0].Id);
        Assert.Equal(DeviceCommandDispatch.NotSent, await motion.Value.RequestStartAsync(noAxis, CancellationToken.None));
        Assert.DoesNotContain("newSwitchVector", server.Received());
        Assert.Equal(DeviceCommandDispatch.NotSent, await motion.Value.RequestStartAsync(noAxis, new CancellationToken(true)));
    }

    [Fact]
    public async Task ControlService_SelectsAMount_MovesIt_AndReadsItsState()
    {
        await using var server = new FakeMountServer();
        var servers = CreateService();
        var port = server.Port;
        await servers.ConnectAsync("127.0.0.1", port, _ => { }, () => { }, CancellationToken.None);
        var service = CreateMountService(servers);

        service.SelectMount(NewMount(port));
        await service.SetTrackingAsync(true);
        Assert.True(await service.GetTrackingAsync());
        Assert.Equal((1000d, 200d), await service.GetOpticsAsync());
        Assert.Equal((5.5, 45.25), await service.GetCoordinatesAsync());

        await service.StartMotion(TelescopeDirection.Up, TelescopeSpeedScale.ToDegreesPerSecond(8), CancellationToken.None);
        await server.WaitForElementAsync("TELESCOPE_MOTION_NS", "MOTION_NORTH");
        await service.StopMotion();
        await server.WaitForElementAsync("TELESCOPE_MOTION_NS", null);

        await service.ReleaseServerAsync("127.0.0.1", port);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetTrackingAsync());
        await servers.DisconnectAsync("127.0.0.1", port);
    }

    [Fact]
    public async Task ControlService_RequiresAnOpenServerAndASelection()
    {
        var servers = CreateService();
        var service = CreateMountService(servers);

        Assert.Throws<InvalidOperationException>(() => service.SelectMount(NewMount(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetTrackingAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopMotion());
        await Assert.ThrowsAsync<NotSupportedException>(() => service.DiscoverMountsAsync("127.0.0.1", 1));
    }

    [Fact]
    public async Task RoutedService_SendsMountOperationsToTheProviderOfTheSelection()
    {
        await using var server = new FakeMountServer();
        var servers = CreateService();
        await servers.ConnectAsync("127.0.0.1", server.Port, _ => { }, () => { }, CancellationToken.None);
        var routed = new RoutedTelescopeControlService(new UnselectedTelescopeControl(), CreateMountService(servers));

        routed.SelectMount(NewMount(server.Port));
        await routed.SetTrackingAsync(true);

        Assert.True(await routed.GetTrackingAsync());
        await servers.DisconnectAsync("127.0.0.1", server.Port);
    }

    [Fact]
    public async Task ViewModel_SelectsAConnectedIndiMount_MovesAndStopsIt_AndReleasesItWithTheServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new FakeMountServer();
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(),
                new RoutedTelescopeControlService(new UnselectedTelescopeControl(), CreateMountService(servers)),
                new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()),
                new CameraService(new FrameLifecycleTests.FakeControl()),
                Ioc.Default.GetRequiredService<IFocuserControlService>(), null, servers);
            viewModel.AddServerCommand.Execute(AlpacaServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = server.Port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            var mount = Assert.Single(viewModel.TelescopeMounts);

            // The server reports the mount as connected, so it becomes the active one without a manual connect.
            for (var i = 0; i < 100 && !(viewModel.CanControlTelescope && !viewModel.IsTelescopeBusy); i++) await Task.Delay(50);
            Assert.Same(mount, viewModel.SelectedTelescopeMount);
            Assert.True(viewModel.CanControlTelescope);

            await viewModel.StartTelescopeMotionCommand.ExecuteAsync(TelescopeDirection.Up);
            Assert.True(viewModel.IsTelescopeMoving);
            Assert.False(mount.OperationError);
            await server.WaitForElementAsync("TELESCOPE_MOTION_NS", "MOTION_NORTH");

            await viewModel.StopTelescopeMotionCommand.ExecuteAsync(null);
            Assert.False(viewModel.IsTelescopeMoving);
            await server.WaitForElementAsync("TELESCOPE_MOTION_NS", null);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.False(added.IsConnected);
            Assert.Null(viewModel.SelectedTelescopeMount);
            Assert.Empty(viewModel.TelescopeMounts);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_FollowsTheParkedStateTheMountReportsAfterSelection()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new FakeMountServer();
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(),
                new RoutedTelescopeControlService(new UnselectedTelescopeControl(), CreateMountService(servers)),
                new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()),
                new CameraService(new FrameLifecycleTests.FakeControl()),
                Ioc.Default.GetRequiredService<IFocuserControlService>(), null, servers);
            viewModel.AddServerCommand.Execute(AlpacaServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = server.Port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            for (var i = 0; i < 100 && !(viewModel.CanControlTelescope && !viewModel.IsTelescopeBusy); i++) await Task.Delay(50);
            Assert.False(viewModel.TelescopeParked);

            // The driver finishes initializing after the first read and reports the mount as parked.
            server.SetParked(true);
            for (var i = 0; i < 200 && !viewModel.TelescopeParked; i++) await Task.Delay(50);
            Assert.True(viewModel.TelescopeParked);
            Assert.False(viewModel.CanHoldTelescopeDirection);
            Assert.DoesNotContain("name=\"PARK\">On", server.Received());

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    // A telescope with the usual INDI mount properties; properties named in the constructor are left out.
    private sealed class FakeMountServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly StringBuilder received = new();
        private readonly Dictionary<string, (string Kind, Dictionary<string, string> Values)> properties = new();
        private readonly Task acceptTask;
        private bool connected = true;
        private TcpClient? client;

        public FakeMountServer(params string[] omitted)
        {
            Add("TELESCOPE_TRACK_STATE", "Switch", ("TRACK_ON", "Off"), ("TRACK_OFF", "On"));
            Add("TELESCOPE_PARK", "Switch", ("PARK", "Off"), ("UNPARK", "On"));
            Add("TELESCOPE_INFO", "Number", ("TELESCOPE_APERTURE", "200"), ("TELESCOPE_FOCAL_LENGTH", "1000"));
            Add("EQUATORIAL_EOD_COORD", "Number", ("RA", "5.5"), ("DEC", "45.25"));
            Add("TELESCOPE_MOTION_NS", "Switch", ("MOTION_NORTH", "Off"), ("MOTION_SOUTH", "Off"));
            Add("TELESCOPE_MOTION_WE", "Switch", ("MOTION_WEST", "Off"), ("MOTION_EAST", "Off"));
            Add("TELESCOPE_SLEW_RATE", "Switch", ("SLEW_GUIDE", "On"), ("SLEW_CENTERING", "Off"), ("SLEW_FIND", "Off"), ("SLEW_MAX", "Off"));
            foreach (var name in omitted) properties.Remove(name);

            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Identity = IndiDeviceProvider.Identity("127.0.0.1", Port);
            acceptTask = Task.Run(RunAsync);
        }

        public int Port { get; }

        public ConnectionIdentity Identity { get; }

        public string Received()
        {
            lock (received) return received.ToString();
        }

        public void SetParked(bool parked)
        {
            lock (properties) properties["TELESCOPE_PARK"] = ("Switch", new Dictionary<string, string> { ["PARK"] = parked ? "On" : "Off", ["UNPARK"] = parked ? "Off" : "On" });
        }

        public string? OnElement(string property)
        {
            lock (properties) return properties[property].Values.FirstOrDefault(pair => pair.Value == "On").Key;
        }

        public async Task WaitForElementAsync(string property, string? expected)
        {
            for (var i = 0; i < 100 && OnElement(property) != expected; i++) await Task.Delay(20);
            Assert.Equal(expected, OnElement(property));
        }

        private void Add(string name, string kind, params (string Name, string Value)[] values) =>
            properties[name] = (kind, values.ToDictionary(v => v.Name, v => v.Value));

        private async Task SendAsync(string xml) => await client!.GetStream().WriteAsync(Encoding.UTF8.GetBytes(xml));

        private async Task RunAsync()
        {
            try
            {
                client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[4096];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer);
                    if (read == 0) break;
                    var chunk = Encoding.UTF8.GetString(buffer, 0, read);
                    lock (received) received.Append(chunk);
                    await RespondAsync(chunk);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { }
        }

        private async Task RespondAsync(string chunk)
        {
            foreach (Match request in Regex.Matches(chunk, "<getProperties[^>]*/>|<newSwitchVector.*?</newSwitchVector>", RegexOptions.Singleline))
            {
                if (request.Value.StartsWith("<getProperties", StringComparison.Ordinal))
                {
                    var name = Regex.Match(request.Value, "name=\"([^\"]+)\"");
                    if (!name.Success)
                    {
                        await SendAsync($"<defTextVector device=\"{MountName}\" name=\"DRIVER_INFO\" state=\"Idle\"><defText name=\"DRIVER_INTERFACE\">1</defText></defTextVector>" +
                            Definition("CONNECTION") + string.Concat(properties.Keys.Select(Definition)));
                    }
                    else
                    {
                        await SendAsync(Definition(name.Groups[1].Value));
                    }
                    continue;
                }

                var property = Regex.Match(request.Value, "name=\"([^\"]+)\"").Groups[1].Value;
                foreach (Match element in Regex.Matches(request.Value, "<oneSwitch name=\"([^\"]+)\">(On|Off)</oneSwitch>"))
                {
                    var (element1, value) = (element.Groups[1].Value, element.Groups[2].Value);
                    if (property == "CONNECTION")
                    {
                        if (element1 == "CONNECT") connected = value == "On";
                    }
                    else
                    {
                        lock (properties)
                        {
                            var values = properties[property].Values;
                            // One-of-many rule for the slew rate and the track/park switches.
                            if (value == "On" && (property is "TELESCOPE_SLEW_RATE" or "TELESCOPE_TRACK_STATE" or "TELESCOPE_PARK"))
                                foreach (var other in values.Keys.ToArray()) values[other] = "Off";
                            values[element1] = value;
                        }
                    }
                }
                if (property == "CONNECTION") await SendAsync(Definition("CONNECTION"));
            }
        }

        private string Definition(string name)
        {
            lock (properties)
            {
                if (name == "CONNECTION")
                    return $"<defSwitchVector device=\"{MountName}\" name=\"CONNECTION\" state=\"Ok\"><defSwitch name=\"CONNECT\">{(connected ? "On" : "Off")}</defSwitch><defSwitch name=\"DISCONNECT\">{(connected ? "Off" : "On")}</defSwitch></defSwitchVector>";
                if (!properties.TryGetValue(name, out var property)) return string.Empty;
                var body = string.Concat(property.Values.Select(pair => property.Kind == "Switch"
                    ? $"<defSwitch name=\"{pair.Key}\">{pair.Value}</defSwitch>"
                    : $"<defNumber name=\"{pair.Key}\" min=\"0\" max=\"100000\">{pair.Value}</defNumber>"));
                return $"<def{property.Kind}Vector device=\"{MountName}\" name=\"{name}\" state=\"Idle\">{body}</def{property.Kind}Vector>";
            }
        }

        public async ValueTask DisposeAsync()
        {
            client?.Dispose();
            listener.Stop();
            await acceptTask;
        }
    }
}
