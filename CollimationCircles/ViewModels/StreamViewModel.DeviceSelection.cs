using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private readonly SemaphoreSlim deviceGroupGate = new(1, 1);
        private readonly DeviceGroupConnectionCoordinator deviceGroupConnectionCoordinator = new();

        // A server can refuse to disconnect a device (INDI Alpaca Server ignores Alpaca disconnects for cameras); retrying would only repeat the failure and its notification.
        private const long RefusedDisconnect = long.MaxValue;
        private readonly ConditionalWeakTable<DiscoveredDevice, StrongBox<long>> reconcileDisconnectFailures = new();

        internal TimeSpan ReconcileRetryDelay { get; set; } = TimeSpan.FromSeconds(60);

        private bool IsReconcileBackoff(DiscoveredDevice device) =>
            reconcileDisconnectFailures.TryGetValue(device, out var failedAt) &&
            (failedAt.Value == RefusedDisconnect || Environment.TickCount64 - failedAt.Value < ReconcileRetryDelay.TotalMilliseconds);

        // A camera the server keeps connected is not used by the app once another camera is active, so it must not block switching.
        private bool IsKeptConnectedByServer(DiscoveredDevice device) =>
            device is Camera { IsConnected: true } &&
            reconcileDisconnectFailures.TryGetValue(device, out var refused) && refused.Value == RefusedDisconnect;

        private async Task<bool> ReleasePeerForSwitchAsync(DiscoveredDevice device) =>
            IsKeptConnectedByServer(device) || await DisconnectForSwitchAsync(device) || IsKeptConnectedByServer(device);

        private IEnumerable<DiscoveredDevice> DeviceGroup(DiscoveredDevice device) => device switch
        {
            Camera => CameraList,
            TelescopeMount => TelescopeMounts,
            Focuser => Focusers,
            _ => throw new InvalidOperationException("Unsupported device type.")
        };

        private DiscoveredDevice? SelectedGroupDevice(DiscoveredDevice device) => device switch
        {
            Camera => SelectedCamera,
            TelescopeMount => SelectedTelescopeMount,
            Focuser => SelectedFocuser,
            _ => throw new InvalidOperationException("Unsupported device type.")
        };

        private void SelectGroupDevice(DiscoveredDevice device, DiscoveredDevice? selected)
        {
            switch (device)
            {
                case Camera:
                    SelectedCamera = selected as Camera;
                    break;
                case TelescopeMount:
                    SelectedTelescopeMount = selected as TelescopeMount;
                    break;
                case Focuser:
                    SelectedFocuser = selected as Focuser;
                    break;
            }
        }

        private async Task ChangeGroupConnectionAsync(DiscoveredDevice? device, bool connect)
        {
            if (device is null)
            {
                return;
            }

            await deviceGroupGate.WaitAsync();
            try
            {
                var group = DeviceGroup(device).ToArray();
                if (!group.Contains(device) || (connect ? !device.CanChangeConnection : !device.IsConnected || !device.CanDisconnect))
                {
                    logger.Info("Ignored {0} request for {1}: connected={2}, activity={3}, local operation={4}, change in progress={5}.",
                        connect ? "connect" : "disconnect", device.Name, device.ConnectionStatus, device.ActivityInProgress, device.LocalOperationInProgress, device.ConnectionChangeInProgress);
                    return;
                }

                if (!connect)
                {
                    await DisconnectForSwitchAsync(device);
                    return;
                }

                if (connect)
                {
                    var result = await deviceGroupConnectionCoordinator.EnsureExclusiveConnectAsync(device, group, ReleasePeerForSwitchAsync);
                    if (result.Outcome == ExclusiveConnectOutcome.Conflict)
                    {
                        ReportDeviceGroupConflict(result.ConflictDevice ?? device);
                        return;
                    }
                }

                await SetDeviceConnectionAsync(device, connect);
                if (device.ConnectionStatus == connect)
                {
                    SelectGroupDevice(device, connect ? device : null);
                }
            }
            finally
            {
                deviceGroupGate.Release();
            }
        }

        private async Task<bool> DisconnectForSwitchAsync(DiscoveredDevice device)
        {
            if (device is Camera camera && camera.IsPlaying && ReferenceEquals(camera, SelectedCamera))
            {
                device.ConnectionChangeInProgress = true;
                try
                {
                    await cameraService.Stop(camera);
                    camera.IsPlaying = false;
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "Could not stop the imaging device before disconnecting.");
                    device.OperationError = true;
                    notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("AlpacaDeviceDisconnectionFailure"));
                    return false;
                }
                finally
                {
                    device.ConnectionChangeInProgress = false;
                }
            }
            if (!device.CanDisconnect)
            {
                logger.Warn("Device {0} cannot be disconnected now: local operation={1}, change in progress={2}.", device.Name, device.LocalOperationInProgress, device.ConnectionChangeInProgress);
                return false;
            }
            await SetDeviceConnectionAsync(device, false);
            if (!device.IsDisconnected)
            {
                logger.Warn("Device {0} is still not disconnected: connected={1}, error={2}.", device.Name, device.ConnectionStatus, device.OperationError);
                return false;
            }
            if (ReferenceEquals(device, SelectedGroupDevice(device)))
            {
                SelectGroupDevice(device, null);
            }
            return true;
        }

        internal TimeSpan ServerDisconnectDevicesTimeout { get; set; } = TimeSpan.FromSeconds(15);

        // An unresponsive server must not keep the button from closing the connection; cancelling the server's monitoring token releases whatever is still waiting.
        private async Task DisconnectAllDevicesAsync(string address, int port, bool indi = false)
        {
            try
            {
                await DisconnectAllDevicesCoreAsync(address, port, indi).WaitAsync(ServerDisconnectDevicesTimeout);
            }
            catch (TimeoutException)
            {
                logger.Warn("Disconnecting devices timed out; closing the server connection anyway.");
            }
        }

        // A device that cannot be confirmed disconnected is reported by SetDeviceConnectionAsync; it must not keep the server connected.
        private async Task DisconnectAllDevicesCoreAsync(string address, int port, bool indi)
        {
            await deviceGroupGate.WaitAsync();
            try
            {
                var devices = TelescopeMounts.Cast<DiscoveredDevice>()
                    .Concat(CameraList.Where(camera => camera.APIType is APIType.Alpaca or APIType.Indi))
                    .Concat(Focusers)
                    .Where(device => device.IsConnected && (indi ? device.IsOnIndiServer(address, port) : device.IsOnServer(address, port)))
                    .ToArray();
                foreach (var device in devices)
                {
                    try
                    {
                        if (!await DisconnectForSwitchAsync(device))
                        {
                            logger.Warn("Device {0} was not disconnected before closing the server connection.", device.Name);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "Could not disconnect device {0} before closing the server connection.", device.Name);
                    }
                }
            }
            finally
            {
                deviceGroupGate.Release();
            }
        }

        private async Task ReconcileConnectedDevicesAsync()
        {
            foreach (var group in new IEnumerable<DiscoveredDevice>[] { CameraList, TelescopeMounts, Focusers })
            {
                var devices = group.ToArray();
                var connected = devices.Where(device => device.IsConnected).ToArray();
                foreach (var disconnected in devices.Except(connected))
                {
                    reconcileDisconnectFailures.Remove(disconnected);
                }
                if (devices.Length == 0)
                {
                    continue;
                }
                var selected = SelectedGroupDevice(devices[0]);
                if (selected is TelescopeMount && (telescopeMotionStartInProgress != 0 || IsTelescopeMoving))
                {
                    continue;
                }
                if (selected is Focuser && (IsFocuserBusy || IsFocuserMoving))
                {
                    continue;
                }
                if (selected is Camera activeCamera && !activeCamera.IsConnected &&
                    (activeCamera.IsPlaying || activeCamera.LocalOperationInProgress))
                {
                    continue;
                }
                var keep = connected.FirstOrDefault(device => ReferenceEquals(device, selected)) ?? connected.FirstOrDefault();
                foreach (var extra in connected.Where(device => !ReferenceEquals(device, keep)))
                {
                    if (IsKeptConnectedByServer(extra))
                    {
                        continue;
                    }
                    if (IsReconcileBackoff(extra))
                    {
                        keep = null;
                        break;
                    }
                    if (!await DisconnectForSwitchAsync(extra))
                    {
                        if (!reconcileDisconnectFailures.TryGetValue(extra, out _))
                        {
                            reconcileDisconnectFailures.Add(extra, new StrongBox<long>(Environment.TickCount64));
                        }
                        if (!extra.OperationError)
                        {
                            ReportDeviceGroupConflict(extra);
                        }
                        keep = null;
                        break;
                    }
                    reconcileDisconnectFailures.Remove(extra);
                }
                if (keep is not null || (selected?.IsConnected is not true && selected is not Camera { IsPlaying: true }))
                {
                    SelectGroupDevice(devices[0], keep);
                }
            }
        }

        private void ReportDeviceGroupConflict(DiscoveredDevice device)
        {
            device.OperationError = true;
            logger.Warn("Could not enforce exclusive connection for device {0}. Group state: {1}", device.Name,
                string.Join("; ", DeviceGroup(device).Select(peer =>
                    $"{peer.Name} #{peer.DeviceNumber}@{peer.ServerAddress}:{peer.ServerPort} connected={peer.ConnectionStatus} activity={peer.ActivityInProgress} local={peer.LocalOperationInProgress} changing={peer.ConnectionChangeInProgress} playing={(peer as Camera)?.IsPlaying}")));
            notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DeviceGroupConflict"));
        }
    }
}
