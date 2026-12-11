using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;

namespace CollimationCircles.Tests;

public sealed class IndiProviderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Discovery_ReportsKindsConnectionStateAndSupportedCapabilities()
    {
        await using var server = new FakeIndiServer();
        await using var connection = await OpenAsync(server);
        var snapshot = await NextSnapshotAsync(connection, s => s.Length == 3);

        var camera = snapshot.Single(s => s.Name == "CCD Simulator");
        Assert.Equal(DeviceKind.Camera, camera.Kind);
        Assert.Equal(DeviceConnectionState.Disconnected, camera.Connection);
        Assert.Equal(CapabilitySupport.Unknown, camera.GetSupport(DeviceCapability.ImageCapture));

        var focuser = snapshot.Single(s => s.Name == "Focuser Simulator");
        Assert.Equal(DeviceKind.Focuser, focuser.Kind);
        Assert.Equal(CapabilitySupport.Supported, focuser.GetSupport(DeviceCapability.AbsoluteFocusMovement));
        Assert.Equal(CapabilitySupport.Unknown, focuser.GetSupport(DeviceCapability.HaltFocusMovement));

        var mixed = snapshot.Single(s => s.Name == "Mixed");
        Assert.Equal(DeviceKind.Unknown, mixed.Kind);
        Assert.Equal(DeviceConnectionState.Unknown, mixed.Connection);
    }

    [Fact]
    public async Task Connect_IsConfirmedByFreshObservationAndAppearsInSnapshots()
    {
        await using var server = new FakeIndiServer();
        var provider = new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        await using var connection = await provider.OpenConnectionAsync(server.Identity, CancellationToken.None);
        var snapshot = await NextSnapshotAsync(connection, s => s.Length == 3);
        var camera = snapshot.Single(s => s.Name == "CCD Simulator");

        Assert.True(new IndiDeviceStatusFeatureAdapter().TryCreate(connection, camera.Identity, out var feature));
        await feature!.Value.SetConnectionAsync(true, CancellationToken.None);

        Assert.True(await feature.Value.ReadConnectionAsync(CancellationToken.None));
        Assert.Contains("name=\"CONNECT\">On<", server.Received());

        await feature.Value.SetConnectionAsync(false, CancellationToken.None);
        Assert.False(await feature.Value.ReadConnectionAsync(CancellationToken.None));
    }

    [Fact]
    public async Task BusyProperty_IsReportedAsActivity_AndAlertAsError()
    {
        await using var server = new FakeIndiServer();
        await using var connection = await OpenAsync(server);
        var snapshot = await NextSnapshotAsync(connection, s => s.Length == 3);
        var camera = snapshot.Single(s => s.Name == "CCD Simulator");
        new IndiDeviceStatusFeatureAdapter().TryCreate(connection, camera.Identity, out var feature);
        await feature!.Value.SetConnectionAsync(true, CancellationToken.None);
        await feature.Value.ReadConnectionAsync(CancellationToken.None);
        Assert.False(await feature.Value.ReadActivityAsync(CancellationToken.None));

        await server.SendAsync("<setNumberVector device=\"CCD Simulator\" name=\"CCD_EXPOSURE\" state=\"Busy\"><oneNumber name=\"CCD_EXPOSURE_VALUE\">1</oneNumber></setNumberVector>");
        var busy = await NextSnapshotAsync(connection, s => s.Single(d => d.Name == "CCD Simulator").Activity == DeviceActivityState.Busy);
        Assert.Equal(CapabilitySupport.Supported, busy.Single(d => d.Name == "CCD Simulator").GetSupport(DeviceCapability.ImageCapture));
        Assert.True(await feature.Value.ReadActivityAsync(CancellationToken.None));

        await server.SendAsync("<setSwitchVector device=\"CCD Simulator\" name=\"CONNECTION\" state=\"Alert\"><oneSwitch name=\"CONNECT\">On</oneSwitch><oneSwitch name=\"DISCONNECT\">Off</oneSwitch></setSwitchVector>");
        var alert = await NextSnapshotAsync(connection, s => s.Single(d => d.Name == "CCD Simulator").HasError);
        Assert.True(alert.Single(d => d.Name == "CCD Simulator").HasError);
        await Assert.ThrowsAsync<DeviceStatusException>(() => feature.Value.ReadActivityAsync(CancellationToken.None));
    }

    [Fact]
    public async Task VanishingDeviceAndProperty_AreReflectedAndRejectedByTheFeature()
    {
        await using var server = new FakeIndiServer();
        await using var connection = await OpenAsync(server);
        var snapshot = await NextSnapshotAsync(connection, s => s.Length == 3);
        var focuser = snapshot.Single(s => s.Name == "Focuser Simulator");
        new IndiDeviceStatusFeatureAdapter().TryCreate(connection, focuser.Identity, out var feature);

        await server.SendAsync("<delProperty device=\"Focuser Simulator\" name=\"ABS_FOCUS_POSITION\"/>");
        var withoutProperty = await NextSnapshotAsync(connection, s => s.Single(d => d.Name == "Focuser Simulator").GetSupport(DeviceCapability.AbsoluteFocusMovement) != CapabilitySupport.Supported);
        Assert.Equal(CapabilitySupport.Unknown, withoutProperty.Single(d => d.Name == "Focuser Simulator").GetSupport(DeviceCapability.AbsoluteFocusMovement));

        await server.SendAsync("<delProperty device=\"Focuser Simulator\"/>");
        var withoutDevice = await NextSnapshotAsync(connection, s => s.All(d => d.Name != "Focuser Simulator"));
        Assert.Equal(2, withoutDevice.Length);
        await Assert.ThrowsAsync<DeviceStatusException>(() => feature!.Value.SetConnectionAsync(true, CancellationToken.None));
        Assert.False(new IndiDeviceStatusFeatureAdapter().TryCreate(connection, focuser.Identity, out _));
    }

    [Fact]
    public async Task DeviceWithoutConnectionProperty_HasNoStatusFeature()
    {
        await using var server = new FakeIndiServer();
        await using var connection = await OpenAsync(server);
        var snapshot = await NextSnapshotAsync(connection, s => s.Length == 3);
        var mixed = snapshot.Single(s => s.Name == "Mixed");

        Assert.False(new IndiDeviceStatusFeatureAdapter().TryCreate(connection, mixed.Identity, out var feature));
        Assert.Null(feature);
    }

    [Fact]
    public async Task LostConnection_FaultsDiscoveryInsteadOfReportingDisconnected()
    {
        await using var server = new FakeIndiServer();
        await using var connection = await OpenAsync(server);
        await NextSnapshotAsync(connection, s => s.Length == 3);

        server.DropClient();

        using var cts = new CancellationTokenSource(Timeout);
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var _ in connection.ReadChangesAsync(cts.Token)) { }
        });
    }

    [Fact]
    public async Task Provider_RejectsForeignOrMalformedConnectionIdentities()
    {
        var provider = new IndiDeviceProvider();
        await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenConnectionAsync(new ConnectionIdentity("alpaca", "http://localhost:11111/"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenConnectionAsync(new ConnectionIdentity(IndiDeviceProvider.Id, "indi://localhost/"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenConnectionAsync(new ConnectionIdentity(IndiDeviceProvider.Id, "tcp://localhost:7624/"), CancellationToken.None));
        Assert.Equal("indi://localhost:7624/", IndiDeviceProvider.Identity("localhost").ConnectionId);
    }

    private static async Task<IDeviceProviderConnection> OpenAsync(FakeIndiServer server) =>
        await new IndiDeviceProvider(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5))
            .OpenConnectionAsync(server.Identity, CancellationToken.None);

    private static async Task<System.Collections.Immutable.ImmutableArray<DeviceState>> NextSnapshotAsync(
        IDeviceProviderConnection connection, Func<System.Collections.Immutable.ImmutableArray<DeviceState>, bool> predicate)
    {
        using var cts = new CancellationTokenSource(Timeout);
        await foreach (var change in connection.ReadChangesAsync(cts.Token))
        {
            var snapshot = Assert.IsType<DeviceChange.Snapshot>(change);
            if (predicate(snapshot.States)) return snapshot.States;
        }

        throw new InvalidOperationException("Discovery ended.");
    }

    internal sealed class FakeIndiServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly StringBuilder received = new();
        private readonly Dictionary<string, bool> connected = new() { ["CCD Simulator"] = false };
        private readonly Task acceptTask;
        private TcpClient? client;

        public FakeIndiServer()
        {
            listener.Start();
            Identity = IndiDeviceProvider.Identity("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port);
            acceptTask = Task.Run(RunAsync);
        }

        public ConnectionIdentity Identity { get; }

        // The driver refuses to connect: it sends a message and an Alert update instead of the connected state.
        public bool FailConnect { get; set; }

        // The driver keeps the device connected: it ignores a disconnect, or answers it with an Alert and stays connected.
        public bool IgnoreDisconnect { get; set; }

        public bool AlertOnDisconnect { get; set; }

        public int FocusPosition { get; set; } = 5;

        // The focuser is already connected on the server when a client connects.
        public bool FocuserConnected { set => connected["Focuser Simulator"] = value; }

        // Number of queries that still report the focuser as busy after a move request.
        public int BusyQueries { get; set; }

        // Extra property definitions of the focuser, for example the relative position or the abort switch.
        public string FocuserExtras { get; set; } = "";

        // Property definition the CCD driver sends shortly after it reports connected, as real drivers do.
        public string? LateCameraDefinition { get; set; }

        private string FocusVector(string verb) =>
            $"<{verb}NumberVector device=\"Focuser Simulator\" name=\"ABS_FOCUS_POSITION\" state=\"{(BusyQueries > 0 ? "Busy" : "Idle")}\">" +
            (verb == "def"
                ? $"<defNumber name=\"FOCUS_ABSOLUTE_POSITION\" min=\"0\" max=\"100\">{FocusPosition}</defNumber>"
                : $"<oneNumber name=\"FOCUS_ABSOLUTE_POSITION\">{FocusPosition}</oneNumber>") +
            $"</{verb}NumberVector>";
        public string Received()
        {
            lock (received) return received.ToString();
        }

        public async Task SendAsync(string xml)
        {
            var current = client ?? throw new InvalidOperationException("No client.");
            await current.GetStream().WriteAsync(Encoding.UTF8.GetBytes(xml));
        }

        public void DropClient() => client?.Dispose();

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
            if (chunk.Contains("<getProperties version=\"1.7\" />") || chunk.Contains("<getProperties version=\"1.7\"/>"))
            {
                await SendAsync(
                    "<defTextVector device=\"CCD Simulator\" name=\"DRIVER_INFO\" state=\"Idle\"><defText name=\"DRIVER_INTERFACE\">2</defText></defTextVector>" +
                    ConnectionVector("CCD Simulator", false, "def") +
                    "<defTextVector device=\"Focuser Simulator\" name=\"DRIVER_INFO\" state=\"Idle\"><defText name=\"DRIVER_INTERFACE\">8</defText></defTextVector>" +
                    ConnectionVector("Focuser Simulator", connected.GetValueOrDefault("Focuser Simulator"), "def") +
                    FocusVector("def") + FocuserExtras +
                    "<defTextVector device=\"Mixed\" name=\"DRIVER_INFO\" state=\"Idle\"><defText name=\"DRIVER_INTERFACE\">3</defText></defTextVector>");
                return;
            }

            if (chunk.Contains("<newNumberVector") || chunk.Contains("name=\"ABS_FOCUS_POSITION\"") && chunk.Contains("<getProperties"))
            {
                foreach (Match move in Regex.Matches(chunk, "<newNumberVector[^>]*name=\"ABS_FOCUS_POSITION\"[^>]*>\\s*<oneNumber[^>]*>([^<]+)<"))
                {
                    BusyQueries = 2;
                    FocusPosition = (int)double.Parse(move.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                }
                if (chunk.Contains("<getProperties"))
                {
                    await SendAsync(FocusVector("def"));
                    if (BusyQueries > 0) BusyQueries--;
                }
                return;
            }

            if (chunk.Contains("name=\"FOCUS_ABORT_MOTION\"") && chunk.Contains("<newSwitchVector"))
            {
                BusyQueries = 0;
                return;
            }

            var match = Regex.Match(chunk, "<getProperties[^>]*device=\"([^\"]+)\"[^>]*name=\"CONNECTION\"");
            if (match.Success)
            {
                await SendAsync(ConnectionVector(match.Groups[1].Value, connected.GetValueOrDefault(match.Groups[1].Value), "def"));
                return;
            }

            match = Regex.Match(chunk, "<newSwitchVector[^>]*device=\"([^\"]+)\".*name=\"CONNECT\">(On|Off)<");
            if (match.Success)
            {
                var on = match.Groups[2].Value == "On";
                if (on && FailConnect)
                {
                    await SendAsync($"<message device=\"{match.Groups[1].Value}\" message=\"Serial port is busy\"/>" +
                        $"<setSwitchVector device=\"{match.Groups[1].Value}\" name=\"CONNECTION\" state=\"Alert\"><oneSwitch name=\"CONNECT\">Off</oneSwitch><oneSwitch name=\"DISCONNECT\">On</oneSwitch></setSwitchVector>");
                    return;
                }
                if (!on && IgnoreDisconnect) return;
                if (!on && AlertOnDisconnect)
                {
                    await SendAsync($"<message device=\"{match.Groups[1].Value}\" message=\"Device is busy\"/>" +
                        $"<setSwitchVector device=\"{match.Groups[1].Value}\" name=\"CONNECTION\" state=\"Alert\"><oneSwitch name=\"CONNECT\">On</oneSwitch><oneSwitch name=\"DISCONNECT\">Off</oneSwitch></setSwitchVector>");
                    return;
                }
                connected[match.Groups[1].Value] = on;
                await SendAsync(ConnectionVector(match.Groups[1].Value, on, "set"));
                if (on && LateCameraDefinition is { } late && match.Groups[1].Value == "CCD Simulator")
                {
                    await Task.Delay(60);
                    await SendAsync(late);
                }
            }
        }

        private static string ConnectionVector(string device, bool on, string verb) =>
            $"<{verb}SwitchVector device=\"{device}\" name=\"CONNECTION\" state=\"Ok\">" +
            $"<{(verb == "def" ? "defSwitch" : "oneSwitch")} name=\"CONNECT\">{(on ? "On" : "Off")}</{(verb == "def" ? "defSwitch" : "oneSwitch")}>" +
            $"<{(verb == "def" ? "defSwitch" : "oneSwitch")} name=\"DISCONNECT\">{(on ? "Off" : "On")}</{(verb == "def" ? "defSwitch" : "oneSwitch")}>" +
            $"</{verb}SwitchVector>";

        public async ValueTask DisposeAsync()
        {
            client?.Dispose();
            listener.Stop();
            await acceptTask;
        }
    }
}
