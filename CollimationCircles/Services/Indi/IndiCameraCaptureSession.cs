using CollimationCircles.Devices;
using CollimationCircles.Extensions;
using CollimationCircles.Helper;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

internal static class IndiCameraIdentity
{
    public const string ImageStreamId = "image";

    public static ImageSourceIdentity.DeviceSource ImageSource(Camera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        return new ImageSourceIdentity.DeviceSource(
            new DeviceIdentity(IndiDeviceProvider.Identity(camera.ServerAddress, camera.ServerPort), camera.Name), ImageStreamId);
    }
}

// Opens image sessions for cameras on an INDI server that is already connected; the session never connects the server or the device itself.
internal sealed class IndiImageSourceProvider(IIndiServerService servers) : IImageSourceProvider
{
    public string ProviderId => IndiDeviceProvider.Id;

    public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (identity is not ImageSourceIdentity.DeviceSource source || source.StreamId != IndiCameraIdentity.ImageStreamId ||
            source.Device.Connection.ProviderId != ProviderId ||
            !Uri.TryCreate(source.Device.Connection.ConnectionId, UriKind.Absolute, out var uri))
            throw new ArgumentException("Unknown INDI image source.", nameof(identity));

        var connection = servers.GetConnection(uri.Host, uri.Port) as IndiConnection;
        if (connection is null || connection.Connection != source.Device.Connection)
            throw new InvalidOperationException("The INDI server of the camera is not connected.");
        return Task.FromResult<IImageSourceSession>(new IndiCameraCaptureSession(source, connection));
    }
}

// Takes exposures one after another and publishes each image as a frame. Stopping aborts the running exposure at once and leaves the device connected.
internal sealed class IndiCameraCaptureSession(ImageSourceIdentity.DeviceSource source, IndiConnection connection) : IImageSourceSession, ICameraImageSession
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    private const string Exposure = "CCD_EXPOSURE";
    private const string ExposureValue = "CCD_EXPOSURE_VALUE";
    private const string Binning = "CCD_BINNING";
    private const double FallbackMinimumExposure = 0.001;
    private const double FallbackMaximumExposure = 3600;

    private static string Res(string key) => Ioc.Default.GetRequiredService<IResourceService>().TryGetString(key);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private bool requiresStop;
    private bool disposed;
    private CancellationTokenSource? cts;
    private Task? loop;
    private CameraControlCapabilities? capabilities;
    private GainControl? gain;
    private int requestedBin = CameraControlDefaults.DefaultBinning;
    private double requestedGain;
    private double requestedExposure = CameraControlDefaults.DefaultExposureSeconds;

    // Where the driver keeps its gain: the property and element to write.
    private sealed record GainControl(string Property, string Element);

    internal TimeSpan TransferTimeout { get; set; } = TimeSpan.FromSeconds(120);

    private DeviceIdentity Device => source.Device;

    public ImageSourceIdentity Identity => source;

    // INDI devices are addressed by name; there is no device number.
    public int DeviceNumber => 0;

    public CameraControlCapabilities Capabilities
    {
        get { lock (sync) return capabilities ?? throw new InvalidOperationException("The INDI camera has not been started."); }
    }

    public async Task StartAsync(long generation, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (requiresStop) throw new InvalidOperationException("The INDI camera must be stopped before it can be started again.");
            requiresStop = true;
            await Start(generation, cancellationToken).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!requiresStop) return;
            await Stop().ConfigureAwait(false);
            requiresStop = false;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            if (requiresStop)
            {
                await Stop().ConfigureAwait(false);
                requiresStop = false;
            }
            disposed = true;
        }
        finally { gate.Release(); }
    }

    public void SetControl(ControlType controlType, double value)
    {
        lock (sync)
        {
            switch (controlType)
            {
                case ControlType.Binning:
                    requestedBin = Math.Max(1, (int)Math.Round(value));
                    break;
                case ControlType.Gain:
                    requestedGain = value;
                    break;
                case ControlType.ExposureTime:
                    requestedExposure = Math.Max(FallbackMinimumExposure, value);
                    break;
            }
        }
    }

    private async Task Start(long generation, CancellationToken cancellationToken)
    {
        if (!connection.TryGetKind(Device, out var kind) || kind != DeviceKind.Camera)
            throw new DeviceStatusException($"INDI device '{Device.SourceId}' is not a camera.");
        if (!await connection.ReadConnectionAsync(Device, cancellationToken).ConfigureAwait(false))
            throw new DeviceStatusException($"INDI camera '{Device.SourceId}' is not connected.");

        var exposure = connection.TryGetProperty(Device, Exposure)
            ?? throw new DeviceStatusException($"INDI camera '{Device.SourceId}' cannot take exposures.");
        var found = FindGain();
        var built = BuildCapabilities(exposure, found);
        lock (sync)
        {
            gain = found?.Control;
            capabilities = built;
            var defaults = CameraControlDefaults.From(built);
            requestedBin = defaults.Binning;
            requestedGain = defaults.Gain;
            requestedExposure = defaults.ExposureSeconds;
        }

        await connection.EnableBlobsAsync(Device, true, cancellationToken).ConfigureAwait(false);
        await PrepareTransferAsync(cancellationToken).ConfigureAwait(false);
        PublishCameraScale(generation);

        var tokenSource = cts = new CancellationTokenSource();
        loop = Task.Run(() => CaptureLoop(generation, tokenSource.Token), CancellationToken.None);
    }

    private (GainControl Control, IndiProperty Property)? FindGain()
    {
        foreach (var (property, element) in new[] { ("CCD_GAIN", "GAIN"), ("CCD_CONTROLS", "Gain") })
        {
            if (connection.TryGetProperty(Device, property) is { } found && found.Numbers.ContainsKey(element))
                return (new GainControl(property, element), found);
        }
        return null;
    }

    private CameraControlCapabilities BuildCapabilities(IndiProperty exposure, (GainControl Control, IndiProperty Property)? found)
    {
        var minimum = exposure.Minimums.GetValueOrDefault(ExposureValue, FallbackMinimumExposure);
        var maximum = exposure.Maximums.GetValueOrDefault(ExposureValue, FallbackMaximumExposure);
        if (maximum <= minimum) (minimum, maximum) = (FallbackMinimumExposure, FallbackMaximumExposure);

        var maxBinning = 1;
        if (connection.TryGetProperty(Device, Binning) is { } binning && binning.Maximums.GetValueOrDefault("HOR_BIN") >= 1)
            maxBinning = Math.Max(1, (int)Math.Min(binning.Maximums["HOR_BIN"], binning.Maximums.GetValueOrDefault("VER_BIN", binning.Maximums["HOR_BIN"])));

        CameraGainRange? range = null;
        if (found is { } gainFound)
        {
            var element = gainFound.Control.Element;
            var current = (int)Math.Round(gainFound.Property.Numbers[element]);
            var low = (int)Math.Ceiling(gainFound.Property.Minimums.GetValueOrDefault(element, current));
            var high = (int)Math.Floor(gainFound.Property.Maximums.GetValueOrDefault(element, current));
            if (high > low) range = new CameraGainRange(low, high, Math.Clamp(current, low, high));
        }

        return new CameraControlCapabilities(maxBinning, range, new CameraExposureRange(minimum, maximum));
    }

    // Images must reach this client, and FITS is the one format the app can read for every driver.
    private async Task PrepareTransferAsync(CancellationToken cancellationToken)
    {
        if (connection.TryGetProperty(Device, "UPLOAD_MODE") is { } upload && upload.Switches.TryGetValue("UPLOAD_CLIENT", out var client) && !client)
            await TrySendSwitchAsync("UPLOAD_MODE", "UPLOAD_CLIENT", cancellationToken).ConfigureAwait(false);
        if (connection.TryGetProperty(Device, "CCD_TRANSFER_FORMAT") is { } format && format.Switches.TryGetValue("FORMAT_FITS", out var fits) && !fits)
            await TrySendSwitchAsync("CCD_TRANSFER_FORMAT", "FORMAT_FITS", cancellationToken).ConfigureAwait(false);
    }

    private async Task TrySendSwitchAsync(string property, string element, CancellationToken cancellationToken)
    {
        try
        {
            await connection.SendSwitchesAsync(Device, property, new Dictionary<string, bool> { [element] = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warn(ex, "Could not set {0}.{1} on INDI camera {2}.", property, element, Device.SourceId);
        }
    }

    private void PublishCameraScale(long generation)
    {
        var info = connection.TryGetProperty(Device, "CCD_INFO");
        var pixelUm = info is null ? 0 : info.Numbers.GetValueOrDefault("CCD_PIXEL_SIZE", info.Numbers.GetValueOrDefault("CCD_PIXEL_SIZE_X"));
        int bin;
        lock (sync) bin = requestedBin;
        logger.Info($"INDI camera pixel size={pixelUm} um, binning={bin}");
        if (pixelUm <= 0) return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var settings = Ioc.Default.GetService<CollimationCircles.ViewModels.SettingsViewModel>();
            if (settings is null) return;
            Ioc.Default.GetRequiredService<ICameraService>().TryUseGeneration(generation, () => settings.CameraPixelSizeUm = pixelUm);
        });
    }

    private async Task Stop()
    {
        var running = cts;
        var task = loop;
        cts = null;
        loop = null;
        running?.Cancel();
        try
        {
            if (task is not null) await task.ConfigureAwait(false);
        }
        finally
        {
            running?.Dispose();
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await connection.EnableBlobsAsync(Device, false, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Debug(ex, "Could not turn off image delivery for INDI camera {0}.", Device.SourceId);
        }
    }

    private async Task CaptureLoop(long generation, CancellationToken cancellationToken)
    {
        long sequence = 0;
        var appliedBin = 0;
        var frameBinning = 0;
        var appliedGain = double.NaN;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int bin;
                double requestedGainNow, seconds;
                GainControl? gainControl;
                lock (sync)
                {
                    bin = requestedBin;
                    requestedGainNow = requestedGain;
                    seconds = requestedExposure;
                    gainControl = gain;
                }

                if (bin != appliedBin)
                {
                    var accepted = await TrySendNumbersAsync(Binning, new Dictionary<string, double> { ["HOR_BIN"] = bin, ["VER_BIN"] = bin }, cancellationToken).ConfigureAwait(false);
                    frameBinning = accepted ? bin : 0;
                    appliedBin = bin;
                }
                if (gainControl is not null && requestedGainNow != appliedGain)
                {
                    await TrySendNumbersAsync(gainControl.Property, new Dictionary<string, double> { [gainControl.Element] = requestedGainNow }, cancellationToken).ConfigureAwait(false);
                    appliedGain = requestedGainNow;
                }

                PublishProgress(generation, CameraCaptureStage.Exposing, 0, Res("CaptureExposing"), true);
                var blob = await connection.ExposeAsync(Device, seconds, TransferTimeout, (remaining, exposed) =>
                {
                    if (exposed)
                        PublishProgress(generation, CameraCaptureStage.Downloading, 0.5, Res("CaptureDownloadingImage"), true);
                    else
                    {
                        var elapsed = Math.Clamp(seconds - remaining, 0, seconds);
                        PublishProgress(generation, CameraCaptureStage.Exposing, Math.Min(elapsed / seconds, 0.98), Res("CaptureExposingProgress").F(elapsed, seconds), true);
                    }
                }, cancellationToken).ConfigureAwait(false);

                PublishProgress(generation, CameraCaptureStage.Processing, 0, Res("CaptureProcessingFrame"), true);
                using var frame = await Task.Run(() => Decode(blob), CancellationToken.None).ConfigureAwait(false);
                PublishProgress(generation, CameraCaptureStage.Processing, 1, Res("CaptureFrameReady"), frame is not null);
                if (frame is null) continue;
                cancellationToken.ThrowIfCancellationRequested();
                sequence = checked(sequence + 1);
                WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation, sequence: sequence, binning: frameBinning));
            }
        }
        catch (OperationCanceledException)
        {
            PublishProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureStopped"), false);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "INDI capture loop failed");
            PublishProgress(generation, CameraCaptureStage.Idle, 0, Res("CaptureFailed"), false);
            Ioc.Default.GetRequiredService<ICameraService>().ReportCaptureFailure(generation);
        }
    }

    private async Task<bool> TrySendNumbersAsync(string property, IReadOnlyDictionary<string, double> values, CancellationToken cancellationToken)
    {
        try
        {
            await connection.SendNumbersAsync(Device, property, values, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not System.IO.IOException)
        {
            logger.Warn(ex, "INDI camera {0} rejected {1}; continuing with the device value.", Device.SourceId, property);
            return false;
        }
    }

    internal static Mat? Decode(IndiBlob blob)
    {
        if (IndiFitsReader.IsFits(blob.Data))
        {
            var image = IndiFitsReader.Read(blob.Data);
            return FitsUtils.ToFrame(image.Data, FitsUtils.ParseBayerPattern(image.BayerPattern));
        }

        var decoded = Cv2.ImDecode(blob.Data, ImreadModes.AnyColor | ImreadModes.AnyDepth);
        if (decoded.Empty())
        {
            decoded.Dispose();
            throw new InvalidOperationException($"The INDI camera sent an image in an unsupported format '{blob.Format}'.");
        }
        if (decoded.Depth() == MatType.CV_8U) return decoded;

        using (decoded)
        {
            var normalized = new Mat();
            Cv2.Normalize(decoded, normalized, 0, 255, NormTypes.MinMax, MatType.CV_8U);
            return normalized;
        }
    }

    private static void PublishProgress(long generation, CameraCaptureStage stage, double progress, string status, bool isActive) =>
        WeakReferenceMessenger.Default.Send(new CameraCaptureProgressMessage(
            new CameraCaptureProgress(stage, Math.Clamp(progress, 0, 1), status, isActive), generation));
}
