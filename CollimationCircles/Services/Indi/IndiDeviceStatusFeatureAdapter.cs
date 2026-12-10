using CollimationCircles.Devices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

internal sealed class IndiDeviceStatusFeatureAdapter : IDeviceFeatureAdapter<IDeviceStatusFeature>
{
    public string ProviderId => IndiDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IDeviceStatusFeature>? feature)
    {
        feature = null;
        if (connection is not IndiConnection indi || connection.Connection != device.Connection || !indi.TryGetDevice(device)) return false;
        feature = new DeviceFeature<IDeviceStatusFeature>(device, new StatusFeature(indi, device));
        return true;
    }

    private sealed class StatusFeature(IndiConnection connection, DeviceIdentity identity) : IDeviceStatusFeature
    {
        public Task SetConnectionAsync(bool connected, CancellationToken cancellationToken) => connection.SetConnectionAsync(identity, connected, cancellationToken);
        public Task<bool> ReadConnectionAsync(CancellationToken cancellationToken) => connection.ReadConnectionAsync(identity, cancellationToken);
        public Task<bool> ReadActivityAsync(CancellationToken cancellationToken) => connection.ReadActivityAsync(identity, cancellationToken);
    }
}
