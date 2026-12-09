using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Adapts the old UI address model to the registered provider feature; new callers can use the feature directly.
internal sealed class ProviderRoutedDeviceStatusService(IDeviceProviderRegistry providers, IDeviceFeatureRegistry<IDeviceStatusFeature> features) : IDeviceStatusService
{
    public Task SetConnectionAsync(string address, int port, DeviceStatusKind kind, int number, bool connected, CancellationToken token) =>
        UseAsync(address, port, kind, number, async feature => { await feature.SetConnectionAsync(connected, token); return true; }, token);

    public Task<bool> ReadConnectionAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) =>
        UseAsync(address, port, kind, number, feature => feature.ReadConnectionAsync(token), token);

    public Task<bool> ReadActivityAsync(string address, int port, DeviceStatusKind kind, int number, CancellationToken token) =>
        UseAsync(address, port, kind, number, feature => feature.ReadActivityAsync(token), token);

    private async Task<bool> UseAsync(string address, int port, DeviceStatusKind kind, int number, Func<IDeviceStatusFeature, Task<bool>> operation, CancellationToken token)
    {
        ConnectionIdentity connection;
        DeviceIdentity device;
        try
        {
            connection = AlpacaDeviceProvider.Identity(address, port);
            device = AlpacaDeviceProvider.Identity(connection, kind, number);
        }
        catch (Exception ex) when (ex is ArgumentException or UriFormatException)
        {
            throw new DeviceStatusException("Invalid Alpaca device endpoint.", ex);
        }

        await using var opened = await providers.OpenConnectionAsync(connection, token).ConfigureAwait(false);
        if (!features.TryCreate(opened, device, out var feature) || feature is null)
            throw new DeviceStatusException("No status feature is available for this device.");
        return await operation(feature.Value).ConfigureAwait(false);
    }
}