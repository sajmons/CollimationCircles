using CollimationCircles.Models;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private static readonly HttpClient deviceStatusClient = new() { Timeout = TimeSpan.FromSeconds(5) };
        private static int deviceStatusTransactionId;
        private CancellationTokenSource? deviceStatusCancellation;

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
                    var devices = TelescopeMounts.Select(device => (Device: (DiscoveredDevice)device, Type: "telescope"))
                        .Concat(AlpacaCameras.Select(device => (Device: (DiscoveredDevice)device, Type: "camera")))
                        .Concat(Focusers.Select(device => (Device: (DiscoveredDevice)device, Type: "focuser")))
                        .ToArray();
                    await Task.WhenAll(devices.Select(device => RefreshDeviceStatusAsync(device.Device, device.Type, address, port, concurrency, token)));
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
            bool connectionRead = false;
            try
            {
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
