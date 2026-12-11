using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.Indi;
using CollimationCircles.Services.ScreenCapturing;
using Avalonia.Threading;
using CommunityToolkit.Diagnostics;
using OpenCvSharp;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    internal class CameraService : ICameraService, IBufferedCameraFrameSource, IImageFrameSink
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private const string DefaultAlpacaHost = "127.0.0.1";
        private const int DefaultAlpacaPort = 11111;

        private static long nextGeneration;
        private readonly object frameSync = new();
        private readonly Func<IImageSourceProviderRegistry> imageSources;
        private readonly ImageFrameBuffer frameBuffer = new();
        private ImageFrameBuffer.Session? frameSession;
        private long frameSequence;
        private Task queueTail = Task.CompletedTask;
        private IImageSourceSession? imageSession;
        private long generation;
        private bool active;
        private bool stopUnconfirmed;

        public bool IsAvailable { get; private set; }
        public string FullAddress { get; set; } = string.Empty;
        public bool IsPlaying { get; private set; }

        public event Action<CameraStateChange>? StateChanged;
        public event Action<CameraFrameNotice>? FrameReceived;
        public event Action<CameraCaptureProgress>? CaptureProgressChanged;
        public event Action<double>? PixelSizeReported;

        internal CameraService(IImageSourceProviderRegistry imageSources)
            : this(() => imageSources ?? throw new ArgumentNullException(nameof(imageSources)))
        {
        }

        // The registry is resolved on first use because its providers report back to this service.
        internal CameraService(Func<IImageSourceProviderRegistry> imageSources)
        {
            this.imageSources = imageSources ?? throw new ArgumentNullException(nameof(imageSources));
        }

        public void PublishFrame(long expected, Mat frame, long sequence = 0, int binning = 0, bool display = true)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentOutOfRangeException.ThrowIfNegative(sequence);
            TryUseGeneration(expected, () =>
            {
                if (frame.Empty()) return;
                var next = sequence > 0 ? sequence : checked(frameSequence + 1);
                var result = frameBuffer.Publish(frameSession!, next, frame, binning);
                if (result != ImageFramePublishResult.Published) return;
                frameSequence = next;
                FrameReceived?.Invoke(new CameraFrameNotice(frame, expected, display));
            });
        }

        public void ReportProgress(long expected, CameraCaptureProgress progress)
        {
            ArgumentNullException.ThrowIfNull(progress);
            RunOnUi(() => TryUseGeneration(expected, () => CaptureProgressChanged?.Invoke(progress)));
        }

        public void ReportPixelSize(long expected, double micrometers)
        {
            if (micrometers <= 0) return;
            RunOnUi(() => TryUseGeneration(expected, () => PixelSizeReported?.Invoke(micrometers)));
        }

        private static void RunOnUi(Action action)
        {
            if (Dispatcher.UIThread.CheckAccess()) action();
            else Dispatcher.UIThread.Post(action);
        }

        private long ChangeGeneration(bool isActive)
        {
            lock (frameSync)
            {
                generation = Interlocked.Increment(ref nextGeneration);
                active = isActive;
                IsPlaying = false;
                frameSequence = 0;
                if (isActive)
                {
                    frameSession = frameBuffer.BeginSession(new ImageSourceIdentity.LocalSource(
                        "camera-service", generation.ToString(CultureInfo.InvariantCulture)));
                }
                else
                {
                    if (frameSession is not null) frameBuffer.EndSession(frameSession);
                    frameSession = null;
                }
                return generation;
            }
        }

        public bool TryUseGeneration(long expected, Action action)
        {
            lock (frameSync)
            {
                if (!active || generation != expected) return false;
                action();
                return true;
            }
        }

        private void SendCameraState(long expected, CameraState state, bool isActive, bool failed = false)
        {
            RunOnUi(() =>
            {
                lock (frameSync)
                {
                    if (generation != expected || active != isActive) return;
                    StateChanged?.Invoke(new CameraStateChange(state, failed));
                }
            });
        }

        // Registers generation change and queue position atomically, so operations run strictly in call order.
        private (long Generation, Task Previous, TaskCompletionSource Done) Enqueue(bool isActive)
        {
            lock (frameSync)
            {
                var id = ChangeGeneration(isActive);
                var previous = queueTail;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                queueTail = done.Task;
                return (id, previous, done);
            }
        }

        public async Task Play(Camera camera)
        {
            Guard.IsNotNull(camera);
            var (current, previous, done) = Enqueue(true);
            SendCameraState(current, CameraState.Opening, true);
            await previous;
            try
            {
                lock (frameSync)
                {
                    if (!active || generation != current) return;
                    if (stopUnconfirmed)
                    {
                        var failed = ChangeGeneration(false);
                        logger.Error("Cannot start a camera while the previous stop is unconfirmed.");
                        SendCameraState(failed, CameraState.StopFailed, false, failed: true);
                        return;
                    }
                }
                await StartSourceAsync(camera, current);
                if (TryUseGeneration(current, () => IsPlaying = true))
                    SendCameraState(current, CameraState.Playing, true);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Failed to start camera");
                long? cleanupGeneration = null;
                lock (frameSync)
                {
                    if (active && generation == current)
                    {
                        cleanupGeneration = ChangeGeneration(false);
                    }
                    stopUnconfirmed = true;
                }
                if (cleanupGeneration is long stopping)
                    SendCameraState(stopping, CameraState.Stopping, false);
                try
                {
                    await StopSourceAsync();
                    lock (frameSync) stopUnconfirmed = false;
                    if (cleanupGeneration is long stopped)
                        SendCameraState(stopped, CameraState.Stopped, false, failed: true);
                }
                catch (Exception cleanupError)
                {
                    logger.Error(cleanupError, "Failed to clean up camera after start failure");
                    if (cleanupGeneration is long failed)
                        SendCameraState(failed, CameraState.StopFailed, false, failed: true);
                }
            }
            finally
            {
                done.SetResult();
            }
        }

        public async Task Stop(Camera camera)
        {
            Guard.IsNotNull(camera);
            var (stopped, previous, done) = Enqueue(false);
            SendCameraState(stopped, CameraState.Stopping, false);
            await previous;
            try
            {
                // Whichever source is running must stop, even if the selection changed while playing.
                await StopSourceAsync();
                lock (frameSync) stopUnconfirmed = false;
                SendCameraState(stopped, CameraState.Stopped, false);
            }
            catch (Exception ex)
            {
                lock (frameSync) stopUnconfirmed = true;
                logger.Error(ex, "Failed to stop camera");
                SendCameraState(stopped, CameraState.StopFailed, false, failed: true);
                throw;
            }
            finally
            {
                done.SetResult();
            }
        }

        public void ReportFailure(long expected)
        {
            long stopped;
            lock (frameSync)
            {
                if (!active || generation != expected) return;
                stopped = ChangeGeneration(false);
                stopUnconfirmed = true;
            }
            SendCameraState(stopped, CameraState.StopFailed, false, failed: true);
        }

        public Mat? GetLatestFrame() => GetLatestFrame(out _);

        public Mat? GetLatestFrame(out long frameGeneration)
        {
            lock (frameSync)
            {
                frameGeneration = generation;
                if (!active || frameSession is null) return null;
                using var captured = frameBuffer.Capture();
                return captured?.TakeImage();
            }
        }

        public CapturedFrame? CaptureLatestFrame()
        {
            lock (frameSync)
            {
                if (!active || frameSession is null) return null;
                using var captured = frameBuffer.Capture();
                return captured is null ? null : new CapturedFrame(captured.TakeImage(), generation, captured.Sequence, captured.Binning);
            }
        }

        public Task<byte[]?> TakeSnapshotImageAsync()
        {
            lock (frameSync)
            {
                if (!active || frameSession is null) return Task.FromResult<byte[]?>(null);
                using var captured = frameBuffer.Capture();
                if (captured is null) return Task.FromResult<byte[]?>(null);
                using var snapshot = captured.TakeImage();
                if (snapshot.Empty()) return Task.FromResult<byte[]?>(null);

                Cv2.ImEncode(".png", snapshot, out var bytes);
                return Task.FromResult<byte[]?>(bytes);
            }
        }

        public void SetControl(ControlType control, double value, Camera camera)
        {
            Guard.IsNotNull(camera);
            Guard.IsTrue(camera.IsPlaying);

            logger.Info($"Dispatching camera control set: camera='{camera.Name}', api={camera.ProviderId}, control={control}, value={value}");
            if (Volatile.Read(ref imageSession) is ICameraImageSession session)
            {
                session.SetControl(control, value);
            }
            else
            {
                logger.Info($"Camera control set ignored, no active camera session: control={control}");
            }
        }

        private static ImageSourceIdentity SourceOf(Camera camera) => camera.ProviderId switch
        {
            DeviceServerSetting.AlpacaProvider => AlpacaCameraIdentity.ImageSource(camera),
            DeviceServerSetting.IndiProvider => IndiCameraIdentity.ImageSource(camera),
            Camera.ScreenCaptureProvider => ScreenCaptureImageSourceProvider.SourceIdentity,
            _ => throw new InvalidOperationException($"Unsupported camera source: {camera.ProviderId}.")
        };

        private async Task StartSourceAsync(Camera camera, long expected)
        {
            var source = SourceOf(camera);
            await StopSourceAsync();

            var session = await imageSources().OpenAsync(source, CancellationToken.None);
            imageSession = session;
            await session.StartAsync(expected, CancellationToken.None);
            if (session is not ICameraImageSession imageSessionControls) return;

            if (camera.IsAlpaca)
            {
                // The session resolved the current device number itself; a renumbered camera keeps its identity.
                var previousNumber = camera.DeviceNumber;
                AlpacaCameraIdentity.UpdateEndpoint(camera, imageSessionControls.DeviceNumber);
                if (previousNumber != camera.DeviceNumber)
                {
                    logger.Info($"Alpaca device number for '{camera.Name}' changed from {previousNumber} to {camera.DeviceNumber}");
                }
            }
            camera.Controls = CameraControlsBuilder.Build(camera, imageSessionControls.Capabilities);
        }

        private async Task StopSourceAsync()
        {
            var session = Interlocked.Exchange(ref imageSession, null);
            if (session is null) return;

            try
            {
                await session.StopAsync(CancellationToken.None);
            }
            catch
            {
                // An unconfirmed stop keeps the session so the next stop can retry it.
                Interlocked.CompareExchange(ref imageSession, session, null);
                throw;
            }
            await session.DisposeAsync();
        }

        public string DefaultAddress(Camera camera)
        {
            Guard.IsNotNull(camera);

            if (camera.IsAlpaca)
            {
                var host = string.IsNullOrWhiteSpace(camera.ServerAddress)
                    ? DefaultAlpacaHost
                    : camera.ServerAddress.Trim();
                var port = camera.ServerPort > 0 ? camera.ServerPort : DefaultAlpacaPort;
                FullAddress = $"http://{host}:{port}";
            }
            else
            {
                FullAddress = string.Empty;
            }

            return FullAddress;
        }        
    }
}
