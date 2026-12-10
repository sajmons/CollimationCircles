using CollimationCircles.Devices;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace CollimationCircles.Tests;

public sealed class IndiCameraTests
{
    private static IndiDeviceProvider CreateProvider() => new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));

    private static IndiServerService CreateService() => new(new DeviceProviderRegistry([CreateProvider()]));

    private static Camera NewCamera(int port) =>
        new() { Name = FakeCameraServer.Name, APIType = APIType.Indi, ProviderId = AlpacaServerSetting.IndiProvider, ServerAddress = "127.0.0.1", ServerPort = port };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    private static byte[] Fits(int bitpix, int width, int height, byte[] pixels, params string[] extraCards)
    {
        var cards = new List<string> { "SIMPLE  =                    T", $"BITPIX  = {bitpix,20}", "NAXIS   =                    2", $"NAXIS1  = {width,20}", $"NAXIS2  = {height,20}" };
        cards.AddRange(extraCards);
        cards.Add("END");
        var header = string.Concat(cards.Select(card => card.PadRight(80)));
        var bytes = new List<byte>(Encoding.ASCII.GetBytes(header.PadRight((header.Length + 2879) / 2880 * 2880)));
        bytes.AddRange(pixels);
        while (bytes.Count % 2880 != 0) bytes.Add(0);
        return [.. bytes];
    }

    [Fact]
    public void FitsReader_ReturnsTopDownPixels_AndSupportsUnsigned16BitAndTheBayerPattern()
    {
        var eightBit = IndiFitsReader.Read(Fits(8, 3, 2, [1, 2, 3, 4, 5, 6]));
        var pixels = Assert.IsType<byte[,]>(eightBit.Data);
        // The first stored row is the bottom one.
        Assert.Equal(4, pixels[0, 0]);
        Assert.Equal(1, pixels[0, 1]);
        Assert.Equal(6, pixels[2, 0]);
        Assert.Null(eightBit.BayerPattern);

        var unsigned = IndiFitsReader.Read(Fits(16, 2, 2, [0x80, 0x01, 0x00, 0x00, 0xFF, 0xFF, 0x00, 0x02], "BZERO   =                32768", "BAYERPAT= 'RGGB    '"));
        var words = Assert.IsType<ushort[,]>(unsigned.Data);
        Assert.Equal((ushort)1, words[0, 1]);
        Assert.Equal((ushort)32768, words[1, 1]);
        Assert.Equal((ushort)32767, words[0, 0]);
        Assert.Equal((ushort)32770, words[1, 0]);
        Assert.Equal("GBRG", unsigned.BayerPattern);

        Assert.Throws<InvalidDataException>(() => IndiFitsReader.Read(Fits(8, 4, 4, [1, 2])[..2880]));
        Assert.True(IndiFitsReader.IsFits(Fits(8, 1, 1, [1])));
        Assert.False(IndiFitsReader.IsFits("GIF89a"u8));
    }

    [Fact]
    public async Task Expose_ReturnsTheImage_AndInflatesCompressedOnes()
    {
        await using var server = new FakeCameraServer { Compress = true };
        await using var connection = (IndiConnection)await CreateProvider().OpenConnectionAsync(server.Identity, CancellationToken.None);
        var camera = await server.CameraAsync(connection);

        await connection.EnableBlobsAsync(camera, true, CancellationToken.None);
        var blob = await connection.ExposeAsync(camera, 0.25, TimeSpan.FromSeconds(5), null, CancellationToken.None);

        Assert.Equal(".fits", blob.Format);
        Assert.Equal(server.Image, blob.Data);
        Assert.Contains(0.25, server.ExposureRequests());
    }

    [Fact]
    public async Task Expose_FailsWithTheDriverMessage_AndAbortsOnCancellationAndTimeout()
    {
        await using var server = new FakeCameraServer { Mode = "Fail" };
        await using var connection = (IndiConnection)await CreateProvider().OpenConnectionAsync(server.Identity, CancellationToken.None);
        var camera = await server.CameraAsync(connection);

        var failure = await Assert.ThrowsAsync<DeviceStatusException>(() => connection.ExposeAsync(camera, 1, TimeSpan.FromSeconds(5), null, CancellationToken.None));
        Assert.Contains("Sensor failure", failure.Message);

        server.Mode = "Hold";
        var aborts = server.Aborts;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ExposeAsync(camera, 30, TimeSpan.FromSeconds(5), null, cancellation.Token));
        await WaitUntilAsync(() => server.Aborts > aborts);

        aborts = server.Aborts;
        await Assert.ThrowsAsync<DeviceStatusException>(() => connection.ExposeAsync(camera, 0.01, TimeSpan.FromMilliseconds(300), null, CancellationToken.None));
        await WaitUntilAsync(() => server.Aborts > aborts);
    }

    [Fact]
    public async Task ImageSourceProvider_RequiresAConnectedServer_AndRejectsOtherIdentities()
    {
        await using var server = new FakeCameraServer();
        var servers = CreateService();
        var provider = new IndiImageSourceProvider(servers);
        var identity = IndiCameraIdentity.ImageSource(NewCamera(server.Port));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenAsync(identity, CancellationToken.None));

        await servers.ConnectAsync("127.0.0.1", server.Port, _ => { }, () => { }, CancellationToken.None);
        try
        {
            await using var session = await provider.OpenAsync(identity, CancellationToken.None);
            Assert.Equal(identity, session.Identity);
            Assert.IsAssignableFrom<ICameraImageSession>(session);
            await Assert.ThrowsAsync<ArgumentException>(() => provider.OpenAsync(new ImageSourceIdentity.LocalSource("x", "y"), CancellationToken.None));
        }
        finally
        {
            await servers.DisconnectAsync("127.0.0.1", server.Port);
        }
    }

    [Fact]
    public async Task ControlService_StartsAnIndiCamera_PublishesFrames_AppliesControls_AndStopsImmediately()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new FakeCameraServer();
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            await servers.ConnectAsync("127.0.0.1", server.Port, _ => { }, () => { }, CancellationToken.None);
            var imageSources = new ImageSourceProviderRegistry([new IndiImageSourceProvider(servers)]);
            var control = new CameraControlService(imageSources, screenCapture: null);
            var camera = NewCamera(server.Port);
            const long generation = 7_001_001;

            var recipient = new object();
            var frames = new List<(int Width, int Height, long Sequence)>();
            WeakReferenceMessenger.Default.Register<MatMessage>(recipient, (_, message) =>
            {
                if (message.Generation != generation) return;
                lock (frames) frames.Add((message.Value.Width, message.Value.Height, message.Sequence));
            });
            try
            {
                await control.StartCamera(camera, generation);
                var types = camera.Controls.Select(item => item.Name).ToArray();
                Assert.Contains(ControlType.Binning, types);
                Assert.Contains(ControlType.Gain, types);
                Assert.Contains(ControlType.ExposureTime, types);
                Assert.Equal(4, camera.Controls.Single(item => item.Name == ControlType.Binning).Max);
                Assert.Equal(20, camera.Controls.Single(item => item.Name == ControlType.Gain).Max);

                await WaitUntilAsync(() => { lock (frames) return frames.Count >= 2; });
                lock (frames)
                {
                    Assert.Equal((4, 2), (frames[0].Width, frames[0].Height));
                    Assert.Equal(1, frames[0].Sequence);
                }
                var sent = server.Received();
                Assert.Contains(">Also</enableBLOB>", sent);
                Assert.Contains("name=\"UPLOAD_CLIENT\">On", sent);
                Assert.Contains("name=\"FORMAT_FITS\">On", sent);
                Assert.Contains("name=\"HOR_BIN\">2</oneNumber><oneNumber name=\"VER_BIN\">2", sent);

                camera.IsPlaying = true;
                control.Set(ControlType.ExposureTime, 0.25, camera);
                control.Set(ControlType.Gain, 7, camera);
                await WaitUntilAsync(() => server.ExposureRequests().Contains(0.25));
                Assert.Contains("name=\"GAIN\">7</oneNumber>", server.Received());

                // The user can stop at any time; the running exposure must end at once.
                server.Mode = "Hold";
                await WaitUntilAsync(() => server.Holding);
                var stopped = control.StopCamera(camera);
                Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(5))));
                await stopped;
                Assert.True(server.Aborts >= 1);
                Assert.Contains(">Never</enableBLOB>", server.Received());
            }
            finally
            {
                WeakReferenceMessenger.Default.Unregister<MatMessage>(recipient);
                await servers.DisconnectAsync("127.0.0.1", server.Port);
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ViewModel_SelectsTheConnectedIndiCamera_AndReleasesItWithTheServer()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var server = new FakeCameraServer();
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var servers = CreateService();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(),
                new UnselectedTelescopeControl(),
                new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()),
                new CameraService(new FrameLifecycleTests.FakeControl()),
                Ioc.Default.GetRequiredService<IFocuserControlService>(), null, servers);
            viewModel.AddServerCommand.Execute(AlpacaServerSetting.IndiProvider);
            var added = viewModel.AlpacaServers.Single(item => item.IsIndi);
            added.Address = "127.0.0.1";
            added.Port = server.Port;
            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            var camera = Assert.Single(viewModel.CameraList, item => item.APIType == APIType.Indi);

            // The server reports the camera as connected, so it becomes the active one without a manual connect.
            for (var i = 0; i < 100 && viewModel.SelectedCamera is null; i++) await Task.Delay(50);
            Assert.Same(camera, viewModel.SelectedCamera);
            Assert.True(viewModel.CanControlCamera);

            await viewModel.ToggleServerConnectionCommand.ExecuteAsync(added);
            Assert.False(added.IsConnected);
            Assert.Null(viewModel.SelectedCamera);
            Assert.DoesNotContain(viewModel.CameraList, item => item.APIType == APIType.Indi);
            viewModel.RemoveServerCommand.Execute(added);
            return true;
        }, CancellationToken.None);
    }

    // A camera driver that answers exposures like a real one: busy, then the image and ok; Mode "Fail" alerts, "Hold" waits for an abort.
    private sealed class FakeCameraServer : IAsyncDisposable
    {
        public const string Name = "CCD Simulator";

        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly StringBuilder received = new();
        private readonly List<double> exposures = [];
        private readonly SemaphoreSlim writeLock = new(1, 1);
        private readonly Task acceptTask;
        private TaskCompletionSource abort = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TcpClient? client;
        private int aborts;

        public FakeCameraServer()
        {
            Image = Fits(8, 4, 2, [0, 10, 20, 30, 40, 50, 60, 70]);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Identity = IndiDeviceProvider.Identity("127.0.0.1", Port);
            acceptTask = Task.Run(RunAsync);
        }

        public int Port { get; }
        public ConnectionIdentity Identity { get; }
        public byte[] Image { get; }
        public volatile string Mode = "Frames";
        public bool Compress { get; init; }
        public volatile bool Holding;
        public int Aborts => Volatile.Read(ref aborts);

        public string Received()
        {
            lock (received) return received.ToString();
        }

        public double[] ExposureRequests()
        {
            lock (exposures) return [.. exposures];
        }

        public async Task<DeviceIdentity> CameraAsync(IDeviceProviderConnection connection)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await foreach (var change in connection.ReadChangesAsync(cts.Token))
            {
                var snapshot = Assert.IsType<DeviceChange.Snapshot>(change);
                if (snapshot.States.Any(s => s.Name == Name)) return snapshot.States.Single(s => s.Name == Name).Identity;
            }
            throw new InvalidOperationException("Discovery ended.");
        }

        private async Task SendAsync(string xml)
        {
            await writeLock.WaitAsync();
            try { await client!.GetStream().WriteAsync(Encoding.UTF8.GetBytes(xml)); }
            finally { writeLock.Release(); }
        }

        private async Task RunAsync()
        {
            try
            {
                client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[8192];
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
            foreach (Match request in Regex.Matches(chunk, "<getProperties[^>]*/>|<newNumberVector.*?</newNumberVector>|<newSwitchVector.*?</newSwitchVector>", RegexOptions.Singleline))
            {
                if (request.Value.StartsWith("<getProperties", StringComparison.Ordinal))
                {
                    await SendAsync(Regex.IsMatch(request.Value, "name=\"") ? Connection() : Definitions());
                }
                else if (request.Value.Contains("name=\"CCD_ABORT_EXPOSURE\"", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref aborts);
                    abort.TrySetResult();
                }
                else if (Regex.Match(request.Value, "name=\"CCD_EXPOSURE\"><oneNumber name=\"CCD_EXPOSURE_VALUE\">([^<]+)<") is { Success: true } exposure)
                {
                    var seconds = double.Parse(exposure.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    lock (exposures) exposures.Add(seconds);
                    _ = Task.Run(() => ExposeAsync(seconds));
                }
            }
        }

        private async Task ExposeAsync(double seconds)
        {
            try
            {
                await SendAsync(Exposure("Busy", seconds));
                switch (Mode)
                {
                    case "Fail":
                        await SendAsync($"<message device=\"{Name}\" message=\"Sensor failure\"/>" + Exposure("Alert", 0));
                        break;
                    case "Hold":
                        abort = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        Holding = true;
                        await Task.WhenAny(abort.Task, Task.Delay(10_000));
                        Holding = false;
                        await SendAsync(Exposure("Idle", 0));
                        break;
                    default:
                        await Task.Delay(30);
                        await SendAsync(Blob() + Exposure("Ok", 0));
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException or NullReferenceException) { }
        }

        private static string Exposure(string state, double remaining) =>
            $"<setNumberVector device=\"{Name}\" name=\"CCD_EXPOSURE\" state=\"{state}\"><oneNumber name=\"CCD_EXPOSURE_VALUE\">{remaining.ToString(System.Globalization.CultureInfo.InvariantCulture)}</oneNumber></setNumberVector>";

        private string Blob()
        {
            var data = Image;
            var format = ".fits";
            if (Compress)
            {
                using var output = new MemoryStream();
                using (var deflater = new ZLibStream(output, CompressionMode.Compress, leaveOpen: true)) deflater.Write(Image);
                data = output.ToArray();
                format += ".z";
            }
            return $"<setBLOBVector device=\"{Name}\" name=\"CCD1\" state=\"Ok\"><oneBLOB name=\"CCD1\" size=\"{Image.Length}\" format=\"{format}\">{Convert.ToBase64String(data)}</oneBLOB></setBLOBVector>";
        }

        private static string Connection() =>
            $"<defSwitchVector device=\"{Name}\" name=\"CONNECTION\" state=\"Ok\"><defSwitch name=\"CONNECT\">On</defSwitch><defSwitch name=\"DISCONNECT\">Off</defSwitch></defSwitchVector>";

        private static string Definitions() =>
            $"<defTextVector device=\"{Name}\" name=\"DRIVER_INFO\" state=\"Idle\"><defText name=\"DRIVER_INTERFACE\">2</defText></defTextVector>" + Connection() +
            $"<defNumberVector device=\"{Name}\" name=\"CCD_EXPOSURE\" state=\"Idle\"><defNumber name=\"CCD_EXPOSURE_VALUE\" min=\"0.001\" max=\"100\">1</defNumber></defNumberVector>" +
            $"<defNumberVector device=\"{Name}\" name=\"CCD_BINNING\" state=\"Idle\"><defNumber name=\"HOR_BIN\" min=\"1\" max=\"4\">1</defNumber><defNumber name=\"VER_BIN\" min=\"1\" max=\"4\">1</defNumber></defNumberVector>" +
            $"<defNumberVector device=\"{Name}\" name=\"CCD_GAIN\" state=\"Idle\"><defNumber name=\"GAIN\" min=\"1\" max=\"20\">5</defNumber></defNumberVector>" +
            $"<defNumberVector device=\"{Name}\" name=\"CCD_INFO\" state=\"Idle\"><defNumber name=\"CCD_PIXEL_SIZE\" min=\"1\" max=\"40\">2.4</defNumber></defNumberVector>" +
            $"<defSwitchVector device=\"{Name}\" name=\"UPLOAD_MODE\" state=\"Idle\"><defSwitch name=\"UPLOAD_CLIENT\">Off</defSwitch><defSwitch name=\"UPLOAD_LOCAL\">On</defSwitch></defSwitchVector>" +
            $"<defSwitchVector device=\"{Name}\" name=\"CCD_TRANSFER_FORMAT\" state=\"Idle\"><defSwitch name=\"FORMAT_FITS\">Off</defSwitch><defSwitch name=\"FORMAT_NATIVE\">On</defSwitch></defSwitchVector>" +
            $"<defSwitchVector device=\"{Name}\" name=\"CCD_ABORT_EXPOSURE\" state=\"Idle\"><defSwitch name=\"ABORT\">Off</defSwitch></defSwitchVector>" +
            $"<defBLOBVector device=\"{Name}\" name=\"CCD1\" state=\"Idle\"><defBLOB name=\"CCD1\"/></defBLOBVector>";

        public async ValueTask DisposeAsync()
        {
            abort.TrySetResult();
            client?.Dispose();
            listener.Stop();
            await acceptTask;
        }
    }
}
