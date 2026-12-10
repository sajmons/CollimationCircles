using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaFocuserPositionFeatureAdapter : IDeviceFeatureAdapter<IFocuserPositionFeature>
{
    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IFocuserPositionFeature>? feature)
    {
        feature = null;
        if (connection is not AlpacaDeviceProvider.ProviderConnection alpaca || connection.Connection != device.Connection) return false;
        if (!alpaca.TryResolve(device, out var kind, out _, out var revision) || kind != DeviceStatusKind.Focuser) return false;
        feature = new DeviceFeature<IFocuserPositionFeature>(device, new PositionFeature(alpaca, device, revision));
        return true;
    }

    private sealed class PositionFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision) : IFocuserPositionFeature
    {
        public DeviceIdentity Identity => identity;

        public async Task<FocuserPositionState> ReadAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            var token = linked.Token;
            if (!connection.TryResolve(identity, out var kind, out int number, out var current) || kind != DeviceStatusKind.Focuser || current != revision)
                throw new DeviceStatusException("The focuser is no longer available on this connection.");

            bool absolute = await AlpacaDeviceRequests.ReadBoolAsync(connection, "focuser", number, "absolute", token).ConfigureAwait(false);
            int maxStep = await AlpacaDeviceRequests.ReadIntAsync(connection, "focuser", number, "maxstep", token).ConfigureAwait(false);
            int maxIncrement = await AlpacaDeviceRequests.ReadIntAsync(connection, "focuser", number, "maxincrement", token).ConfigureAwait(false);
            int? position = absolute
                ? await AlpacaDeviceRequests.ReadIntAsync(connection, "focuser", number, "position", token).ConfigureAwait(false)
                : null;
            token.ThrowIfCancellationRequested();
            connection.EnsureCurrent(revision);
            if (maxStep < 0 || maxIncrement <= 0) throw new InvalidOperationException("The focuser reported invalid limits.");
            return new FocuserPositionState(position, absolute, new FocuserMotionLimits(0, maxStep, maxIncrement));
        }
    }
}
