using CollimationCircles.Models;
using CollimationCircles.Devices;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.Indi;
using CollimationCircles.Services.ScreenCapturing;
using CommunityToolkit.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    internal class CameraControlService : ICameraControlService
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly IImageSourceProviderRegistry imageSources;
        private readonly IAlpacaCameraDiscovery discovery;
        private readonly ILocalImageSource? screenCapture;
        private IImageSourceSession? cameraSession;
        private ConnectionIdentity? cameraSessionServer;
        private readonly object serversSync = new();
        private readonly Dictionary<ConnectionIdentity, ServerState> servers = new();

        private sealed class ServerState(CancellationTokenSource discovery)
        {
            public CancellationTokenSource Discovery { get; } = discovery;
            public bool Connected { get; set; }
        }

        public CameraControlService(IImageSourceProviderRegistry imageSources, IAlpacaCameraDiscovery discovery)
            : this(imageSources, discovery,
                ScreenCaptureBackendFactory.IsSupported ? new RegisteredScreenCaptureSource(imageSources) : null)
        {
        }

        internal CameraControlService(IImageSourceProviderRegistry imageSources, ILocalImageSource? screenCapture, IAlpacaCameraDiscovery? discovery = null)
            : this(imageSources, discovery ?? new UnavailableCameraDiscovery(), screenCapture)
        {
        }

        private CameraControlService(IImageSourceProviderRegistry imageSources, IAlpacaCameraDiscovery discovery, ILocalImageSource? screenCapture)
        {
            this.imageSources = imageSources ?? throw new ArgumentNullException(nameof(imageSources));
            this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
            this.screenCapture = screenCapture;
        }

        private sealed class UnavailableCameraDiscovery : IAlpacaCameraDiscovery
        {
            public Task<List<Camera>> DiscoverAsync(string address, int port, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Alpaca camera discovery is not configured.");

            public Task<List<Camera>> ReadConfiguredAsync(string address, int port, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Alpaca camera discovery is not configured.");
        }

        public void Set(ControlType controlName, double value, Camera camera)
        {
            Guard.IsNotNull(camera);
            Guard.IsTrue(camera.IsPlaying);

            logger.Info($"Dispatching camera control set: camera='{camera.Name}', api={camera.APIType}, control={controlName}, value={value}");

            if (camera.APIType is APIType.Alpaca or APIType.Indi)
            {
                if (cameraSession is ICameraImageSession imageSession)
                {
                    imageSession.SetControl(controlName, value);
                }
                else
                {
                    logger.Info($"Camera control set ignored, no active camera session: control={controlName}");
                }
            }
        }

        public bool IsServerConnected
        {
            get { lock (serversSync) return servers.Values.Any(server => server.Connected); }
        }

        public bool IsServerConnectedTo(string address, int port)
        {
            var key = AlpacaDeviceProvider.Identity(address, port);
            lock (serversSync) return servers.TryGetValue(key, out var server) && server.Connected;
        }

        public async Task<List<Camera>> ConnectServer(string address, int port)
        {
            var key = AlpacaDeviceProvider.Identity(address, port);
            await DisconnectServer(address, port);
            var source = new CancellationTokenSource();
            var state = new ServerState(source);
            lock (serversSync) servers[key] = state;

            logger.Info($"Connecting to Alpaca server at {address}:{port}");
            try
            {
                var cameras = await discovery.DiscoverAsync(address, port, source.Token);
                lock (serversSync)
                {
                    // A disconnect that raced the discovery has already replaced or removed this state.
                    if (servers.TryGetValue(key, out var current) && ReferenceEquals(current, state)) state.Connected = true;
                }
                logger.Info($"Connected to Alpaca server at {address}:{port}, found {cameras.Count} camera(s)");
                return cameras;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"Alpaca connection failed for {address}:{port}");
                throw;
            }
        }

        public async Task DisconnectServer(string address, int port)
        {
            var key = AlpacaDeviceProvider.Identity(address, port);
            ServerState? state;
            lock (serversSync)
            {
                servers.Remove(key, out state);
            }
            if (state is not null)
            {
                try { state.Discovery.Cancel(); } catch (ObjectDisposedException) { }
                state.Discovery.Dispose();
            }

            if (cameraSession is not null && cameraSessionServer == key)
            {
                logger.Info($"Disconnecting from Alpaca server at {address}:{port}");
                await StopSessionAsync();
            }
        }

        public async Task StartCamera(Camera camera, long generation)
        {
            if (camera.APIType is APIType.ScreenCapture)
            {
                if (screenCapture is null)
                {
                    throw new InvalidOperationException("Screen capture is not supported on this platform.");
                }
                await StopSessionAsync();
                await screenCapture.Start(generation);
                return;
            }

            if (camera.APIType is APIType.Alpaca or APIType.Indi)
            {
                if (screenCapture is not null)
                {
                    await screenCapture.Stop();
                }

                if (camera.APIType is APIType.Indi) await StartIndiAsync(camera, generation);
                else await StartAlpacaAsync(camera, generation);
                return;
            }

            throw new InvalidOperationException($"Unsupported camera source: {camera.APIType}.");
        }

        private async Task StartIndiAsync(Camera camera, long generation)
        {
            var session = await StartSessionAsync(IndiCameraIdentity.ImageSource(camera),
                IndiDeviceProvider.Identity(camera.ServerAddress, camera.ServerPort), generation);
            if (session is ICameraImageSession imageSession)
            {
                camera.Controls = CameraControlsBuilder.Build(camera, imageSession.Capabilities);
            }
        }

        private async Task<IImageSourceSession> StartSessionAsync(ImageSourceIdentity source, ConnectionIdentity server, long generation)
        {
            var previous = Interlocked.Exchange(ref cameraSession, null);
            if (previous is not null)
            {
                try
                {
                    await previous.StopAsync(CancellationToken.None);
                }
                catch
                {
                    // An unconfirmed stop keeps the old session so the next stop can retry it.
                    Interlocked.CompareExchange(ref cameraSession, previous, null);
                    throw;
                }
                await previous.DisposeAsync();
            }

            var session = await imageSources.OpenAsync(source, CancellationToken.None);
            cameraSession = session;
            cameraSessionServer = server;
            await session.StartAsync(generation, CancellationToken.None);
            return session;
        }

        private async Task StartAlpacaAsync(Camera camera, long generation)
        {
            var session = await StartSessionAsync(AlpacaCameraIdentity.ImageSource(camera),
                AlpacaDeviceProvider.Identity(camera.ServerAddress, camera.ServerPort), generation);

            if (session is ICameraImageSession imageSession)
            {
                // The session resolved the current device number itself; a renumbered camera keeps its identity.
                var previousNumber = camera.DeviceNumber;
                AlpacaCameraIdentity.UpdateEndpoint(camera, imageSession.DeviceNumber);
                if (previousNumber != camera.DeviceNumber)
                {
                    logger.Info($"Alpaca device number for '{camera.Name}' changed from {previousNumber} to {camera.DeviceNumber}");
                }
                camera.Controls = CameraControlsBuilder.Build(camera, imageSession.Capabilities);
            }
        }

        private async Task StopSessionAsync()
        {
            var session = Interlocked.Exchange(ref cameraSession, null);
            if (session is null)
            {
                return;
            }

            try
            {
                await session.StopAsync(CancellationToken.None);
            }
            catch
            {
                Interlocked.CompareExchange(ref cameraSession, session, null);
                throw;
            }
            await session.DisposeAsync();
        }

        public async Task StopCamera(Camera camera)
        {
            // Whichever source is running must stop, even if the selection changed while playing.
            if (screenCapture is not null)
            {
                await screenCapture.Stop();
            }
            await StopSessionAsync();
        }

        public void SetAuto(ControlType propertyname, bool isAuto, Camera camera)
        {
            throw new NotImplementedException();
        }
    }
}
