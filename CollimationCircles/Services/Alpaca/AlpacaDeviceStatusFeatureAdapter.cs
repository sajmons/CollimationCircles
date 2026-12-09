using CollimationCircles.Devices;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaDeviceStatusFeatureAdapter : IDeviceFeatureAdapter<IDeviceStatusFeature>
{
    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IDeviceStatusFeature>? feature)
    {
        feature = null;
        if (connection is not AlpacaDeviceProvider.ProviderConnection alpaca || connection.Connection != device.Connection) return false;
        if (!alpaca.TryResolve(device, out _, out _, out var revision)) return false;
        feature = new DeviceFeature<IDeviceStatusFeature>(device, new StatusFeature(alpaca, device, revision));
        return true;
    }

    internal static bool TryParseEndpoint(string sourceId, out DeviceStatusKind kind, out int number)
    {
        kind = default;
        number = default;
        var parts = sourceId.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 0 ||
            parts[1] != number.ToString(CultureInfo.InvariantCulture)) return false;
        DeviceStatusKind? parsed = parts[0] switch
        {
            "camera" => DeviceStatusKind.Camera,
            "telescope" => DeviceStatusKind.Telescope,
            "focuser" => DeviceStatusKind.Focuser,
            _ => null
        };
        if (parsed is null) return false;
        kind = parsed.Value;
        return true;
    }

    private sealed class StatusFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision) : IDeviceStatusFeature
    {
        public Task SetConnectionAsync(bool connected, CancellationToken cancellationToken) => connection.Execute(identity, revision, connected, cancellationToken);
        public Task<bool> ReadConnectionAsync(CancellationToken cancellationToken) => connection.Read(identity, revision, false, cancellationToken);
        public Task<bool> ReadActivityAsync(CancellationToken cancellationToken) => connection.Read(identity, revision, true, cancellationToken);
    }
}