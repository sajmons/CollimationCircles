using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services.Indi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private AlpacaServerItem? IndiServerOf(DiscoveredDevice device) =>
            AlpacaServers.FirstOrDefault(server => server.IsIndi && device.IsOnIndiServer(server.TrimmedAddress, server.Port));

        private void OnIndiDevicesChanged(AlpacaServerItem server, IReadOnlyList<IndiDeviceInfo> devices)
        {
            // Updates queued before a disconnect must not bring the devices back.
            if (server.IsConnected || server.IsBusy)
            {
                ApplyIndiDevices(server.TrimmedAddress, server.Port, devices);
            }
        }

        private IEnumerable<DiscoveredDevice> IndiDevicesOn(string address, int port) =>
            TelescopeMounts.Cast<DiscoveredDevice>()
                .Concat(CameraList.Where(camera => camera.APIType is APIType.Indi))
                .Concat(Focusers)
                .Where(device => device.IsOnIndiServer(address, port));

        // Only devices of a known kind (camera, telescope, focuser) are listed.
        private void ApplyIndiDevices(string address, int port, IReadOnlyList<IndiDeviceInfo> infos)
        {
            var present = infos.Where(info => info.Kind != DeviceKind.Unknown).ToDictionary(info => info.Name, StringComparer.Ordinal);

            foreach (var device in IndiDevicesOn(address, port).Where(device => !present.TryGetValue(device.Name, out var info) || KindOf(device) != info.Kind).ToArray())
            {
                RemoveIndiDevice(device);
            }

            var existing = IndiDevicesOn(address, port).ToArray();
            foreach (var info in present.Values)
            {
                var device = existing.FirstOrDefault(candidate => candidate.Name == info.Name);
                if (device is null)
                {
                    device = CreateIndiDevice(info, address, port);
                    AddIndiDevice(device);
                }

                // A connection change in progress sets the final state itself.
                if (!device.ConnectionChangeInProgress)
                {
                    device.ConnectionStatus = info.Connected;
                }
                device.ActivityInProgress = info.Busy;
                device.StatusError = info.HasError;
            }

            SyncIndiFocuserSelection(address, port);
            SyncIndiMountSelection(address, port);
            SyncIndiCameraSelection(address, port);
        }

        // A playing INDI camera must stop before its server goes away; false means the stop was not confirmed and the server stays connected.
        private async Task<bool> TryStopIndiCameraAsync(string address, int port)
        {
            if (!IsPlaying || SelectedCamera is not { APIType: APIType.Indi } playing || !playing.IsOnIndiServer(address, port))
            {
                return true;
            }

            try
            {
                await cameraService.Stop(playing);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error(ex, "Could not stop the imaging device before disconnecting the INDI server.");
                return false;
            }
        }

        // A camera the server already reports connected becomes the active one when there is no other choice; a disconnected one stops being active.
        private void SyncIndiCameraSelection(string address, int port)
        {
            if (SelectedCamera is { IsIndi: true } selected)
            {
                if (selected.IsOnIndiServer(address, port) && selected.ConnectionStatus is false && !selected.ConnectionChangeInProgress && !IsPlaying && !selected.LocalOperationInProgress)
                {
                    SelectedCamera = null;
                }
                return;
            }

            if (SelectedCamera is null && CameraList.Where(camera => camera.IsConnected).ToArray() is [{ IsIndi: true } only] && only.IsOnIndiServer(address, port))
            {
                SelectedCamera = only;
            }
        }

        private void SyncIndiMountSelection(string address, int port)
        {
            if (SelectedTelescopeMount is { IsIndi: true } selected)
            {
                if (selected.IsOnIndiServer(address, port) && selected.ConnectionStatus is false && !selected.ConnectionChangeInProgress &&
                    !IsTelescopeMoving && !IsTelescopeBusy && telescopeMotionStartInProgress == 0)
                {
                    SelectedTelescopeMount = null;
                }
                return;
            }

            if (SelectedTelescopeMount is null && !IsTelescopeBusy && TelescopeMounts.Where(mount => mount.IsConnected).ToArray() is [{ IsIndi: true } only] && only.IsOnIndiServer(address, port))
            {
                SelectedTelescopeMount = only;
            }
        }

        // INDI has no monitoring loop that reconciles devices, so a focuser the server already reports connected becomes the active one here.
        private void SyncIndiFocuserSelection(string address, int port)
        {
            if (SelectedFocuser is { IsIndi: true } selected)
            {
                if (selected.IsOnIndiServer(address, port) && selected.ConnectionStatus is false && !selected.ConnectionChangeInProgress && !IsFocuserMoving && !IsFocuserBusy)
                {
                    SelectedFocuser = null;
                    FocuserPosition = null;
                }
                return;
            }

            if (SelectedFocuser is null && !IsFocuserBusy && Focusers.Where(focuser => focuser.IsConnected).ToArray() is [{ IsIndi: true } only] && only.IsOnIndiServer(address, port))
            {
                SelectedFocuser = only;
            }
        }

        private static DeviceKind KindOf(DiscoveredDevice device) => device switch
        {
            Camera => DeviceKind.Camera,
            TelescopeMount => DeviceKind.Telescope,
            Focuser => DeviceKind.Focuser,
            _ => DeviceKind.Unknown
        };

        private static DiscoveredDevice CreateIndiDevice(IndiDeviceInfo info, string address, int port)
        {
            DiscoveredDevice device = info.Kind switch
            {
                DeviceKind.Camera => new Camera { Name = info.Name, APIType = APIType.Indi, ProviderId = AlpacaServerSetting.IndiProvider },
                DeviceKind.Telescope => new TelescopeMount { Name = info.Name, UniqueId = info.Name, ProviderId = AlpacaServerSetting.IndiProvider },
                DeviceKind.Focuser => new Focuser { Name = info.Name, UniqueId = info.Name, ProviderId = AlpacaServerSetting.IndiProvider },
                _ => throw new InvalidOperationException("Unsupported INDI device kind.")
            };
            device.ServerAddress = address;
            device.ServerPort = port;
            return device;
        }

        private void AddIndiDevice(DiscoveredDevice device)
        {
            switch (device)
            {
                case Camera camera:
                    CameraList.Add(camera);
                    break;
                case TelescopeMount mount:
                    TelescopeMounts.Add(mount);
                    break;
                case Focuser focuser:
                    Focusers.Add(focuser);
                    break;
            }
        }

        private void RemoveIndiDevice(DiscoveredDevice device)
        {
            switch (device)
            {
                case Camera camera:
                    if (ReferenceEquals(camera, SelectedCamera))
                    {
                        SelectedCamera = null;
                    }
                    CameraList.Remove(camera);
                    break;
                case TelescopeMount mount:
                    if (ReferenceEquals(mount, SelectedTelescopeMount))
                    {
                        IsTelescopeMoving = false;
                        SelectedTelescopeMount = null;
                    }
                    TelescopeMounts.Remove(mount);
                    break;
                case Focuser focuser:
                    if (ReferenceEquals(focuser, SelectedFocuser))
                    {
                        IsFocuserMoving = false;
                        SelectedFocuser = null;
                        FocuserPosition = null;
                    }
                    Focusers.Remove(focuser);
                    break;
            }
        }

        private void RemoveIndiDevices(string address, int port)
        {
            foreach (var device in IndiDevicesOn(address, port).ToArray())
            {
                RemoveIndiDevice(device);
            }
        }

        private async Task SetIndiDeviceConnectionAsync(DiscoveredDevice device, bool connect)
        {
            var title = ResSvc.TryGetString("IndiServerNotificationTitle");
            if (indiServerService is null || IndiServerOf(device) is not { IsConnected: true } server)
            {
                logger.Warn("Cannot {0} INDI device {1}: its server connection is not active.", connect ? "connect" : "disconnect", device.Name);
                return;
            }

            device.ConnectionChangeInProgress = true;
            device.OperationError = false;
            try
            {
                logger.Info("Requesting {0} of INDI device {1} on {2}:{3}.", connect ? "connect" : "disconnect", device.Name, server.TrimmedAddress, server.Port);
                await indiServerService.SetDeviceConnectionAsync(server.TrimmedAddress, server.Port, device.Name, connect, CancellationToken.None);
                device.ConnectionStatus = connect;
                device.StatusError = false;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not {0} INDI device {1}.", connect ? "connect" : "disconnect", device.Name);
                device.OperationError = true;
                notificationService.ShowError(title, ResSvc.TryGetString(connect ? "AlpacaDeviceConnectionFailure" : "AlpacaDeviceDisconnectionFailure"));
            }
            finally
            {
                device.ConnectionChangeInProgress = false;
            }
        }
    }
}
