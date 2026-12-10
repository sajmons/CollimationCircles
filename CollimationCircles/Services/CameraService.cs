using CollimationCircles.Devices;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using Avalonia.Threading;
using CommunityToolkit.Diagnostics;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    internal class CameraService : ICameraService, IBufferedCameraFrameSource
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private const string DefaultAlpacaHost = "127.0.0.1";
        private const int DefaultAlpacaPort = 11111;

        private static long nextGeneration;
        private readonly object frameSync = new();
        private readonly ICameraControlService? controlService;
        private readonly ImageFrameBuffer frameBuffer = new();
        private ImageFrameBuffer.Session? frameSession;
        private long frameSequence;
        private Task queueTail = Task.CompletedTask;
        private Camera? activeCamera;
        private Camera? unconfirmedCamera;
        private long generation;
        private bool active;
        private bool stopUnconfirmed;

        public bool IsAvailable { get; private set; }
        public string FullAddress { get; set; } = string.Empty;
        public bool IsPlaying { get; private set; }

        public CameraService() : this(null) { }

        internal CameraService(ICameraControlService? controlService)
        {
            this.controlService = controlService;
            WeakReferenceMessenger.Default.Register<MatMessage>(this, (r, m) =>
            {
                var service = (CameraService)r;
                service.TryUseGeneration(m.Generation, () =>
                {
                    if (m.Value.Empty()) return;
                    if (m.Sequence < 0) throw new ArgumentOutOfRangeException(nameof(m.Sequence));
                    var sequence = m.Sequence > 0 ? m.Sequence : checked(service.frameSequence + 1);
                    var result = service.frameBuffer.Publish(service.frameSession!, sequence, m.Value, m.Binning);
                    if (result == ImageFramePublishResult.Published)
                    {
                        service.frameSequence = sequence;
                    }
                });
            });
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
            void Send()
            {
                lock (frameSync)
                {
                    if (generation != expected || active != isActive) return;
                    WeakReferenceMessenger.Default.Send(new CameraStateMessage(state, failed));
                }
            }

            if (Dispatcher.UIThread.CheckAccess()) Send();
            else Dispatcher.UIThread.Post(Send);
        }

        // Registers generation change and queue position atomically, so operations run strictly in call order.
        private (long Generation, Task Previous, TaskCompletionSource Done) Enqueue(bool isActive, Camera? startedCamera)
        {
            lock (frameSync)
            {
                var id = ChangeGeneration(isActive);
                if (startedCamera is not null) activeCamera = startedCamera;
                var previous = queueTail;
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                queueTail = done.Task;
                return (id, previous, done);
            }
        }

        private ICameraControlService Control => controlService ?? Ioc.Default.GetRequiredService<ICameraControlService>();

        public async Task Play(Camera camera)
        {
            Guard.IsNotNull(camera);
            var (current, previous, done) = Enqueue(true, camera);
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
                await Control.StartCamera(camera, current);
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
                    unconfirmedCamera = camera;
                }
                if (cleanupGeneration is long stopping)
                    SendCameraState(stopping, CameraState.Stopping, false);
                try
                {
                    await Control.StopCamera(camera);
                    lock (frameSync) { stopUnconfirmed = false; unconfirmedCamera = null; }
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
            var (stopped, previous, done) = Enqueue(false, null);
            SendCameraState(stopped, CameraState.Stopping, false);
            await previous;
            try
            {
                // A failed earlier stop must be retried on the camera that failed, not on the one passed now.
                Camera? pending;
                lock (frameSync) pending = unconfirmedCamera;
                if (pending is not null && !ReferenceEquals(pending, camera))
                {
                    await Control.StopCamera(pending);
                    lock (frameSync) unconfirmedCamera = camera;
                }
                await Control.StopCamera(camera);
                lock (frameSync) { stopUnconfirmed = false; unconfirmedCamera = null; }
                SendCameraState(stopped, CameraState.Stopped, false);
            }
            catch (Exception ex)
            {
                lock (frameSync)
                {
                    stopUnconfirmed = true;
                    unconfirmedCamera ??= camera;
                }
                logger.Error(ex, "Failed to stop camera");
                SendCameraState(stopped, CameraState.StopFailed, false, failed: true);
                throw;
            }
            finally
            {
                done.SetResult();
            }
        }

        public void ReportCaptureFailure(long expected)
        {
            long stopped;
            lock (frameSync)
            {
                if (!active || generation != expected) return;
                stopped = ChangeGeneration(false);
                stopUnconfirmed = true;
                unconfirmedCamera ??= activeCamera;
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

        public string DefaultAddress(Camera camera)
        {
            Guard.IsNotNull(camera);

            if (camera.APIType == APIType.Alpaca)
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
