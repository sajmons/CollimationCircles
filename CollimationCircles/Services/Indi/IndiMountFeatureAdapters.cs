using CollimationCircles.Devices;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

internal static class IndiMount
{
    public const string TrackState = "TELESCOPE_TRACK_STATE";
    public const string Park = "TELESCOPE_PARK";
    public const string Info = "TELESCOPE_INFO";
    public const string MotionNorthSouth = "TELESCOPE_MOTION_NS";
    public const string MotionWestEast = "TELESCOPE_MOTION_WE";
    public const string SlewRate = "TELESCOPE_SLEW_RATE";
    public const string Abort = "TELESCOPE_ABORT_MOTION";

    public static bool IsMount(IndiConnection connection, DeviceIdentity device) =>
        connection.TryGetKind(device, out var kind) && kind == DeviceKind.Telescope;

    public static bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out IndiConnection indi)
    {
        indi = (connection as IndiConnection)!;
        return indi is not null && connection.Connection == device.Connection && IsMount(indi, device);
    }

    public static bool IsConnectionFailure(Exception ex) =>
        ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or DeviceStatusException;
}

internal sealed class IndiMountStateFeatureAdapter : IDeviceFeatureAdapter<IMountStateFeature>
{
    public string ProviderId => IndiDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountStateFeature>? feature)
    {
        feature = null;
        if (!IndiMount.TryCreate(connection, device, out var indi)) return false;
        feature = new DeviceFeature<IMountStateFeature>(device, new State(indi, device));
        return true;
    }

    // A mount without the tracking or park property cannot do either, so it reads as not tracking and not parked.
    private sealed class State(IndiConnection connection, DeviceIdentity identity) : IMountStateFeature
    {
        public DeviceIdentity Identity { get; } = identity;

        public async Task<bool> ReadTrackingAsync(CancellationToken cancellationToken)
        {
            var property = await connection.ReadPropertyAsync(Identity, IndiMount.TrackState, cancellationToken).ConfigureAwait(false);
            return property is not null && property.Switches.GetValueOrDefault("TRACK_ON");
        }

        public Task SetTrackingAsync(bool tracking, CancellationToken cancellationToken) =>
            SendRequired(IndiMount.TrackState, new Dictionary<string, bool> { ["TRACK_ON"] = tracking, ["TRACK_OFF"] = !tracking }, cancellationToken);

        public async Task<bool> ReadParkedAsync(CancellationToken cancellationToken)
        {
            var property = await connection.ReadPropertyAsync(Identity, IndiMount.Park, cancellationToken).ConfigureAwait(false);
            return property is not null && property.Switches.GetValueOrDefault("PARK");
        }

        public Task ParkAsync(CancellationToken cancellationToken) =>
            SendRequired(IndiMount.Park, new Dictionary<string, bool> { ["PARK"] = true }, cancellationToken);

        public Task UnparkAsync(CancellationToken cancellationToken) =>
            SendRequired(IndiMount.Park, new Dictionary<string, bool> { ["UNPARK"] = true }, cancellationToken);

        private Task SendRequired(string property, IReadOnlyDictionary<string, bool> values, CancellationToken cancellationToken)
        {
            if (connection.TryGetProperty(Identity, property) is null) throw new DeviceStatusException($"The INDI mount does not offer '{property}'.");
            return connection.SendSwitchesAsync(Identity, property, values, cancellationToken);
        }
    }
}

internal sealed class IndiMountInfoFeatureAdapter : IDeviceFeatureAdapter<IMountInfoFeature>
{
    public string ProviderId => IndiDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountInfoFeature>? feature)
    {
        feature = null;
        if (!IndiMount.TryCreate(connection, device, out var indi)) return false;
        feature = new DeviceFeature<IMountInfoFeature>(device, new Info(indi, device));
        return true;
    }

    private sealed class Info(IndiConnection connection, DeviceIdentity identity) : IMountInfoFeature
    {
        public DeviceIdentity Identity { get; } = identity;

        public async Task<MountOptics> ReadOpticsAsync(CancellationToken cancellationToken)
        {
            var property = await connection.ReadPropertyAsync(Identity, IndiMount.Info, cancellationToken).ConfigureAwait(false);
            return new MountOptics(Positive(property, "TELESCOPE_FOCAL_LENGTH"), Positive(property, "TELESCOPE_APERTURE"));
        }

        public async Task<MountCoordinates> ReadCoordinatesAsync(CancellationToken cancellationToken)
        {
            // Right ascension is in hours and declination in degrees, as in the Alpaca contract.
            foreach (var name in new[] { "EQUATORIAL_EOD_COORD", "EQUATORIAL_COORD" })
            {
                var property = await connection.ReadPropertyAsync(Identity, name, cancellationToken).ConfigureAwait(false);
                if (property is null) continue;
                return new MountCoordinates(
                    property.Numbers.TryGetValue("RA", out var ra) ? ra : null,
                    property.Numbers.TryGetValue("DEC", out var dec) ? dec : null);
            }
            return new MountCoordinates(null, null);
        }

        private static double? Positive(IndiProperty? property, string element) =>
            property is not null && property.Numbers.TryGetValue(element, out var value) && value > 0 ? value : null;
    }
}

// INDI drivers expose a few named slew rates instead of numeric ones; the app's speed list is mapped onto them by position on its logarithmic scale.
internal sealed class IndiMountMotionFeatureAdapter : IDeviceFeatureAdapter<IMountMotionCommands>
{
    private const long CatalogRevision = 1;

    public string ProviderId => IndiDeviceProvider.Id;

    internal static string RateId(double multiplier) => multiplier.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountMotionCommands>? feature)
    {
        feature = null;
        if (!IndiMount.TryCreate(connection, device, out var indi)) return false;
        feature = new DeviceFeature<IMountMotionCommands>(device, new Motion(indi, device));
        return true;
    }

    private sealed class Motion(IndiConnection connection, DeviceIdentity identity) : IMountMotionCommands
    {
        public DeviceIdentity Identity { get; } = identity;

        public Task<MountMotionRateCatalog> GetMotionRatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new MountMotionRateCatalog(Identity, CatalogRevision,
                TelescopeSpeedScale.Multipliers.Select(m => new MountMotionRate(RateId(m), $"{RateId(m)}x"))));

        public async Task<DeviceCommandDispatch> RequestStartAsync(MountMotionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (cancellationToken.IsCancellationRequested) return DeviceCommandDispatch.NotSent;
            var multiplier = request.RateRevision == CatalogRevision
                ? TelescopeSpeedScale.Multipliers.Cast<double?>().FirstOrDefault(m => RateId(m!.Value) == request.RateId)
                : null;
            if (multiplier is null) return DeviceCommandDispatch.Rejected;

            var northSouth = request.NorthSouth != MountNorthSouthDirection.None;
            var westEast = request.EastWest != MountEastWestDirection.None;
            if ((northSouth && connection.TryGetProperty(Identity, IndiMount.MotionNorthSouth) is null) ||
                (westEast && connection.TryGetProperty(Identity, IndiMount.MotionWestEast) is null))
                return DeviceCommandDispatch.NotSent;

            try
            {
                if (connection.TryGetProperty(Identity, IndiMount.SlewRate) is { } rates && rates.Switches.Keys.ToArray() is { Length: > 0 } names)
                {
                    var index = (int)Math.Round(TelescopeSpeedScale.ToLogarithmicFraction(multiplier.Value) * (names.Length - 1));
                    await connection.SendSwitchesAsync(Identity, IndiMount.SlewRate,
                        new Dictionary<string, bool> { [names[Math.Clamp(index, 0, names.Length - 1)]] = true }, cancellationToken).ConfigureAwait(false);
                }
                if (northSouth)
                    await connection.SendSwitchesAsync(Identity, IndiMount.MotionNorthSouth, new Dictionary<string, bool>
                    {
                        ["MOTION_NORTH"] = request.NorthSouth == MountNorthSouthDirection.North,
                        ["MOTION_SOUTH"] = request.NorthSouth == MountNorthSouthDirection.South
                    }, cancellationToken).ConfigureAwait(false);
                if (westEast)
                    await connection.SendSwitchesAsync(Identity, IndiMount.MotionWestEast, new Dictionary<string, bool>
                    {
                        ["MOTION_WEST"] = request.EastWest == MountEastWestDirection.West,
                        ["MOTION_EAST"] = request.EastWest == MountEastWestDirection.East
                    }, cancellationToken).ConfigureAwait(false);
                return DeviceCommandDispatch.Accepted;
            }
            catch (Exception ex) when (IndiMount.IsConnectionFailure(ex))
            {
                return DeviceCommandDispatch.Indeterminate;
            }
        }

        public async Task<DeviceCommandDispatch> RequestStopAsync(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return DeviceCommandDispatch.NotSent;
            var hasNorthSouth = connection.TryGetProperty(Identity, IndiMount.MotionNorthSouth) is not null;
            var hasWestEast = connection.TryGetProperty(Identity, IndiMount.MotionWestEast) is not null;
            var hasAbort = connection.TryGetProperty(Identity, IndiMount.Abort) is not null;
            if (!hasNorthSouth && !hasWestEast && !hasAbort) return DeviceCommandDispatch.NotSent;

            try
            {
                if (hasNorthSouth)
                    await connection.SendSwitchesAsync(Identity, IndiMount.MotionNorthSouth,
                        new Dictionary<string, bool> { ["MOTION_NORTH"] = false, ["MOTION_SOUTH"] = false }, cancellationToken).ConfigureAwait(false);
                if (hasWestEast)
                    await connection.SendSwitchesAsync(Identity, IndiMount.MotionWestEast,
                        new Dictionary<string, bool> { ["MOTION_WEST"] = false, ["MOTION_EAST"] = false }, cancellationToken).ConfigureAwait(false);
                if (!hasNorthSouth && !hasWestEast)
                    await connection.SendSwitchesAsync(Identity, IndiMount.Abort, new Dictionary<string, bool> { ["ABORT"] = true }, cancellationToken).ConfigureAwait(false);
                return DeviceCommandDispatch.Accepted;
            }
            catch (Exception ex) when (IndiMount.IsConnectionFailure(ex))
            {
                return DeviceCommandDispatch.Indeterminate;
            }
        }

        // The answer to a later query reflects every earlier request on the same stream.
        public async Task<MountManualMotionObservation> ObserveManualMotionAsync(CancellationToken cancellationToken)
        {
            var any = false;
            foreach (var name in new[] { IndiMount.MotionNorthSouth, IndiMount.MotionWestEast })
            {
                var property = await connection.ReadPropertyAsync(Identity, name, cancellationToken).ConfigureAwait(false);
                if (property is null) continue;
                any = true;
                if (property.Switches.Values.Any(on => on)) return MountManualMotionObservation.Moving;
            }
            return any ? MountManualMotionObservation.Stopped : MountManualMotionObservation.Unknown;
        }
    }
}
