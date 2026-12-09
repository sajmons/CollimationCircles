using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Input;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private readonly IDeviceStatusService deviceStatusService;
        private readonly ConditionalWeakTable<DiscoveredDevice, SemaphoreSlim> deviceStatusLocks = new();
        private CancellationTokenSource? deviceStatusCancellation;
        private readonly HashSet<DiscoveredDevice> identityChangeWarnings = new();

        private void SelectedDevice_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(DiscoveredDevice.CanOperate))
            {
                return;
            }

            if (ReferenceEquals(sender, SelectedCamera))
            {
                OnPropertyChanged(nameof(CanControlCamera));
                PlayPauseCommand.NotifyCanExecuteChanged();
                BinningIncreaseCommand.NotifyCanExecuteChanged();
                BinningDecreaseCommand.NotifyCanExecuteChanged();
                ResetControlsCommand.NotifyCanExecuteChanged();
            }
            if (ReferenceEquals(sender, SelectedTelescopeMount))
            {
                if (SelectedTelescopeMount?.CanOperate is not true && (telescopeMotionStartInProgress != 0 || IsTelescopeMoving))
                {
                    _ = StopTelescopeMotion();
                }
                OnPropertyChanged(nameof(CanControlTelescope));
                OnPropertyChanged(nameof(CanHoldTelescopeDirection));
                StartTelescopeMotionCommand.NotifyCanExecuteChanged();
                StopTelescopeMotionCommand.NotifyCanExecuteChanged();
            }
            if (ReferenceEquals(sender, SelectedFocuser))
            {
                OnPropertyChanged(nameof(CanControlFocuser));
                OnPropertyChanged(nameof(CanMoveFocuser));
                OnPropertyChanged(nameof(CanHaltFocuser));
            }
        }

        private void ReportIdentityChangeManualStop(DiscoveredDevice device, string titleKey)
        {
            device.OperationError = true;
            if (identityChangeWarnings.Add(device))
                notificationService.ShowError(ResSvc.TryGetString(titleKey), ResSvc.TryGetString("DeviceIdentityChangedManualStop"));
        }

        [RelayCommand(AllowConcurrentExecutions = true)]
        private Task ConnectDeviceAsync(DiscoveredDevice? device) => ChangeGroupConnectionAsync(device, true);

        [RelayCommand(AllowConcurrentExecutions = true)]
        private Task DisconnectDeviceAsync(DiscoveredDevice? device) => ChangeGroupConnectionAsync(device, false);

        private const int ConnectionConfirmationAttempts = 4;

        internal TimeSpan DeviceConnectionConfirmationDelay { get; set; } = TimeSpan.FromSeconds(1);

        private async Task SetDeviceConnectionAsync(DiscoveredDevice device, bool connect)
        {
            if (connect ? !device.CanChangeConnection : !device.IsConnected || !device.CanDisconnect)
            {
                return;
            }

            if (device is Camera { APIType: APIType.ScreenCapture })
            {
                device.OperationError = false;
                device.StatusError = false;
                device.ConnectionStatus = connect;
                return;
            }

            if (!IsServerConnected || deviceStatusCancellation is null)
            {
                return;
            }
            DeviceStatusKind type = device switch
            {
                TelescopeMount => DeviceStatusKind.Telescope,
                Focuser => DeviceStatusKind.Focuser,
                Camera camera when camera.APIType is APIType.Alpaca => DeviceStatusKind.Camera,
                _ => throw new InvalidOperationException("Unsupported device type.")
            };
            string address = AlpacaServerAddress.Trim();
            int port = AlpacaServerPort;
            var token = deviceStatusCancellation.Token;
            var deviceLock = deviceStatusLocks.GetValue(device, _ => new SemaphoreSlim(1, 1));
            bool lockHeld = false;
            bool connectionRead = false;
            bool commandStarted = false;
            device.ConnectionChangeInProgress = true;
            device.OperationError = false;
            try
            {
                await deviceLock.WaitAsync(token);
                lockHeld = true;
                var (deviceNumber, endpointRevision) = device.CaptureEndpoint();
                commandStarted = true;
                await deviceStatusService.SetConnectionAsync(address, port, type, deviceNumber, connect, token);
                token.ThrowIfCancellationRequested();
                if (!device.IsCurrentEndpoint(endpointRevision))
                    throw new DeviceStatusException("Device endpoint changed during connection request.");
                bool observedConnection = await deviceStatusService.ReadConnectionAsync(address, port, type, deviceNumber, token);
                token.ThrowIfCancellationRequested();
                // INDI-based servers apply the connection change asynchronously, so a mismatch right after the request is not yet a refusal.
                for (int attempt = 0; attempt < ConnectionConfirmationAttempts && observedConnection != connect; attempt++)
                {
                    await Task.Delay(DeviceConnectionConfirmationDelay, token);
                    observedConnection = await deviceStatusService.ReadConnectionAsync(address, port, type, deviceNumber, token);
                    token.ThrowIfCancellationRequested();
                }
                if (!device.TryUseEndpoint(endpointRevision, () => device.ConnectionStatus = observedConnection))
                    throw new DeviceStatusException("Device endpoint changed during connection confirmation.");
                connectionRead = true;
                if (device.ConnectionStatus != connect)
                {
                    throw new DeviceStatusException($"Device reported connected={device.ConnectionStatus} after requesting connected={connect}.");
                }
                device.ActivityInProgress = false;
                device.StatusError = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (commandStarted && !connectionRead)
                {
                    device.ConnectionStatus = null;
                    device.OperationError = true;
                    logger.Warn("Connection change cancelled before confirmation for {0} device {1}.", type, device.DeviceNumber);
                }
            }
            catch (DeviceStatusException ex)
            {
                logger.Warn(ex, "Could not {0} Alpaca {1} device {2}.", connect ? "connect" : "disconnect", type, device.DeviceNumber);
                if (!connectionRead)
                {
                    device.ConnectionStatus = null;
                }
                device.OperationError = true;
                notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString(connect ? "AlpacaDeviceConnectionFailure" : "AlpacaDeviceDisconnectionFailure"));
            }
            finally
            {
                if (lockHeld)
                {
                    deviceLock.Release();
                }
                device.ConnectionChangeInProgress = false;
            }
        }

        private void UpdateDeviceStatusMonitoring(bool connected)
        {
            deviceStatusCancellation?.Cancel();
            deviceStatusCancellation?.Dispose();
            deviceStatusCancellation = null;

            if (connected)
            {
                deviceStatusCancellation = new CancellationTokenSource();
                _ = MonitorDeviceStatusAsync(AlpacaServerAddress.Trim(), AlpacaServerPort, deviceStatusCancellation.Token);
                _ = MonitorTelescopeCoordinatesAsync(deviceStatusCancellation.Token);
            }
        }

        private async Task MonitorDeviceStatusAsync(string address, int port, CancellationToken token)
        {
            try
            {
                // Outstanding reads retain their per-device locks after monitor cancellation.
                // Alpaca servers such as indi_alpaca_server handle one request at a time and stall on parallel ones.
                var concurrency = new SemaphoreSlim(1);
                while (true)
                {
                    await deviceGroupGate.WaitAsync(token);
                    try
                    {
                        var devices = TelescopeMounts.Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Telescope))
                            .Concat(AlpacaCameras.Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Camera)))
                            .Concat(Focusers.Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Focuser)))
                            .ToArray();
                        var pending = Task.WhenAll(devices.Select(device => RefreshDeviceStatusAsync(device.Device, device.Type, address, port, concurrency, token)));
                        _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        await pending.WaitAsync(token);
                        token.ThrowIfCancellationRequested();
                        await ReconcileConnectedDevicesAsync();
                    }
                    finally
                    {
                        deviceGroupGate.Release();
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private async Task RefreshDeviceStatusAsync(DiscoveredDevice device, DeviceStatusKind type, string address, int port, SemaphoreSlim concurrency, CancellationToken token)
        {
            await concurrency.WaitAsync(token);
            var deviceLock = deviceStatusLocks.GetValue(device, _ => new SemaphoreSlim(1, 1));
            bool lockHeld = false;
            bool connectionRead = false;
            long? requestedEndpointRevision = null;
            try
            {
                await deviceLock.WaitAsync(token);
                lockHeld = true;
                var (deviceNumber, endpointRevision) = device.CaptureEndpoint();
                requestedEndpointRevision = endpointRevision;
                bool isConnected = await deviceStatusService.ReadConnectionAsync(address, port, type, deviceNumber, token);
                token.ThrowIfCancellationRequested();
                if (!device.TryUseEndpoint(endpointRevision, () => device.ConnectionStatus = isConnected)) return;
                connectionRead = true;
                bool busy = false;
                if (isConnected)
                {
                    busy = await deviceStatusService.ReadActivityAsync(address, port, type, deviceNumber, token);
                    // Servers can keep reporting an exposure state after capture stopped, so a camera is busy only while the app captures.
                    if (device is Camera camera && !camera.IsPlaying) busy = false;
                }

                token.ThrowIfCancellationRequested();
                device.TryUseEndpoint(endpointRevision, () =>
                {
                    device.ActivityInProgress = busy;
                    device.StatusError = false;
                });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (DeviceStatusException ex)
            {
                logger.Warn(ex, "Could not read status for Alpaca {0} device {1}.", type, device.DeviceNumber);
                token.ThrowIfCancellationRequested();
                if (requestedEndpointRevision is long revision)
                {
                    device.TryUseEndpoint(revision, () =>
                    {
                        if (!connectionRead) device.ConnectionStatus = null;
                        device.StatusError = true;
                    });
                }
            }
            finally
            {
                if (lockHeld)
                {
                    deviceLock.Release();
                }
                concurrency.Release();
            }
        }

    }
}
