using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private readonly SemaphoreSlim deviceGroupGate = new(1, 1);
        private readonly DeviceGroupConnectionCoordinator deviceGroupConnectionCoordinator = new();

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
                    var result = await deviceGroupConnectionCoordinator.EnsureExclusiveConnectAsync(device, group, DisconnectForSwitchAsync);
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
                return false;
            }
            await SetDeviceConnectionAsync(device, false);
            if (!device.IsDisconnected)
            {
                return false;
            }
            if (ReferenceEquals(device, SelectedGroupDevice(device)))
            {
                SelectGroupDevice(device, null);
            }
            return true;
        }

        private async Task ReconcileConnectedDevicesAsync()
        {
            foreach (var group in new IEnumerable<DiscoveredDevice>[] { CameraList, TelescopeMounts, Focusers })
            {
                var devices = group.ToArray();
                var connected = devices.Where(device => device.IsConnected).ToArray();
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
                    if (!await DisconnectForSwitchAsync(extra))
                    {
                        if (!extra.OperationError)
                        {
                            ReportDeviceGroupConflict(extra);
                        }
                        keep = null;
                        break;
                    }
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
            logger.Warn("Could not enforce exclusive connection for device {0}.", device.Name);
            notificationService.ShowError(ResSvc.TryGetString("AlpacaServerNotificationTitle"), ResSvc.TryGetString("DeviceGroupConflict"));
        }
    }
}
