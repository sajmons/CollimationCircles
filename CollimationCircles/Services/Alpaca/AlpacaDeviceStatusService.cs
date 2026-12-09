using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaDeviceStatusService : IDeviceStatusService
{
    private readonly HttpClient client;
    private static int transactionId;

    public AlpacaDeviceStatusService(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        this.client = client;
    }

    public async Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token)
    {
        try
        {
            var uri = DeviceUri(address, port, kind, number, "connected");
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Connected"] = connected ? "true" : "false",
                ["ClientID"] = "7342",
                ["ClientTransactionID"] = Interlocked.Increment(ref transactionId).ToString(CultureInfo.InvariantCulture)
            });
            using var response = await client.PutAsync(uri, content, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            if (!TryGetProperty(document.RootElement, "ErrorNumber", out var error) ||
                error.ValueKind != JsonValueKind.Number || !error.TryGetInt32(out int errorNumber) || errorNumber != 0)
            {
                throw new DeviceStatusException("Alpaca device connection change failed.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            throw new DeviceStatusException("Alpaca device connection request failed.", ex);
        }
    }

    public async Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
    {
        var value = await ReadPropertyAsync(address, port, kind, number, "connected", token);
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new DeviceStatusException("Invalid Alpaca connection status value.");
        return value.GetBoolean();
    }

    public async Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token)
    {
        string property = kind switch
        {
            DeviceStatusKind.Telescope => "slewing",
            DeviceStatusKind.Focuser => "ismoving",
            DeviceStatusKind.Camera => "camerastate",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var value = await ReadPropertyAsync(address, port, kind, number, property, token);
        if (kind == DeviceStatusKind.Camera)
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int state) || state < 0 || state > 5)
                throw new DeviceStatusException("Invalid Alpaca camera state.");
            if (state == 5) throw new DeviceStatusException("Alpaca camera reported an error state.");
            return state != 0;
        }
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new DeviceStatusException("Invalid Alpaca device activity state.");
        return value.GetBoolean();
    }

    private async Task<JsonElement> ReadPropertyAsync(string address, int port, DeviceStatusKind kind, int number, string property, CancellationToken token)
    {
        try
        {
            var builder = new UriBuilder(DeviceUri(address, port, kind, number, property))
            {
                Query = $"ClientID=7342&ClientTransactionID={Interlocked.Increment(ref transactionId)}"
            };
            using var response = await client.GetAsync(builder.Uri, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;
            if (!TryGetProperty(root, "ErrorNumber", out var error) || error.ValueKind != JsonValueKind.Number ||
                !error.TryGetInt32(out int errorNumber) || errorNumber != 0 || !TryGetProperty(root, "Value", out var value))
                throw new DeviceStatusException($"Invalid or unsuccessful Alpaca response for {property}.");
            return value.Clone();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or ArgumentException or InvalidOperationException or UriFormatException)
        {
            throw new DeviceStatusException($"Alpaca device status request failed for {property}.", ex);
        }
    }

    private static Uri DeviceUri(string address, int port, DeviceStatusKind kind, int number, string property)
    {
        string type = kind switch
        {
            DeviceStatusKind.Camera => "camera",
            DeviceStatusKind.Telescope => "telescope",
            DeviceStatusKind.Focuser => "focuser",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return new UriBuilder(Uri.UriSchemeHttp, address.Trim('[', ']'), port, $"api/v1/{type}/{number}/{property}").Uri;
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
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