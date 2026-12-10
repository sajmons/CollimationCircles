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
        private readonly HashSet<DiscoveredDevice> identityChangeWarnings = new();
        private readonly ConditionalWeakTable<DiscoveredDevice, int[]> contradictingConnectionReads = new();

        // Some servers answer from several processes with separate state, so a single read must not drop a known connection.
        private const int ConnectionChangeConfirmations = 3;

        private bool ConfirmPolledConnection(DiscoveredDevice device, bool observed)
        {
            var counter = contradictingConnectionReads.GetValue(device, _ => new int[1]);
            if (device.ConnectionStatus is not true || observed)
            {
                counter[0] = 0;
                return observed;
            }
            if (++counter[0] < ConnectionChangeConfirmations)
            {
                return true;
            }
            counter[0] = 0;
            return observed;
        }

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
                logger.Warn("Cannot {0} device {1} now: connected={2}, activity={3}, local operation={4}, change in progress={5}.",
                    connect ? "connect" : "disconnect", device.Name, device.ConnectionStatus, device.ActivityInProgress, device.LocalOperationInProgress, device.ConnectionChangeInProgress);
                return;
            }

            if (device is Camera { APIType: APIType.ScreenCapture })
            {
                device.OperationError = false;
                device.StatusError = false;
                device.ConnectionStatus = connect;
                return;
            }

            if (device.IsIndi)
            {
                await SetIndiDeviceConnectionAsync(device, connect);
                return;
            }

            var server = ServerOf(device);
            if (server is not { IsConnected: true, MonitorCancellation: { } monitorCancellation })
            {
                logger.Warn("Cannot {0} device {1}: its server connection is not active (server found={2}).", connect ? "connect" : "disconnect", device.Name, server is not null);
                return;
            }
            DeviceStatusKind type = device switch
            {
                TelescopeMount => DeviceStatusKind.Telescope,
                Focuser => DeviceStatusKind.Focuser,
                Camera camera when camera.APIType is APIType.Alpaca => DeviceStatusKind.Camera,
                _ => throw new InvalidOperationException("Unsupported device type.")
            };
            string address = server.TrimmedAddress;
            int port = server.Port;
            var token = monitorCancellation.Token;
            var deviceLock = deviceStatusLocks.GetValue(device, _ => new SemaphoreSlim(1, 1));
            bool lockHeld = false;
            bool connectionRead = false;
            bool commandStarted = false;
            bool disconnectRefused = false;
            device.ConnectionChangeInProgress = true;
            device.OperationError = false;
            try
            {
                await deviceLock.WaitAsync(token);
                lockHeld = true;
                var (deviceNumber, endpointRevision) = device.CaptureEndpoint();
                commandStarted = true;
                logger.Info("Requesting {0} of Alpaca {1} device {2} on {3}:{4}.", connect ? "connect" : "disconnect", type, deviceNumber, address, port);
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
                    disconnectRefused = !connect;
                    throw new DeviceStatusException($"Device reported connected={device.ConnectionStatus} after requesting connected={connect}.");
                }
                device.ActivityInProgress = false;
                device.StatusError = false;
                reconcileDisconnectFailures.Remove(device);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (commandStarted && !connectionRead)
                {
                    device.ConnectionStatus = null;
                    device.OperationError = true;
                    logger.Warn("Connection change cancelled before confirmation for {0} device {1}.", type, device.DeviceNumber);
                }
                else
                {
                    logger.Warn("Connection change for {0} device {1} was cancelled (command started={2}, state read={3}).", type, device.DeviceNumber, commandStarted, connectionRead);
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
                if (disconnectRefused)
                {
                    reconcileDisconnectFailures.AddOrUpdate(device, new StrongBox<long>(RefusedDisconnect));
                }
                notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"),
                    ResSvc.TryGetString(connect ? "AlpacaDeviceConnectionFailure" : disconnectRefused ? "AlpacaDeviceDisconnectRefused" : "AlpacaDeviceDisconnectionFailure"));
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

        private void UpdateServerMonitoring(AlpacaServerItem server, bool connected)
        {
            server.MonitorCancellation?.Cancel();
            server.MonitorCancellation?.Dispose();
            server.MonitorCancellation = null;

            if (connected && server.IsIndi)
            {
                var cancellation = new CancellationTokenSource();
                server.MonitorCancellation = cancellation;
                _ = MonitorTelescopeCoordinatesAsync(server.TrimmedAddress, server.Port, cancellation.Token);
            }
            else if (connected && server.IsAlpaca)
            {
                var cancellation = new CancellationTokenSource();
                server.MonitorCancellation = cancellation;
                _ = MonitorDeviceStatusAsync(server.TrimmedAddress, server.Port, cancellation.Token);
                _ = MonitorTelescopeCoordinatesAsync(server.TrimmedAddress, server.Port, cancellation.Token);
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
                        var devices = TelescopeMounts.Where(device => device.IsOnServer(address, port)).Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Telescope))
                            .Concat(AlpacaCameras.Where(device => device.IsOnServer(address, port)).Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Camera)))
                            .Concat(Focusers.Where(device => device.IsOnServer(address, port)).Select(device => (Device: (DiscoveredDevice)device, Type: DeviceStatusKind.Focuser)))
                            .ToArray();
                        var pending = Task.WhenAll(devices.Select(device => RefreshDeviceStatusAsync(device.Device, device.Type, address, port, concurrency, token)));
                        _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        await pending.WaitAsync(token);
                        token.ThrowIfCancellationRequested();
                        await ReconcileConnectedDevicesAsync();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // An unexpected failure must not silently end the status polling of the whole server.
                        logger.Error(ex, "Device status monitoring of {0}:{1} failed; retrying.", address, port);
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
                bool observedConnected = await deviceStatusService.ReadConnectionAsync(address, port, type, deviceNumber, token);
                token.ThrowIfCancellationRequested();
                bool isConnected = ConfirmPolledConnection(device, observedConnected);
                if (!device.TryUseEndpoint(endpointRevision, () => device.ConnectionStatus = isConnected)) return;
                connectionRead = true;
                if (isConnected != observedConnected)
                {
                    return;
                }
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
