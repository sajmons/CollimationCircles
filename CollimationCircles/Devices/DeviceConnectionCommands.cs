using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal enum DeviceCommandDispatch
{
    NotSent,
    Rejected,
    Accepted,
    Indeterminate
}

internal enum DeviceDisconnectOutcome
{
    Confirmed,
    NotSent,
    Rejected,
    Unconfirmed
}

internal interface IDeviceConnectionCommands
{
    DeviceIdentity Identity { get; }

    // NotSent and Rejected require positive evidence; all uncertain dispatch outcomes are Indeterminate.
    Task<DeviceCommandDispatch> RequestDisconnectAsync(CancellationToken cancellationToken);

    // This must be a fresh observation after the request, not a cached pre-request value.
    Task<DeviceConnectionState> ObserveConnectionAsync(CancellationToken cancellationToken);
}

internal static class DeviceDisconnectCoordinator
{
    public static async Task<DeviceDisconnectOutcome> DisconnectAsync(
        IDeviceConnectionCommands device, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (cancellationToken.IsCancellationRequested) return DeviceDisconnectOutcome.NotSent;

        try
        {
            var dispatch = await device.RequestDisconnectAsync(cancellationToken).ConfigureAwait(false);
            switch (dispatch)
            {
                case DeviceCommandDispatch.NotSent:
                    return DeviceDisconnectOutcome.NotSent;
                case DeviceCommandDispatch.Rejected:
                    return DeviceDisconnectOutcome.Rejected;
                case DeviceCommandDispatch.Indeterminate:
                    return DeviceDisconnectOutcome.Unconfirmed;
                case DeviceCommandDispatch.Accepted:
                    break;
                default:
                    throw new InvalidOperationException("Invalid device command dispatch outcome.");
            }

            var observed = await device.ObserveConnectionAsync(cancellationToken).ConfigureAwait(false);
            return observed switch
            {
                DeviceConnectionState.Disconnected => DeviceDisconnectOutcome.Confirmed,
                DeviceConnectionState.Connected or DeviceConnectionState.Unknown => DeviceDisconnectOutcome.Unconfirmed,
                _ => throw new InvalidOperationException("Invalid device connection observation.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return DeviceDisconnectOutcome.Unconfirmed;
        }
    }
}
