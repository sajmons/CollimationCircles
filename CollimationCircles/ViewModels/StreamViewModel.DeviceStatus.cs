using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private static readonly HttpClient deviceStatusClient = AlpacaHttpClientFactory.Create(TimeSpan.FromSeconds(5));
        private readonly ConditionalWeakTable<DiscoveredDevice, SemaphoreSlim> deviceStatusLocks = new();
        private static int deviceStatusTransactionId;
        private CancellationTokenSource? deviceStatusCancellation;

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

        [RelayCommand]
        private Task ConnectDeviceAsync(DiscoveredDevice? device) => ChangeGroupConnectionAsync(device, true);

        [RelayCommand]
        private Task DisconnectDeviceAsync(DiscoveredDevice? device) => ChangeGroupConnectionAsync(device, false);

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

            string type = device switch
            {
                TelescopeMount => "telescope",
                Focuser => "focuser",
                Camera camera when camera.APIType is APIType.Alpaca => "camera",
                _ => throw new InvalidOperationException("Unsupported Alpaca device type.")
            };
            string address = AlpacaServerAddress.Trim();
            int port = AlpacaServerPort;
            var token = deviceStatusCancellation.Token;
            var deviceLock = deviceStatusLocks.GetValue(device, _ => new SemaphoreSlim(1, 1));
            bool lockHeld = false;
            bool connectionRead = false;
            device.ConnectionChangeInProgress = true;
            device.OperationError = false;
            try
            {
                await deviceLock.WaitAsync(token);
                lockHeld = true;
                var uri = new UriBuilder(Uri.UriSchemeHttp, address.Trim('[', ']'), port, $"api/v1/{type}/{device.DeviceNumber}/connected").Uri;
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["Connected"] = connect ? "true" : "false",
                    ["ClientID"] = "7342",
                    ["ClientTransactionID"] = Interlocked.Increment(ref deviceStatusTransactionId).ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
                using var response = await deviceStatusClient.PutAsync(uri, content, token);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                if (!TryGetStatusProperty(document.RootElement, "ErrorNumber", out var error) ||
                    error.ValueKind != JsonValueKind.Number || !error.TryGetInt32(out int errorNumber) || errorNumber != 0)
                {
                    throw new InvalidOperationException("Alpaca device connection change failed.");
                }

                var connected = await ReadDevicePropertyAsync(address, port, type, device.DeviceNumber, "connected", token);
                if (connected.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException("Invalid Alpaca connection status value.");
                }
                device.ConnectionStatus = connected.GetBoolean();
                connectionRead = true;
                if (device.ConnectionStatus != connect)
                {
                    throw new InvalidOperationException($"Alpaca device reported connected={device.ConnectionStatus} after requesting connected={connect}.");
                }
                device.ActivityInProgress = false;
                device.StatusError = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException or ArgumentException or UriFormatException)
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
            }
        }

        private async Task MonitorDeviceStatusAsync(string address, int port, CancellationToken token)
        {
            try
            {
                using var concurrency = new SemaphoreSlim(4);
                while (true)
                {
                    await deviceGroupGate.WaitAsync(token);
                    try
                    {
                        var devices = TelescopeMounts.Select(device => (Device: (DiscoveredDevice)device, Type: "telescope"))
                            .Concat(AlpacaCameras.Select(device => (Device: (DiscoveredDevice)device, Type: "camera")))
                            .Concat(Focusers.Select(device => (Device: (DiscoveredDevice)device, Type: "focuser")))
                            .ToArray();
                        await Task.WhenAll(devices.Select(device => RefreshDeviceStatusAsync(device.Device, device.Type, address, port, concurrency, token)));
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

        private async Task RefreshDeviceStatusAsync(DiscoveredDevice device, string type, string address, int port, SemaphoreSlim concurrency, CancellationToken token)
        {
            await concurrency.WaitAsync(token);
            var deviceLock = deviceStatusLocks.GetValue(device, _ => new SemaphoreSlim(1, 1));
            bool lockHeld = false;
            bool connectionRead = false;
            try
            {
                await deviceLock.WaitAsync(token);
                lockHeld = true;
                var connected = await ReadDevicePropertyAsync(address, port, type, device.DeviceNumber, "connected", token);
                if (connected.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException("Invalid Alpaca connection status value.");
                }

                bool isConnected = connected.GetBoolean();
                token.ThrowIfCancellationRequested();
                device.ConnectionStatus = isConnected;
                connectionRead = true;
                bool busy = false;
                if (isConnected)
                {
                    string property = type switch { "telescope" => "slewing", "focuser" => "ismoving", "camera" => "camerastate", _ => throw new InvalidOperationException("Unsupported Alpaca device type.") };
                    var activity = await ReadDevicePropertyAsync(address, port, type, device.DeviceNumber, property, token);
                    if (type == "camera")
                    {
                        if (activity.ValueKind != JsonValueKind.Number || !activity.TryGetInt32(out int state) || state < 0 || state > 5)
                        {
                            throw new InvalidOperationException("Invalid Alpaca camera state.");
                        }
                        if (state == 5)
                        {
                            throw new InvalidOperationException("Alpaca camera reported an error state.");
                        }
                        busy = state != 0;
                    }
                    else
                    {
                        if (activity.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        {
                            throw new InvalidOperationException("Invalid Alpaca device activity state.");
                        }
                        busy = activity.GetBoolean();
                    }
                }

                token.ThrowIfCancellationRequested();
                device.ActivityInProgress = busy;
                device.StatusError = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException or ArgumentException or UriFormatException)
            {
                logger.Warn(ex, "Could not read status for Alpaca {0} device {1}.", type, device.DeviceNumber);
                token.ThrowIfCancellationRequested();
                if (!connectionRead)
                {
                    device.ConnectionStatus = null;
                }
                device.StatusError = true;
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

        private static async Task<JsonElement> ReadDevicePropertyAsync(string address, int port, string type, int number, string property, CancellationToken token)
        {
            var builder = new UriBuilder(Uri.UriSchemeHttp, address.Trim('[', ']'), port, $"api/v1/{type}/{number}/{property}")
            {
                Query = $"ClientID=7342&ClientTransactionID={Interlocked.Increment(ref deviceStatusTransactionId)}"
            };
            using var response = await deviceStatusClient.GetAsync(builder.Uri, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;
            if (!TryGetStatusProperty(root, "ErrorNumber", out var error) || error.ValueKind != JsonValueKind.Number ||
                !error.TryGetInt32(out int errorNumber) || errorNumber != 0 || !TryGetStatusProperty(root, "Value", out var value))
            {
                throw new InvalidOperationException($"Invalid or unsuccessful Alpaca response for {property}.");
            }

            return value.Clone();
        }

        private static bool TryGetStatusProperty(JsonElement root, string name, out JsonElement value)
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }
    }
}
