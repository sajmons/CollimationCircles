using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal enum FocuserDirection
{
    Inward,
    Outward
}

// Values are device-native steps, not physical distances. Limits are inclusive when known.
internal sealed record FocuserMotionLimits
{
    public long? MinimumPosition { get; }
    public long? MaximumPosition { get; }
    public long? MaximumRelativeSteps { get; }

    public FocuserMotionLimits(long? minimumPosition, long? maximumPosition, long? maximumRelativeSteps)
    {
        if (minimumPosition.HasValue && maximumPosition.HasValue && minimumPosition > maximumPosition)
            throw new ArgumentException("Minimum position must not exceed maximum position.");
        if (maximumRelativeSteps is <= 0) throw new ArgumentOutOfRangeException(nameof(maximumRelativeSteps));
        MinimumPosition = minimumPosition;
        MaximumPosition = maximumPosition;
        MaximumRelativeSteps = maximumRelativeSteps;
    }

    // A true result only means no known limit was violated, not that the request is supported or safe.
    public bool IsWithinKnownPositionLimits(long position) =>
        (!MinimumPosition.HasValue || position >= MinimumPosition.Value) &&
        (!MaximumPosition.HasValue || position <= MaximumPosition.Value);

    public bool IsWithinKnownRelativeLimit(long steps) => steps > 0 &&
        (!MaximumRelativeSteps.HasValue || steps <= MaximumRelativeSteps.Value);
}

internal abstract record FocuserMoveRequest
{
    private FocuserMoveRequest() { }

    internal sealed record Absolute(long Position) : FocuserMoveRequest;

    internal sealed record Relative : FocuserMoveRequest
    {
        public FocuserDirection Direction { get; }
        public long Steps { get; }

        public Relative(FocuserDirection direction, long steps)
        {
            if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
            if (steps <= 0) throw new ArgumentOutOfRangeException(nameof(steps));
            Direction = direction;
            Steps = steps;
        }
    }
}

internal enum FocuserMotionObservation
{
    Unknown,
    Moving,
    Stopped
}

internal enum FocuserHaltOutcome
{
    Confirmed,
    NotSent,
    Rejected,
    Unconfirmed
}

internal interface IFocuserMotionCommands
{
    DeviceIdentity Identity { get; }

    // NotSent or Rejected requires evidence that no movement was initiated. Accepted is not completion.
    // Indeterminate, cancellation after dispatch, or exceptions can leave the focuser moving.
    Task<DeviceCommandDispatch> RequestMoveAsync(FocuserMoveRequest request, CancellationToken cancellationToken);
    Task<DeviceCommandDispatch> RequestHaltAsync(CancellationToken cancellationToken);

    // A fresh observation after the halt for the same device and session; unavailable evidence is Unknown.
    // Stopped also requires evidence that earlier ambiguous moves cannot still take effect after the halt.
    Task<FocuserMotionObservation> ObserveMotionAsync(CancellationToken cancellationToken);

    // Fresh for this session after an accepted move, or at session start. Stopped requires evidence
    // that the accepted move completed and that no earlier move can still take effect later.
    Task<FocuserMotionObservation> ObserveQuiescenceAsync(CancellationToken cancellationToken);
}

internal static class FocuserHaltCoordinator
{
    // Caller and adapter must prevent pending or concurrent move requests taking effect after confirmation.
    public static async Task<FocuserHaltOutcome> HaltAsync(IFocuserMotionCommands focuser, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(focuser);
        if (cancellationToken.IsCancellationRequested) return FocuserHaltOutcome.NotSent;
        try
        {
            var dispatch = await focuser.RequestHaltAsync(cancellationToken).ConfigureAwait(false);
            switch (dispatch)
            {
                case DeviceCommandDispatch.NotSent: return FocuserHaltOutcome.NotSent;
                case DeviceCommandDispatch.Rejected: return FocuserHaltOutcome.Rejected;
                case DeviceCommandDispatch.Indeterminate: return FocuserHaltOutcome.Unconfirmed;
                case DeviceCommandDispatch.Accepted: break;
                default: throw new InvalidOperationException("Invalid focuser halt dispatch outcome.");
            }

            var observed = await focuser.ObserveMotionAsync(cancellationToken).ConfigureAwait(false);
            return observed switch
            {
                FocuserMotionObservation.Stopped => FocuserHaltOutcome.Confirmed,
                FocuserMotionObservation.Moving or FocuserMotionObservation.Unknown => FocuserHaltOutcome.Unconfirmed,
                _ => throw new InvalidOperationException("Invalid focuser motion observation.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FocuserHaltOutcome.Unconfirmed;
        }
    }
}
