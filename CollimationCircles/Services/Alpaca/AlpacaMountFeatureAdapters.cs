using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal static class AlpacaMountFeatures
{
    internal const string DeviceType = "telescope";

    internal static bool TryBind(IDeviceProviderConnection connection, DeviceIdentity device, out AlpacaDeviceProvider.ProviderConnection? alpaca, out long? revision)
    {
        alpaca = null;
        revision = null;
        if (connection is not AlpacaDeviceProvider.ProviderConnection candidate || connection.Connection != device.Connection) return false;
        if (!candidate.TryResolve(device, out var kind, out _, out var current) || kind != DeviceStatusKind.Telescope) return false;
        alpaca = candidate;
        revision = current;
        return true;
    }

    internal static int Resolve(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision)
    {
        if (!connection.TryResolve(identity, out var kind, out int number, out var current) || kind != DeviceStatusKind.Telescope || current != revision)
            throw new DeviceStatusException("The telescope is no longer available on this connection.");
        return number;
    }
}

internal sealed class AlpacaMountStateFeatureAdapter : IDeviceFeatureAdapter<IMountStateFeature>
{
    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountStateFeature>? feature)
    {
        feature = null;
        if (!AlpacaMountFeatures.TryBind(connection, device, out var alpaca, out var revision)) return false;
        feature = new DeviceFeature<IMountStateFeature>(device, new StateFeature(alpaca!, device, revision));
        return true;
    }

    private sealed class StateFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision) : IMountStateFeature
    {
        public DeviceIdentity Identity => identity;

        public async Task<bool> ReadTrackingAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
            bool value = await AlpacaDeviceRequests.ReadBoolAsync(connection, AlpacaMountFeatures.DeviceType, number, "tracking", linked.Token).ConfigureAwait(false);
            Complete(linked.Token);
            return value;
        }

        public Task SetTrackingAsync(bool tracking, CancellationToken cancellationToken) =>
            PutAsync("tracking", cancellationToken, ("Tracking", tracking ? "true" : "false"));

        public async Task<bool> ReadParkedAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
            bool value = await AlpacaDeviceRequests.ReadBoolAsync(connection, AlpacaMountFeatures.DeviceType, number, "atpark", linked.Token).ConfigureAwait(false);
            Complete(linked.Token);
            return value;
        }

        public Task ParkAsync(CancellationToken cancellationToken) => PutAsync("park", cancellationToken);

        public Task UnparkAsync(CancellationToken cancellationToken) => PutAsync("unpark", cancellationToken);

        private async Task PutAsync(string endpoint, CancellationToken cancellationToken, params (string Name, string Value)[] parameters)
        {
            using var linked = connection.Link(cancellationToken);
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
            await AlpacaDeviceRequests.PutAsync(connection, AlpacaMountFeatures.DeviceType, number, endpoint, linked.Token, parameters).ConfigureAwait(false);
            Complete(linked.Token);
        }

        private void Complete(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            connection.EnsureCurrent(revision);
        }
    }
}

internal sealed class AlpacaMountInfoFeatureAdapter : IDeviceFeatureAdapter<IMountInfoFeature>
{
    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountInfoFeature>? feature)
    {
        feature = null;
        if (!AlpacaMountFeatures.TryBind(connection, device, out var alpaca, out var revision)) return false;
        feature = new DeviceFeature<IMountInfoFeature>(device, new InfoFeature(alpaca!, device, revision));
        return true;
    }

    private sealed class InfoFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision) : IMountInfoFeature
    {
        public DeviceIdentity Identity => identity;

        public async Task<MountOptics> ReadOpticsAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
            double? focalLength = await TryReadAsync(number, "focallength", linked.Token).ConfigureAwait(false);
            double? aperture = await TryReadAsync(number, "aperturediameter", linked.Token).ConfigureAwait(false);
            if (aperture is null)
            {
                var area = await TryReadAsync(number, "aperturearea", linked.Token).ConfigureAwait(false);
                if (area is > 0) aperture = 2.0 * Math.Sqrt(area.Value / Math.PI);
            }
            Complete(linked.Token);
            return new MountOptics(focalLength is > 0 ? focalLength * 1000.0 : null, aperture is > 0 ? aperture * 1000.0 : null);
        }

        public async Task<MountCoordinates> ReadCoordinatesAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
            double? rightAscension = await TryReadAsync(number, "rightascension", linked.Token).ConfigureAwait(false);
            double? declination = await TryReadAsync(number, "declination", linked.Token).ConfigureAwait(false);
            Complete(linked.Token);
            return new MountCoordinates(rightAscension, declination);
        }

        // Only a property that is unavailable on the device becomes null; cancellation and mapping changes still surface.
        private async Task<double?> TryReadAsync(int number, string property, CancellationToken token)
        {
            try
            {
                return await AlpacaDeviceRequests.ReadDoubleAsync(connection, AlpacaMountFeatures.DeviceType, number, property, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private void Complete(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            connection.EnsureCurrent(revision);
        }
    }
}
