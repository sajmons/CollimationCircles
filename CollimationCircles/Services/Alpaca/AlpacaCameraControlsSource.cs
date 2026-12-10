using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal interface IAlpacaCameraControlsSource
{
    // Reads the capabilities of the camera at the given endpoint number.
    Task<CameraControlCapabilities> ReadAsync(ConnectionIdentity connection, int deviceNumber, CancellationToken cancellationToken);
}

internal sealed class AlpacaCameraControlsSource(IDeviceProviderRegistry providers, IDeviceFeatureRegistry<ICameraControlsFeature> features) : IAlpacaCameraControlsSource
{
    private readonly IDeviceProviderRegistry providers = providers ?? throw new ArgumentNullException(nameof(providers));
    private readonly IDeviceFeatureRegistry<ICameraControlsFeature> features = features ?? throw new ArgumentNullException(nameof(features));

    public async Task<CameraControlCapabilities> ReadAsync(ConnectionIdentity connectionIdentity, int deviceNumber, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionIdentity);
        var device = AlpacaDeviceProvider.Identity(connectionIdentity, DeviceStatusKind.Camera, deviceNumber);

        // The connection is short-lived: no discovery runs, so the endpoint number is used as given.
        var connection = await providers.OpenConnectionAsync(connectionIdentity, cancellationToken).ConfigureAwait(false);
        try
        {
            if (!features.TryCreate(connection, device, out var feature) || feature is null)
                throw new InvalidOperationException("The Alpaca camera does not support reading its controls.");
            return await feature.Value.ReadCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
