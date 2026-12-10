using CollimationCircles.Devices;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Values of one INDI property as last reported by the server.
internal sealed record IndiProperty(
    string State,
    IReadOnlyDictionary<string, double> Numbers,
    IReadOnlyDictionary<string, double> Minimums,
    IReadOnlyDictionary<string, double> Maximums,
    IReadOnlyDictionary<string, bool> Switches)
{
    public bool IsBusy => State == "Busy";
}

internal static class IndiFocuser
{
    public const string AbsolutePosition = "ABS_FOCUS_POSITION";
    public const string AbsoluteElement = "FOCUS_ABSOLUTE_POSITION";
    public const string RelativePosition = "REL_FOCUS_POSITION";
    public const string RelativeElement = "FOCUS_RELATIVE_POSITION";
    public const string Motion = "FOCUS_MOTION";
    public const string Abort = "FOCUS_ABORT_MOTION";

    public static bool IsFocuser(IndiConnection connection, DeviceIdentity device) =>
        connection.TryGetKind(device, out var kind) && kind == DeviceKind.Focuser &&
        (connection.TryGetProperty(device, AbsolutePosition) is not null || connection.TryGetProperty(device, RelativePosition) is not null);
}

internal sealed class IndiFocuserPositionFeatureAdapter : IDeviceFeatureAdapter<IFocuserPositionFeature>
{
    public string ProviderId => IndiDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IFocuserPositionFeature>? feature)
    {
        feature = null;
        if (connection is not IndiConnection indi || connection.Connection != device.Connection || !IndiFocuser.IsFocuser(indi, device)) return false;
        feature = new DeviceFeature<IFocuserPositionFeature>(device, new Position(indi, device));
        return true;
    }

    private sealed class Position(IndiConnection connection, DeviceIdentity identity) : IFocuserPositionFeature
    {
        public DeviceIdentity Identity { get; } = identity;

        public async Task<FocuserPositionState> ReadAsync(CancellationToken cancellationToken)
        {
            var relative = connection.TryGetProperty(Identity, IndiFocuser.RelativePosition);
            long? maximumRelative = relative is not null && relative.Maximums.TryGetValue(IndiFocuser.RelativeElement, out var max) && max >= 1
                ? (long)Math.Floor(max)
                : null;

            var absolute = await connection.ReadPropertyAsync(Identity, IndiFocuser.AbsolutePosition, cancellationToken).ConfigureAwait(false);
            if (absolute is null)
            {
                if (relative is null) throw new DeviceStatusException("The INDI focuser has no position property.");
                return new FocuserPositionState(null, false, new FocuserMotionLimits(null, null, maximumRelative));
            }

            if (!absolute.Numbers.TryGetValue(IndiFocuser.AbsoluteElement, out var position))
                throw new DeviceStatusException("The INDI focuser did not report its position.");
            long? minimum = absolute.Minimums.TryGetValue(IndiFocuser.AbsoluteElement, out var min) ? (long)Math.Ceiling(min) : null;
            long? maximum = absolute.Maximums.TryGetValue(IndiFocuser.AbsoluteElement, out var maxPosition) ? (long)Math.Floor(maxPosition) : null;
            if (minimum.HasValue && maximum.HasValue && minimum > maximum) minimum = maximum = null;
            return new FocuserPositionState((long)Math.Round(position), true, new FocuserMotionLimits(minimum, maximum, maximumRelative));
        }
    }
}

internal sealed class IndiFocuserMotionFeatureAdapter : IDeviceFeatureAdapter<IFocuserMotionCommands>
{
    public string ProviderId => IndiDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IFocuserMotionCommands>? feature)
    {
        feature = null;
        if (connection is not IndiConnection indi || connection.Connection != device.Connection || !IndiFocuser.IsFocuser(indi, device)) return false;
        feature = new DeviceFeature<IFocuserMotionCommands>(device, new Motion(indi, device));
        return true;
    }

    private sealed class Motion(IndiConnection connection, DeviceIdentity identity) : IFocuserMotionCommands
    {
        public DeviceIdentity Identity { get; } = identity;

        public async Task<DeviceCommandDispatch> RequestMoveAsync(FocuserMoveRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (cancellationToken.IsCancellationRequested) return DeviceCommandDispatch.NotSent;
            if (FocuserQuarantine.IsQuarantined(Identity)) return DeviceCommandDispatch.NotSent;
            var hasAbsolute = connection.TryGetProperty(Identity, IndiFocuser.AbsolutePosition) is not null;
            var hasRelative = connection.TryGetProperty(Identity, IndiFocuser.RelativePosition) is not null;

            try
            {
                switch (request)
                {
                    case FocuserMoveRequest.Absolute absolute:
                        if (!hasAbsolute) return DeviceCommandDispatch.NotSent;
                        await SendAbsoluteAsync(absolute.Position, cancellationToken).ConfigureAwait(false);
                        return DeviceCommandDispatch.Accepted;

                    case FocuserMoveRequest.Relative relative when hasRelative:
                        await connection.SendSwitchesAsync(Identity, IndiFocuser.Motion, new Dictionary<string, bool>
                        {
                            ["FOCUS_INWARD"] = relative.Direction == FocuserDirection.Inward,
                            ["FOCUS_OUTWARD"] = relative.Direction == FocuserDirection.Outward
                        }, cancellationToken).ConfigureAwait(false);
                        await connection.SendNumbersAsync(Identity, IndiFocuser.RelativePosition,
                            new Dictionary<string, double> { [IndiFocuser.RelativeElement] = relative.Steps }, cancellationToken).ConfigureAwait(false);
                        return DeviceCommandDispatch.Accepted;

                    case FocuserMoveRequest.Relative relative when hasAbsolute:
                        // Absolute-only drivers: the target is derived from a fresh position; inward lowers the position.
                        var current = await connection.ReadPropertyAsync(Identity, IndiFocuser.AbsolutePosition, cancellationToken).ConfigureAwait(false);
                        if (current is null || !current.Numbers.TryGetValue(IndiFocuser.AbsoluteElement, out var position)) return DeviceCommandDispatch.NotSent;
                        var target = (long)Math.Round(position) + (relative.Direction == FocuserDirection.Inward ? -relative.Steps : relative.Steps);
                        await SendAbsoluteAsync(target, cancellationToken).ConfigureAwait(false);
                        return DeviceCommandDispatch.Accepted;

                    default:
                        return DeviceCommandDispatch.NotSent;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or DeviceStatusException)
            {
                FocuserQuarantine.Mark(Identity);
                return DeviceCommandDispatch.Indeterminate;
            }
        }

        public async Task<DeviceCommandDispatch> RequestHaltAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return DeviceCommandDispatch.NotSent;
            if (connection.TryGetProperty(Identity, IndiFocuser.Abort) is null) return DeviceCommandDispatch.NotSent;
            try
            {
                await connection.SendSwitchesAsync(Identity, IndiFocuser.Abort, new Dictionary<string, bool> { ["ABORT"] = true }, cancellationToken).ConfigureAwait(false);
                return DeviceCommandDispatch.Accepted;
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or DeviceStatusException)
            {
                return DeviceCommandDispatch.Indeterminate;
            }
        }

        // INDI processes requests in order on one stream, so an answer to a later query reflects every earlier accepted request.
        // A quarantined focuser is only reported stopped once it has been safely re-adopted.
        public async Task<FocuserMotionObservation> ObserveMotionAsync(CancellationToken cancellationToken)
        {
            if (FocuserQuarantine.IsQuarantined(Identity))
            {
                var released = await FocuserQuarantine.TryReadoptAsync(Identity, async token => await ObserveAsync(token).ConfigureAwait(false) switch
                {
                    FocuserMotionObservation.Stopped => false,
                    FocuserMotionObservation.Moving => true,
                    _ => (bool?)null
                }, cancellationToken).ConfigureAwait(false);
                if (!released) return FocuserMotionObservation.Unknown;
            }
            return await ObserveAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task<FocuserMotionObservation> ObserveQuiescenceAsync(CancellationToken cancellationToken) => ObserveAsync(cancellationToken);

        private async Task<FocuserMotionObservation> ObserveAsync(CancellationToken cancellationToken)
        {
            var any = false;
            foreach (var property in new[] { IndiFocuser.AbsolutePosition, IndiFocuser.RelativePosition })
            {
                var value = await connection.ReadPropertyAsync(Identity, property, cancellationToken).ConfigureAwait(false);
                if (value is null) continue;
                any = true;
                if (value.IsBusy) return FocuserMotionObservation.Moving;
            }
            return any ? FocuserMotionObservation.Stopped : FocuserMotionObservation.Unknown;
        }

        private Task SendAbsoluteAsync(long position, CancellationToken cancellationToken) =>
            connection.SendNumbersAsync(Identity, IndiFocuser.AbsolutePosition,
                new Dictionary<string, double> { [IndiFocuser.AbsoluteElement] = position }, cancellationToken);
    }
}
