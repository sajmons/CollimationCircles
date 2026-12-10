using ASCOM.Alpaca.Clients;
using ASCOM.Common.Alpaca;
using CollimationCircles.Devices;
using CollimationCircles.Messages;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CollimationCircles.Helper;

namespace CollimationCircles.Services.Alpaca
{
    internal sealed class AlpacaCameraCaptureSession : IImageSourceSession, ICameraImageSession
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private static string Res(string key) => Ioc.Default.GetRequiredService<IResourceService>().TryGetString(key);

        private const short MaxFallbackProbeBin = 4;

        private readonly ImageSourceIdentity identity;
        private readonly AlpacaCameraTarget target;
        private readonly IAlpacaCameraControlsSource controlsSource;
        private readonly IAlpacaCameraDiscovery discovery;

        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly object sync = new();
        private bool requiresStop;
        private bool disposed;

        private AlpacaCamera? device;
        private CancellationTokenSource? cts;
        private Task? loop;

        private int? deviceNumber;
        private CameraControlCapabilities? capabilities;
        private int requestedBin = CameraControlDefaults.DefaultBinning;
        private double requestedGain;
        private double requestedExposureSec = CameraControlDefaults.DefaultExposureSeconds;
        private bool gainSupported;
        private bool driverPrefersBinnedRoi;
        private BayerPatternMode effectiveBayerPattern = BayerPatternMode.None;

        public AlpacaCameraCaptureSession(ImageSourceIdentity identity, AlpacaCameraTarget target, IAlpacaCameraControlsSource controlsSource, IAlpacaCameraDiscovery discovery)
        {
            this.identity = identity ?? throw new ArgumentNullException(nameof(identity));
            this.target = target ?? throw new ArgumentNullException(nameof(target));
            this.controlsSource = controlsSource ?? throw new ArgumentNullException(nameof(controlsSource));
            this.discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        }

        public ImageSourceIdentity Identity => identity;

        public int DeviceNumber
        {
            get { lock (sync) return deviceNumber ?? throw new InvalidOperationException("The Alpaca camera has not been started."); }
        }

        public CameraControlCapabilities Capabilities
        {
            get { lock (sync) return capabilities ?? throw new InvalidOperationException("The Alpaca camera has not been started."); }
        }

        public async Task StartAsync(long generation, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (requiresStop) throw new InvalidOperationException("The Alpaca camera must be stopped before it can be started again.");
                // A failed start can leave the device half open, so stopping stays required until it succeeds.
                requiresStop = true;
                await Start(generation, cancellationToken);
            }
            finally { gate.Release(); }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!requiresStop) return;
                cancellationToken.ThrowIfCancellationRequested();
                await Stop();
                requiresStop = false;
            }
            finally { gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await gate.WaitAsync();
            try
            {
                if (disposed) return;
                if (requiresStop)
                {
                    await Stop();
                    requiresStop = false;
                }
                disposed = true;
            }
            finally { gate.Release(); }
        }

        private async Task Start(long generation, CancellationToken cancellationToken)
        {
            List<Camera>? current = null;
            Exception? discoveryError = null;
            try
            {
                current = await discovery.ReadConfiguredAsync(target.Host, target.Port, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                discoveryError = ex;
            }

            int number = AlpacaCameraIdentity.ResolveDeviceNumber(target, current, discoveryError);

            logger.Info($"Connecting to Alpaca camera at {target.Host}:{target.Port}, device number {number}");
            var dev = new AlpacaCamera(ServiceType.Http, target.Host, target.Port, number, true, null);
            device = dev;
            dev.ImageArrayTransferType = ImageArrayTransferType.BestAvailable;

            try
            {
                await Task.Run(() => dev.Connected = true, cancellationToken);
                var read = await controlsSource.ReadAsync(target.Connection, number, cancellationToken);
                // Binning above 1 is not always reported; probing is only needed when the properties say 1.
                var maxBin = read.MaxBinning > 1 ? read.MaxBinning : await Task.Run(() => GetMaxSupportedBin(dev), cancellationToken);
                var final = read with { MaxBinning = maxBin };
                var defaults = CameraControlDefaults.From(final);
                lock (sync)
                {
                    requestedBin = defaults.Binning;
                    requestedGain = defaults.Gain;
                    requestedExposureSec = defaults.ExposureSeconds;
                    gainSupported = final.Gain is not null;
                    deviceNumber = number;
                    capabilities = final;
                }
            }
            catch (TimeoutException ex)
            {
                logger.Error(ex, $"Timed out connecting to Alpaca camera at {target.Host}:{target.Port}. Check that the server is running and reachable.");
                throw;
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Failed to connect to Alpaca camera at {target.Host}:{target.Port}, device number {number}");
                throw;
            }

            logger.Info($"Connected to Alpaca camera at {target.Host}:{target.Port}, device number {number}");
            driverPrefersBinnedRoi = false;
            PublishCameraScale(dev, generation);
            ResolveImageMetadata(dev);
            cts = new CancellationTokenSource();
            var token = cts.Token;
            loop = Task.Run(() => CaptureLoop(dev, token, generation));
        }

        private void PublishCameraScale(AlpacaCamera dev, long generation)
        {
            double pixelUm = 0;
            try
            {
                pixelUm = dev.PixelSizeX;
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not read camera PixelSizeX.");
            }

            int bin;
            lock (sync)
            {
                bin = requestedBin;
            }

            logger.Info($"Camera pixel size={pixelUm} um, binning={bin}");
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                var settings = CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetService<CollimationCircles.ViewModels.SettingsViewModel>();
                if (settings is null || pixelUm <= 0) return;
                CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetRequiredService<ICameraService>()
                    .TryUseGeneration(generation, () => settings.CameraPixelSizeUm = pixelUm);
            });
        }

        private void ResolveImageMetadata(AlpacaCamera dev)
        {
            if (TryResolveBayerPatternFromMetadata(dev, out var metadataPattern, out var metadataDescription))
            {
                effectiveBayerPattern = metadataPattern;
                logger.Info($"Alpaca image metadata selected Bayer pattern '{effectiveBayerPattern}' ({metadataDescription}).");
                return;
            }            
        }        

        private static bool TryResolveBayerPatternFromMetadata(AlpacaCamera dev, out BayerPatternMode pattern, out string description)
        {
            pattern = BayerPatternMode.None;
            description = "";

            if (TryReadPropertyValue(dev, "SensorType", out var sensorTypeValue) && sensorTypeValue is not null)
            {
                var sensorText = sensorTypeValue.ToString() ?? string.Empty;
                var sensorPattern = FitsUtils.ParseBayerPattern(sensorText);
                if (sensorPattern is BayerPatternMode.RGGB or BayerPatternMode.BGGR or BayerPatternMode.GRBG or BayerPatternMode.GBRG)
                {
                    pattern = sensorPattern;
                    description = $"SensorType={sensorText}";
                    return true;
                }

                if (sensorText.Contains("mono", StringComparison.OrdinalIgnoreCase) || sensorText.Contains("monochrome", StringComparison.OrdinalIgnoreCase))
                {
                    pattern = BayerPatternMode.None;
                    description = $"SensorType={sensorText}";
                    return true;
                }
            }

            if (TryReadIntegerProperty(dev, "BayerOffsetX", out var bayerOffsetX) && TryReadIntegerProperty(dev, "BayerOffsetY", out var bayerOffsetY))
            {
                pattern = (bayerOffsetX & 1, bayerOffsetY & 1) switch
                {
                    (0, 0) => BayerPatternMode.RGGB,
                    (1, 0) => BayerPatternMode.GRBG,
                    (0, 1) => BayerPatternMode.GBRG,
                    (1, 1) => BayerPatternMode.BGGR,
                    _ => BayerPatternMode.None
                };

                description = $"BayerOffsetX={bayerOffsetX}, BayerOffsetY={bayerOffsetY}";
                return true;
            }

            return false;
        }

        private static bool TryReadPropertyValue(object source, string propertyName, out object? value)
        {
            value = null;

            var property = source.GetType().GetProperty(propertyName);
            if (property is null || property.GetIndexParameters().Length != 0)
            {
                return false;
            }

            try
            {
                value = property.GetValue(source);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadIntegerProperty(object source, string propertyName, out int value)
        {
            value = 0;
            if (!TryReadPropertyValue(source, propertyName, out var boxed) || boxed is null)
            {
                return false;
            }

            try
            {
                value = Convert.ToInt32(boxed);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void DisposeQuietly(AlpacaCamera dev)
        {
            try
            {
                dev.Dispose();
            }
            catch (Exception ex)
            {
                logger.Warn($"Alpaca device dispose failed: {ex.Message}");
            }
        }

        private async Task Stop()
        {
            var source = cts;
            var task = loop;
            var dev = device;
            cts = null;
            loop = null;

            if (source is null && dev is null)
            {
                return;
            }

            source?.Cancel();

            try
            {
                if (task is not null)
                {
                    await task;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.Warn($"Alpaca capture loop ended with error: {ex.Message}");
            }

            source?.Dispose();
            if (dev is not null)
            {
                // Stopping capture leaves the device connected; connecting and disconnecting is an explicit user action.
                device = null;
                DisposeQuietly(dev);
            }
        }

        public void SetControl(ControlType controlName, double value)
        {
            lock (sync)
            {
                switch (controlName)
                {
                    case ControlType.Binning:
                        requestedBin = Math.Max(1, (int)Math.Round(value));
                        break;
                    case ControlType.Gain:
                        requestedGain = value;
                        break;
                    case ControlType.ExposureTime:
                        requestedExposureSec = Math.Max(0.001, value);
                        break;
                }
            }
        }

        private static int GetMaxSupportedBin(AlpacaCamera dev)
        {
            var maxBin = 1;

            try
            {
                if (dev.CanAsymmetricBin)
                {
                    maxBin = Math.Max(1, Math.Min((int)dev.MaxBinX, (int)dev.MaxBinY));
                }
                else
                {
                    maxBin = Math.Max(1, (int)dev.MaxBinX);
                }
            }
            catch
            {
            }

            if (maxBin > 1)
            {
                return maxBin;
            }

            // If MaxBin properties failed or reported <= 1, check CanAsymmetricBin or probe
            short originalX = 1;
            short originalY = 1;
            try { originalX = dev.BinX; } catch { return 1; } // If BinX read fails, camera does not support binning
            try { originalY = dev.BinY; } catch { }

            try
            {
                for (short probe = 2; probe <= MaxFallbackProbeBin; probe++)
                {
                    try
                    {
                        dev.BinX = probe;
                        dev.BinY = probe;

                        if (dev.BinX == probe && dev.BinY == probe)
                        {
                            maxBin = probe;
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            }
            finally
            {
                try { dev.BinX = originalX; } catch { }
                try { dev.BinY = originalY; } catch { }
            }

            return Math.Max(1, maxBin);
        }

        private void ApplyBinningAndFullFrameRoi(AlpacaCamera dev, int bin)
        {
            int safeBin = Math.Max(1, bin);

            try { dev.StartX = 0; } catch { }
            try { dev.StartY = 0; } catch { }

            // Only attempt setting binning if bin > 1 or if BinX is not already 1
            bool skipBinSetting = false;
            try
            {
                if (safeBin == 1 && dev.BinX == 1 && dev.BinY == 1)
                {
                    skipBinSetting = true;
                }
            }
            catch
            {
                // If reading BinX fails, device does not support binning properties
                if (safeBin == 1) skipBinSetting = true;
            }

            if (!skipBinSetting)
            {
                try { dev.BinX = (short)safeBin; } catch { if (safeBin > 1) throw; }
                try { dev.BinY = (short)safeBin; } catch { if (safeBin > 1) throw; }
            }

            try { dev.StartX = 0; } catch { }
            try { dev.StartY = 0; } catch { }

            int sensorWidth = 0;
            int sensorHeight = 0;
            try { sensorWidth = dev.CameraXSize; } catch { }
            try { sensorHeight = dev.CameraYSize; } catch { }

            int binnedWidth = sensorWidth > 0 && safeBin > 1 ? Math.Max(1, sensorWidth / safeBin) : sensorWidth;
            int binnedHeight = sensorHeight > 0 && safeBin > 1 ? Math.Max(1, sensorHeight / safeBin) : sensorHeight;

            int targetNumX = driverPrefersBinnedRoi ? binnedWidth : sensorWidth;
            int targetNumY = driverPrefersBinnedRoi ? binnedHeight : sensorHeight;

            if (targetNumX > 0)
            {
                SetRoiDimensionToFullFrame(value => dev.NumX = value, targetNumX, binnedWidth, "NumX");
            }
            if (targetNumY > 0)
            {
                SetRoiDimensionToFullFrame(value => dev.NumY = value, targetNumY, binnedHeight, "NumY");
            }
        }

        private void SetRoiDimensionToFullFrame(Action<int> setter, int targetSize, int binnedSize, string propertyName)
        {
            if (targetSize <= 0)
            {
                return;
            }

            try
            {
                setter(targetSize);
            }
            catch (ASCOM.InvalidValueException ex)
            {
                driverPrefersBinnedRoi = true;
                int target = TryParseValidRange(ex.Message, out var min, out var max)
                    ? Math.Max(1, max)
                    : Math.Max(1, binnedSize);

                logger.Warn($"Alpaca camera rejected {propertyName}={targetSize} ({ex.Message}); retrying with {target}.");
                try { setter(target); } catch { }
            }
        }

        private static bool TryParseValidRange(string? message, out int min, out int max)
        {
            min = 0;
            max = 0;

            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            var match = Regex.Match(
                message,
                @"valid\s+range\s+is:\s*(?<min>-?\d+)\s*to\s*(?<max>-?\d+)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            if (!match.Success)
            {
                return false;
            }

            if (!int.TryParse(match.Groups["min"].Value, out min)
                || !int.TryParse(match.Groups["max"].Value, out max))
            {
                return false;
            }

            if (max < min)
            {
                (min, max) = (max, min);
            }

            return true;
        }

        private async Task CaptureLoop(AlpacaCamera dev, CancellationToken ct, long generation)
        {
            long frameSequence = 0;
            int appliedBin = 0;
            int frameBinning = 0;
            double appliedGain = double.NaN;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int bin;
                    double gain;
                    double expSec;
                    lock (sync)
                    {
                        bin = requestedBin;
                        gain = requestedGain;
                        expSec = requestedExposureSec;
                    }

                    if (bin != appliedBin)
                    {
                        try
                        {
                            ApplyBinningAndFullFrameRoi(dev, bin);
                            frameBinning = Math.Max(1, bin);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            frameBinning = 0;
                            logger.Warn($"Alpaca camera rejected binning/subframe settings, continuing with device defaults: {ex.Message}");
                        }
                        appliedBin = bin;
                    }

                    if (gainSupported && gain != appliedGain)
                    {
                        try
                        {
                            dev.Gain = (short)gain;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            logger.Warn($"Alpaca camera failed to apply gain {gain}, continuing with device value: {ex.Message}");
                        }
                        appliedGain = gain;
                    }

                    PublishCaptureProgress(generation, CameraCaptureStage.Exposing, 0, Res("CaptureExposing"), true);
                    bool exposureStarted = false;
                    for (int startAttempt = 1; startAttempt <= 3 && !exposureStarted; startAttempt++)
                    {
                        try
                        {
                            dev.StartExposure(expSec, true);
                            exposureStarted = true;
                        }
                        catch (ASCOM.InvalidValueException ex)
                        {
                            logger.Warn($"Alpaca camera StartExposure failed with ROI error ({ex.Message}). Enabling binned ROI mode and retrying.");
                            driverPrefersBinnedRoi = true;

                            try { dev.StartX = 0; } catch { }
                            try { dev.StartY = 0; } catch { }

                            int sensorWidth = 0;
                            int sensorHeight = 0;
                            try { sensorWidth = dev.CameraXSize; } catch { }
                            try { sensorHeight = dev.CameraYSize; } catch { }

                            int binnedX = sensorWidth > 0 && bin > 1 ? Math.Max(1, sensorWidth / bin) : Math.Max(1, sensorWidth);
                            int binnedY = sensorHeight > 0 && bin > 1 ? Math.Max(1, sensorHeight / bin) : Math.Max(1, sensorHeight);

                            if (TryParseValidRange(ex.Message, out var min, out var max))
                            {
                                if (ex.Message.Contains("NumX", StringComparison.OrdinalIgnoreCase))
                                {
                                    binnedX = Math.Max(1, max);
                                }
                                else if (ex.Message.Contains("NumY", StringComparison.OrdinalIgnoreCase))
                                {
                                    binnedY = Math.Max(1, max);
                                }
                            }

                            try { dev.NumX = binnedX; } catch { }
                            try { dev.NumY = binnedY; } catch { }

                            dev.StartExposure(expSec, true);
                            exposureStarted = true;
                        }
                        catch (System.Net.Http.HttpRequestException ex) when (startAttempt < 3 && !ct.IsCancellationRequested)
                        {
                            logger.Warn($"Alpaca camera StartExposure network glitch (attempt {startAttempt}/3): {ex.Message}. Retrying...");
                            await Task.Delay(250, ct);
                        }
                    }

                    var exposureStart = Stopwatch.GetTimestamp();
                    var nextExposureUpdate = exposureStart;
                    var exposureDurationSec = Math.Max(0.001, expSec);
                    var exposureUpdateStep = Math.Max(1L, Stopwatch.Frequency / 10L);

                    while (!dev.ImageReady)
                    {
                        var now = Stopwatch.GetTimestamp();
                        if (now >= nextExposureUpdate)
                        {
                            var elapsed = Stopwatch.GetElapsedTime(exposureStart, now).TotalSeconds;
                            var progress = Math.Clamp(elapsed / exposureDurationSec, 0d, 0.98d);
                            PublishCaptureProgress(generation, CameraCaptureStage.Exposing, progress, Res("CaptureExposingProgress").F(elapsed, exposureDurationSec), true);
                            nextExposureUpdate = now + exposureUpdateStep;
                        }

                        await Task.Delay(20, ct);
                    }

                    PublishCaptureProgress(generation, CameraCaptureStage.Exposing, 1, Res("CaptureExposureComplete"), true);

                    Array? imageData = null;
                    PublishCaptureProgress(generation, CameraCaptureStage.Downloading, 0, Res("CaptureDownloadingImage"), true);
                    for (int readAttempt = 1; readAttempt <= 3; readAttempt++)
                    {
                        PublishCaptureProgress(generation, CameraCaptureStage.Downloading, (readAttempt - 1) / 3d, Res("CaptureDownloadingAttempt").F(readAttempt, 3), true);
                        try
                        {
                            var downloadStart = Stopwatch.GetTimestamp();
                            var readTask = Task.Run(() => dev.ImageArray as Array, ct);

                            imageData = await AwaitDownloadAsync(readTask, () =>
                            {
                                var elapsedMs = Stopwatch.GetElapsedTime(downloadStart).TotalMilliseconds;
                                var animated = ((elapsedMs % 1000d) / 1000d) * 0.8d + 0.1d;
                                PublishCaptureProgress(
                                    generation,
                                    CameraCaptureStage.Downloading,
                                    animated,
                                    Res("CaptureDownloadingAttemptElapsed").F(readAttempt, 3, elapsedMs),
                                    true);
                            }, ct);
                            break;
                        }
                        catch (ASCOM.DriverException ex) when (IsNoImageAvailable(ex))
                        {
                            logger.Warn($"Alpaca camera reported ImageReady but no image was available, restarting exposure: {ex.Message}");
                            imageData = null;
                            break;
                        }
                    }

                    if (imageData is null)
                    {
                        PublishCaptureProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureWaitingForNextFrame"), false);
                        await Task.Delay(100, ct);
                        continue;
                    }

                    PublishCaptureProgress(generation, CameraCaptureStage.Downloading, 1, Res("CaptureDownloadComplete"), true);

                    PublishCaptureProgress(generation, CameraCaptureStage.Processing, 0, Res("CaptureProcessingFrame"), true);
                    using var frame = FitsUtils.ToFrame(imageData, effectiveBayerPattern);
                    PublishCaptureProgress(generation, CameraCaptureStage.Processing, 1, Res("CaptureFrameReady"), frame is not null);
                    if (frame is not null)
                    {
                        frameSequence = checked(frameSequence + 1);
                        WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation, sequence: frameSequence, binning: frameBinning));
                    }
                    else
                    {
                        PublishCaptureProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureWaitingForNextFrame"), false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                try { dev.AbortExposure(); } catch { }
                PublishCaptureProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureStopped"), false);
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Alpaca capture loop failed");
                PublishCaptureProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureFailed"), false);
                CommunityToolkit.Mvvm.DependencyInjection.Ioc.Default.GetRequiredService<ICameraService>().ReportCaptureFailure(generation);
            }
        }

        internal static async Task<T> AwaitDownloadAsync<T>(Task<T> download, Action progress, CancellationToken ct)
        {
            try
            {
                while (!download.IsCompleted)
                {
                    progress();
                    await Task.Delay(50, ct);
                }
            }
            finally
            {
                // The synchronous driver call cannot be cancelled once it has started.
                await download;
            }

            ct.ThrowIfCancellationRequested();
            return await download;
        }

        private static void PublishCaptureProgress(long generation, CameraCaptureStage stage, double progress, string status, bool isActive)
        {
            WeakReferenceMessenger.Default.Send(new CameraCaptureProgressMessage(
                new CameraCaptureProgress(stage, Math.Clamp(progress, 0, 1), status, isActive), generation));
        }

        private static bool IsNoImageAvailable(ASCOM.DriverException ex)
        {
            return ex.Message.Contains("No image available", StringComparison.OrdinalIgnoreCase);
        }        
    }
}
