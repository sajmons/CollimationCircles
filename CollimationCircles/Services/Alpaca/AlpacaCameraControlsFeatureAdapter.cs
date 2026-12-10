using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaCameraControlsFeatureAdapter : IDeviceFeatureAdapter<ICameraControlsFeature>
{
    private const string DeviceType = "camera";
    private const double MinExposureSeconds = 0.001;
    private const double DefaultMaxExposureSeconds = 10;
    private const double MaxExposureSeconds = 60;

    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<ICameraControlsFeature>? feature)
    {
        feature = null;
        if (connection is not AlpacaDeviceProvider.ProviderConnection alpaca || connection.Connection != device.Connection) return false;
        if (!alpaca.TryResolve(device, out var kind, out _, out var revision) || kind != DeviceStatusKind.Camera) return false;
        feature = new DeviceFeature<ICameraControlsFeature>(device, new ControlsFeature(alpaca, device, revision));
        return true;
    }

    private sealed class ControlsFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision) : ICameraControlsFeature
    {
        public DeviceIdentity Identity => identity;

        public async Task<CameraControlCapabilities> ReadCapabilitiesAsync(CancellationToken cancellationToken)
        {
            using var linked = connection.Link(cancellationToken);
            var token = linked.Token;
            int number = Resolve();

            int maxBin = await ReadMaxBinningAsync(number, token).ConfigureAwait(false);
            var gain = await ReadGainAsync(number, token).ConfigureAwait(false);
            var exposure = await ReadExposureAsync(number, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            connection.EnsureCurrent(revision);
            return new CameraControlCapabilities(maxBin, gain, exposure);
        }

        private int Resolve()
        {
            if (!connection.TryResolve(identity, out var kind, out int number, out var current) || kind != DeviceStatusKind.Camera || current != revision)
                throw new DeviceStatusException("The camera is no longer available on this connection.");
            return number;
        }

        private async Task<int> ReadMaxBinningAsync(int number, CancellationToken token)
        {
            var maxX = await TryReadIntAsync(number, "maxbinx", token).ConfigureAwait(false);
            if (maxX is null) return 1;
            bool asymmetric = await TryReadBoolAsync(number, "canasymmetricbin", token).ConfigureAwait(false) == true;
            if (!asymmetric) return Math.Max(1, maxX.Value);
            var maxY = await TryReadIntAsync(number, "maxbiny", token).ConfigureAwait(false);
            return Math.Max(1, Math.Min(maxX.Value, maxY ?? maxX.Value));
        }

        private async Task<CameraGainRange?> ReadGainAsync(int number, CancellationToken token)
        {
            var min = await TryReadIntAsync(number, "gainmin", token).ConfigureAwait(false);
            var max = await TryReadIntAsync(number, "gainmax", token).ConfigureAwait(false);
            var current = await TryReadIntAsync(number, "gain", token).ConfigureAwait(false);
            if (min is null && max is null && current is null) return null;

            int low = min ?? 0;
            int high = max ?? 100;
            if (high < low) (low, high) = (high, low);
            return new CameraGainRange(low, high, Math.Clamp(current ?? low, low, high));
        }

        private async Task<CameraExposureRange> ReadExposureAsync(int number, CancellationToken token)
        {
            var min = await TryReadDoubleAsync(number, "exposuremin", token).ConfigureAwait(false);
            var max = await TryReadDoubleAsync(number, "exposuremax", token).ConfigureAwait(false);
            double minSeconds = Math.Max(MinExposureSeconds, min ?? MinExposureSeconds);
            double maxSeconds = max is null ? DefaultMaxExposureSeconds : Math.Min(max.Value, MaxExposureSeconds);
            return new CameraExposureRange(minSeconds, Math.Max(minSeconds, maxSeconds));
        }

        // Only a property that is unavailable on the device becomes null; cancellation and disposal still surface.
        private async Task<int?> TryReadIntAsync(int number, string property, CancellationToken token)
        {
            try
            {
                return await AlpacaDeviceRequests.ReadIntAsync(connection, DeviceType, number, property, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<double?> TryReadDoubleAsync(int number, string property, CancellationToken token)
        {
            try
            {
                return await AlpacaDeviceRequests.ReadDoubleAsync(connection, DeviceType, number, property, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private async Task<bool?> TryReadBoolAsync(int number, string property, CancellationToken token)
        {
            try
            {
                return await AlpacaDeviceRequests.ReadBoolAsync(connection, DeviceType, number, property, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not ObjectDisposedException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }
    }
}
