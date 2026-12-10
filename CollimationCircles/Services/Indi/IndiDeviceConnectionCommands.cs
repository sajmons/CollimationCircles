using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Disconnect contract of an INDI device: the CONNECTION switch is the request, a fresh getProperties round trip is the observation.
internal sealed class IndiDeviceConnectionCommands(IndiConnection connection, DeviceIdentity identity, TimeSpan confirmationTimeout, TimeSpan confirmationDelay) : IDeviceConnectionCommands
{
    private readonly IndiConnection connection = connection ?? throw new ArgumentNullException(nameof(connection));

    public DeviceIdentity Identity { get; } = identity;

    public async Task<DeviceCommandDispatch> RequestDisconnectAsync(CancellationToken cancellationToken)
    {
        if (!connection.TryGetDevice(Identity)) return DeviceCommandDispatch.NotSent;
        try
        {
            await connection.SetConnectionAsync(Identity, false, cancellationToken).ConfigureAwait(false);
            return DeviceCommandDispatch.Accepted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return DeviceCommandDispatch.Indeterminate;
        }
        catch (DeviceStatusException) when (!connection.TryGetDevice(Identity))
        {
            return DeviceCommandDispatch.NotSent;
        }
        catch (Exception)
        {
            // The switch may have reached the server before the failure.
            return DeviceCommandDispatch.Indeterminate;
        }
    }

    public async Task<DeviceConnectionState> ObserveConnectionAsync(CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(confirmationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            // Drivers apply the change asynchronously, so the first answer can still show the previous state.
            while (true)
            {
                if (!await connection.ReadConnectionAsync(Identity, linked.Token).ConfigureAwait(false))
                    return DeviceConnectionState.Disconnected;
                if (connection.TryGetConnectionFailure(Identity, out _)) return DeviceConnectionState.Connected;
                await Task.Delay(confirmationDelay, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return DeviceConnectionState.Unknown;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DeviceConnectionState.Unknown;
        }
    }
}
