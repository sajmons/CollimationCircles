using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaErrorResponseException(int errorNumber) : Exception($"Alpaca error {errorNumber}")
{
    public int ErrorNumber { get; } = errorNumber;
}

// Alpaca requests shared by the device feature adapters; deviceType is the lower-case Alpaca device type such as "focuser".
internal static class AlpacaDeviceRequests
{
    private const int ClientId = 7342;
    private static int transactionId;

    public static async Task<bool> ReadBoolAsync(AlpacaDeviceProvider.ProviderConnection connection, string deviceType, int number, string property, CancellationToken token)
    {
        var value = await GetValueAsync(connection, deviceType, number, property, token).ConfigureAwait(false);
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new InvalidDataException($"Invalid {property} value.");
        return value.GetBoolean();
    }

    public static async Task<int> ReadIntAsync(AlpacaDeviceProvider.ProviderConnection connection, string deviceType, int number, string property, CancellationToken token)
    {
        var value = await GetValueAsync(connection, deviceType, number, property, token).ConfigureAwait(false);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result)) throw new InvalidDataException($"Invalid {property} value.");
        return result;
    }

    public static async Task<double> ReadDoubleAsync(AlpacaDeviceProvider.ProviderConnection connection, string deviceType, int number, string property, CancellationToken token)
    {
        var value = await GetValueAsync(connection, deviceType, number, property, token).ConfigureAwait(false);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double result) || !double.IsFinite(result))
            throw new InvalidDataException($"Invalid {property} value.");
        return result;
    }

    public static async Task<JsonElement> GetValueAsync(AlpacaDeviceProvider.ProviderConnection connection, string deviceType, int number, string property, CancellationToken token, params (string Name, string Value)[] query)
    {
        var extra = string.Concat(query.Select(q => $"&{Uri.EscapeDataString(q.Name)}={Uri.EscapeDataString(q.Value)}"));
        var uri = new Uri(connection.BaseUri,
            $"api/v1/{deviceType}/{number.ToString(CultureInfo.InvariantCulture)}/{property}?ClientID={ClientId}&ClientTransactionID={Interlocked.Increment(ref transactionId)}{extra}");
        using var response = await connection.Http.GetAsync(uri, token).ConfigureAwait(false);
        // Some servers report an unimplemented property with a failure status; the Alpaca error in the body is more precise.
        if (!response.IsSuccessStatusCode) await ThrowAlpacaErrorFromBodyAsync(response, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        EnsureNoError(document.RootElement);
        if (!TryProperty(document.RootElement, "Value", out var value)) throw new InvalidDataException($"No value for {property}.");
        return value.Clone();
    }

    private static async Task ThrowAlpacaErrorFromBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        int errorNumber;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (!TryProperty(document.RootElement, "ErrorNumber", out var error) || !error.TryGetInt32(out errorNumber) || errorNumber == 0) return;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or FormatException)
        {
            return;
        }
        throw new AlpacaErrorResponseException(errorNumber);
    }

    public static async Task PutAsync(AlpacaDeviceProvider.ProviderConnection connection, string deviceType, int number, string endpoint, CancellationToken token, params (string Name, string Value)[] parameters)
    {
        var uri = new Uri(connection.BaseUri, $"api/v1/{deviceType}/{number.ToString(CultureInfo.InvariantCulture)}/{endpoint}");
        var form = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, string>>
        {
            new("ClientID", ClientId.ToString(CultureInfo.InvariantCulture)),
            new("ClientTransactionID", Interlocked.Increment(ref transactionId).ToString(CultureInfo.InvariantCulture))
        };
        foreach (var (name, value) in parameters) form.Add(new(name, value));
        using var content = new FormUrlEncodedContent(form);
        using var response = await connection.Http.PutAsync(uri, content, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        EnsureNoError(document.RootElement);
    }

    private static void EnsureNoError(JsonElement root)
    {
        if (!TryProperty(root, "ErrorNumber", out var error) || error.ValueKind != JsonValueKind.Number || !error.TryGetInt32(out int errorNumber))
            throw new InvalidDataException("Alpaca response has no error number.");
        if (errorNumber != 0) throw new AlpacaErrorResponseException(errorNumber);
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
        value = default;
        return false;
    }
}
