using CollimationCircles.Devices;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Indi;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;
using Xunit.Abstractions;

namespace CollimationCircles.Tests;

// Opt-in check of the real application classes against a real INDI server. It is skipped unless CC_LIVE_INDI=host[:port] is set,
// and it only runs against equipment that is wired so that no motion can cause damage. The mount ends parked with tracking off, as it was found.
public sealed class LiveIndiHardwareTests(ITestOutputHelper output)
{
    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CC_LIVE_INDI")))
                Skip = "Set CC_LIVE_INDI=host[:port] to run the checks against a real INDI server.";
        }
    }

    private static (string Host, int Port) Endpoint()
    {
        var value = Environment.GetEnvironmentVariable("CC_LIVE_INDI")!.Trim();
        var parts = value.Split(':');
        return (parts[0], parts.Length > 1 ? int.Parse(parts[1]) : 7624);
    }

    [LiveFact]
    public async Task RealServer_ListsConnectsAndDisconnectsDevices_FocuserMoves_MountReportsState_CameraDeliversFrames()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        var (host, port) = Endpoint();
        var provider = new IndiDeviceProvider(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(15));
        var servers = new IndiServerService(new DeviceProviderRegistry([provider]));
        IReadOnlyList<IndiDeviceInfo> latest = [];
        var devices = await servers.ConnectAsync(host, port, found => latest = found, () => output.WriteLine("Server connection lost."), CancellationToken.None);
        try
        {
            // The first snapshot can be partial; give the server a moment to report every device.
            await Task.Delay(TimeSpan.FromSeconds(3));
            devices = latest.Count >= devices.Count ? latest : devices;
            foreach (var device in devices) output.WriteLine($"Device '{device.Name}' kind={device.Kind} connected={device.Connected}");

            var focuserInfo = devices.FirstOrDefault(d => d.Kind == DeviceKind.Focuser);
            var mountInfo = devices.FirstOrDefault(d => d.Kind == DeviceKind.Telescope);
            var cameraInfo = devices.FirstOrDefault(d => d.Kind == DeviceKind.Camera);

            if (focuserInfo is not null) await CheckFocuserAsync(servers, host, port, focuserInfo);
            if (mountInfo is not null) await CheckMountAsync(servers, host, port, mountInfo);
            if (cameraInfo is not null) await CheckCameraAsync(servers, host, port, cameraInfo);

            Assert.True(focuserInfo is not null || mountInfo is not null || cameraInfo is not null, "The server reported no devices.");
        }
        finally
        {
            await servers.DisconnectAsync(host, port);
        }
    }

    private async Task<bool> EnsureConnectedAsync(IndiServerService servers, string host, int port, IndiDeviceInfo info)
    {
        if (info.Connected is true) return false;
        output.WriteLine($"Connecting '{info.Name}'.");
        await servers.SetDeviceConnectionAsync(host, port, info.Name, true, CancellationToken.None);
        return true;
    }

    private async Task CheckFocuserAsync(IndiServerService servers, string host, int port, IndiDeviceInfo info)
    {
        var connectedHere = await EnsureConnectedAsync(servers, host, port, info);
        try
        {
            var service = new IndiFocuserControlService(servers,
                new DeviceFeatureRegistry<IFocuserMotionCommands>([new IndiFocuserMotionFeatureAdapter()]),
                new DeviceFeatureRegistry<IFocuserPositionFeature>([new IndiFocuserPositionFeatureAdapter()]));
            var focuser = new Focuser { Name = info.Name, ServerAddress = host, ServerPort = port, ProviderId = AlpacaServerSetting.IndiProvider };
            var start = await service.SelectFocuserAsync(focuser);
            output.WriteLine($"Focuser '{info.Name}' position={start}.");
            Assert.NotNull(start);

            var moved = await service.MoveByAsync(25);
            output.WriteLine($"Focuser after +25: {moved}.");
            var back = await service.MoveByAsync(-25);
            output.WriteLine($"Focuser after -25: {back}.");
            await service.HaltAsync();
            Assert.True(Math.Abs(back!.Value - start.Value) <= 2, $"The focuser should be back near {start} but is at {back}.");
        }
        finally
        {
            if (connectedHere) await servers.SetDeviceConnectionAsync(host, port, info.Name, false, CancellationToken.None);
        }
    }

    private async Task CheckMountAsync(IndiServerService servers, string host, int port, IndiDeviceInfo info)
    {
        var connectedHere = await EnsureConnectedAsync(servers, host, port, info);
        var service = new IndiTelescopeControlService(servers,
            new DeviceFeatureRegistry<IMountStateFeature>([new IndiMountStateFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountInfoFeature>([new IndiMountInfoFeatureAdapter()]),
            new DeviceFeatureRegistry<IMountMotionCommands>([new IndiMountMotionFeatureAdapter()]));
        service.SelectMount(new TelescopeMount { Name = info.Name, UniqueId = info.Name, ServerAddress = host, ServerPort = port, ProviderId = AlpacaServerSetting.IndiProvider });
        var wasParked = await service.GetParkedAsync();
        var wasTracking = await service.GetTrackingAsync();
        output.WriteLine($"Mount '{info.Name}' parked={wasParked} tracking={wasTracking}.");
        try
        {
            var optics = await service.GetOpticsAsync();
            var coordinates = await service.GetCoordinatesAsync();
            output.WriteLine($"Mount optics focal={optics.FocalLengthMm} aperture={optics.ApertureMm}; RA={coordinates.RightAscensionHours} Dec={coordinates.DeclinationDegrees}.");

            await service.UnparkAsync();
            Assert.False(await service.GetParkedAsync());
            await service.SetTrackingAsync(true);
            Assert.True(await service.GetTrackingAsync());
            output.WriteLine("Mount unparked and tracking.");

            using var motion = new CancellationTokenSource();
            await service.StartMotion(TelescopeDirection.Right, 0.1, motion.Token);
            await Task.Delay(TimeSpan.FromSeconds(1));
            await service.StopMotion();
            output.WriteLine("Mount moved briefly and stopped.");

            await service.SetTrackingAsync(false);
            Assert.False(await service.GetTrackingAsync());
        }
        finally
        {
            try { await service.StopMotion(); } catch (Exception ex) { output.WriteLine($"Stop failed: {ex.Message}"); }
            if (wasTracking) await service.SetTrackingAsync(true); else await service.SetTrackingAsync(false);
            if (wasParked)
            {
                await service.ParkAsync();
                for (var i = 0; i < 120 && !await service.GetParkedAsync(); i++) await Task.Delay(1000);
                output.WriteLine($"Mount parked again: {await service.GetParkedAsync()}.");
            }
            if (connectedHere) await servers.SetDeviceConnectionAsync(host, port, info.Name, false, CancellationToken.None);
        }
    }

    private async Task CheckCameraAsync(IndiServerService servers, string host, int port, IndiDeviceInfo info)
    {
        var connectedHere = await EnsureConnectedAsync(servers, host, port, info);
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var imageSources = new ImageSourceProviderRegistry([new IndiImageSourceProvider(servers)]);
            var control = new CameraControlService(imageSources, screenCapture: null);
            var camera = new Camera { Name = info.Name, APIType = APIType.Indi, ProviderId = AlpacaServerSetting.IndiProvider, ServerAddress = host, ServerPort = port };
            const long generation = 7_002_001;
            var frames = new List<string>();
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recipient = new object();
            WeakReferenceMessenger.Default.Register<MatMessage>(recipient, (_, message) =>
            {
                if (message.Generation != generation) return;
                using var gray = new Mat();
                var mat = message.Value;
                if (mat.Channels() == 1) mat.CopyTo(gray); else Cv2.CvtColor(mat, gray, ColorConversionCodes.BGR2GRAY);
                Cv2.MinMaxLoc(gray, out double min, out double max);
                var mean = Cv2.Mean(gray).Val0;
                lock (frames) frames.Add($"frame #{message.Sequence}: {mat.Width}x{mat.Height} type={mat.Type()} binning={message.Binning} min={min} max={max} mean={mean:F1}");
                first.TrySetResult();
            });
            try
            {
                await control.StartCamera(camera, generation);
                foreach (var item in camera.Controls) output.WriteLine($"Camera control {item.Name}: value={item.Value} min={item.Min} max={item.Max}");
                await first.Task.WaitAsync(TimeSpan.FromSeconds(90));
                lock (frames) foreach (var frame in frames) output.WriteLine(frame);
                var stopped = control.StopCamera(camera);
                Assert.Same(stopped, await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(30))));
                await stopped;
                output.WriteLine("Camera stopped.");
            }
            finally
            {
                WeakReferenceMessenger.Default.Unregister<MatMessage>(recipient);
            }
            return true;
        }, CancellationToken.None);
        if (connectedHere) await servers.SetDeviceConnectionAsync(host, port, info.Name, false, CancellationToken.None);
    }
}
