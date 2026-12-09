using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal enum MountNorthSouthDirection
{
    None,
    North,
    South
}

internal enum MountEastWestDirection
{
    None,
    East,
    West
}

// Provider-defined IDs and labels are presentation choices, not physical rates or units.
internal sealed record MountMotionRate
{
    public string Id { get; }
    public string DisplayName { get; }

    public MountMotionRate(string id, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        Id = id;
        DisplayName = displayName;
    }
}

// A complete rate-choice snapshot for one connected device and adapter session.
internal sealed class MountMotionRateCatalog
{
    public DeviceIdentity Identity { get; }
    public long Revision { get; }
    public System.Collections.Immutable.ImmutableArray<MountMotionRate> Rates { get; }

    public MountMotionRateCatalog(DeviceIdentity identity, long revision, System.Collections.Generic.IEnumerable<MountMotionRate> rates)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        ArgumentNullException.ThrowIfNull(rates);

        var snapshot = System.Collections.Immutable.ImmutableArray.CreateRange(rates);
        if (snapshot.Any(rate => rate is null)) throw new ArgumentException("Rate catalog cannot contain null choices.", nameof(rates));
        if (snapshot.Select(rate => rate.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
            throw new ArgumentException("Rate IDs must be unique within a catalog.", nameof(rates));

        Identity = identity;
        Revision = revision;
        Rates = snapshot;
    }

    public MountMotionRequest CreateRequest(MountNorthSouthDirection northSouth, MountEastWestDirection eastWest, string rateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rateId);
        if (!Rates.Any(rate => string.Equals(rate.Id, rateId, StringComparison.Ordinal)))
            throw new ArgumentException("Rate choice is not present in this catalog.", nameof(rateId));
        return new MountMotionRequest(northSouth, eastWest, rateId, Revision);
    }
}

// RateId must be advertised by RateRevision for this device and session; it is not a physical rate.
internal sealed record MountMotionRequest
{
    public MountNorthSouthDirection NorthSouth { get; }
    public MountEastWestDirection EastWest { get; }
    public string RateId { get; }
    public long RateRevision { get; }

    public MountMotionRequest(MountNorthSouthDirection northSouth, MountEastWestDirection eastWest, string rateId, long rateRevision)
    {
        if (!Enum.IsDefined(northSouth)) throw new ArgumentOutOfRangeException(nameof(northSouth));
        if (!Enum.IsDefined(eastWest)) throw new ArgumentOutOfRangeException(nameof(eastWest));
        if (northSouth == MountNorthSouthDirection.None && eastWest == MountEastWestDirection.None)
            throw new ArgumentException("A motion request must specify at least one direction.");
        ArgumentException.ThrowIfNullOrWhiteSpace(rateId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rateRevision);
        NorthSouth = northSouth;
        EastWest = eastWest;
        RateId = rateId;
        RateRevision = rateRevision;
    }
}

internal enum MountManualMotionObservation
{
    Unknown,
    Moving,
    Stopped
}

internal enum MountStopOutcome
{
    Confirmed,
    NotSent,
    Rejected,
    Unconfirmed
}

internal interface IMountMotionCommands
{
    DeviceIdentity Identity { get; }

    // Returns a complete current snapshot. Revisions increase within a session whenever choices change.
    // A changed catalog does not alter an in-progress motion; a start with an obsolete revision must be rejected before dispatch.
    Task<MountMotionRateCatalog> GetMotionRatesAsync(CancellationToken cancellationToken);

    // NotSent or Rejected means no part of the requested motion could have been applied.
    // Partial, lost or ambiguous results must be Indeterminate; callers must stop after uncertainty.
    // Reject a request with an obsolete rate revision or unadvertised ID before any motion is dispatched.
    // Accepted is only dispatch acceptance, not proof of motion. Exceptions can also leave motion uncertain.
    Task<DeviceCommandDispatch> RequestStartAsync(MountMotionRequest request, CancellationToken cancellationToken);

    // Stops all manual directional movement, including any outstanding timed pulses.
    Task<DeviceCommandDispatch> RequestStopAsync(CancellationToken cancellationToken);

    // Fresh after the stop request in the same device session: Stopped covers both axes and outstanding
    // pulses, not tracking. Return Unknown when the provider cannot establish this observation.
    Task<MountManualMotionObservation> ObserveManualMotionAsync(CancellationToken cancellationToken);
}

internal static class MountStopCoordinator
{
    // The caller/adapter must prevent an earlier or concurrent start from taking effect after confirmation.
    public static async Task<MountStopOutcome> StopAsync(IMountMotionCommands mount, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mount);
        if (cancellationToken.IsCancellationRequested) return MountStopOutcome.NotSent;

        try
        {
            var dispatch = await mount.RequestStopAsync(cancellationToken).ConfigureAwait(false);
            switch (dispatch)
            {
                case DeviceCommandDispatch.NotSent:
                    return MountStopOutcome.NotSent;
                case DeviceCommandDispatch.Rejected:
                    return MountStopOutcome.Rejected;
                case DeviceCommandDispatch.Indeterminate:
                    return MountStopOutcome.Unconfirmed;
                case DeviceCommandDispatch.Accepted:
                    break;
                default:
                    throw new InvalidOperationException("Invalid mount stop dispatch outcome.");
            }

            var observed = await mount.ObserveManualMotionAsync(cancellationToken).ConfigureAwait(false);
            return observed switch
            {
                MountManualMotionObservation.Stopped => MountStopOutcome.Confirmed,
                MountManualMotionObservation.Moving or MountManualMotionObservation.Unknown => MountStopOutcome.Unconfirmed,
                _ => throw new InvalidOperationException("Invalid mount motion observation.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return MountStopOutcome.Unconfirmed;
        }
    }
}
