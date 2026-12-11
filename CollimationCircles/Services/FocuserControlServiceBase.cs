using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

internal interface IFocuserTarget
{
    IFocuserMotionCommands Motion { get; }
    IFocuserPositionFeature Position { get; }
}

// The provider-independent focuser workflow: moving, halting and tracking whether the motion is confirmed stopped.
// A provider supplies discovery, selection and the checks that its selection is still current. Moves outside the known limits are refused, never clamped.
internal abstract class FocuserControlServiceBase : IFocuserControlService
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    // Guards the selection of the derived service together with the motion state, so that they change atomically.
    protected readonly object sync = new();
    private bool moveInProgress;
    private bool haltInProgress;
    private bool stopUnconfirmed;
    private long haltVersion;

    internal TimeSpan MovePollInterval { get; set; } = TimeSpan.FromMilliseconds(200);
    internal TimeSpan MoveTimeout { get; set; } = TimeSpan.FromSeconds(120);

    // A failed or ambiguous dispatch cannot be cleared by a halt observation alone: the
    // server might still execute the earlier request after responding to the halt.
    internal bool IsStopUnconfirmed { get { lock (sync) return stopUnconfirmed; } }

    public abstract Task<List<Focuser>> DiscoverFocusersAsync(string address, int port);
    public abstract Task<int?> SelectFocuserAsync(Focuser focuser);
    public abstract void ClearSelectedFocuser();
    public abstract Task ReleaseServerAsync(string address, int port);

    protected abstract IFocuserTarget? SelectedLocked { get; }

    protected virtual IFocuserTarget AcquireForMoveLocked() => SelectedLocked ?? throw new InvalidOperationException("No focuser is selected.");

    protected virtual void EnsureCurrentLocked(IFocuserTarget target) { }

    protected virtual void EnsureHaltTargetCurrentLocked(IFocuserTarget target) { }

    protected void EnsureSwitchAllowedLocked()
    {
        if (moveInProgress || haltInProgress || stopUnconfirmed)
            throw new FocuserMotionUnconfirmedException("Focuser motion has not been confirmed stopped.");
    }

    // A new selection starts without a motion that was left unconfirmed on the previous one.
    protected void ResetUnconfirmedStopLocked() => stopUnconfirmed = false;

    /// <summary>
    /// Moves the focuser by a number of steps (negative values move towards zero) and waits until the movement finishes.
    /// Returns the resulting position when the focuser reports one. Requests beyond the focuser limits are refused.
    /// </summary>
    public async Task<int?> MoveByAsync(int steps)
    {
        IFocuserTarget selected;
        long version;
        lock (sync)
        {
            if (moveInProgress || haltInProgress || stopUnconfirmed)
                throw new FocuserMotionUnconfirmedException("Previous focuser motion has not been confirmed stopped.");
            selected = AcquireForMoveLocked();
            moveInProgress = true;
            version = haltVersion;
        }

        try
        {
            var state = await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            CheckMoveCurrent(selected, version);
            if (steps == 0) return ToInt(state.Position);

            long size = Math.Abs((long)steps);
            if (!state.Limits.IsWithinKnownRelativeLimit(size) ||
                (state.IsAbsolute && !state.Limits.IsWithinKnownPositionLimits(state.Position!.Value + steps)))
                throw new FocuserMoveRefusedException($"Focuser move by {steps} step(s) is outside the focuser limits.");

            var request = new FocuserMoveRequest.Relative(steps < 0 ? FocuserDirection.Inward : FocuserDirection.Outward, size);
            lock (sync)
            {
                CheckMoveCurrentLocked(selected, version);
                stopUnconfirmed = true;
            }

            var dispatch = await selected.Motion.RequestMoveAsync(request, CancellationToken.None).ConfigureAwait(false);
            switch (dispatch)
            {
                case DeviceCommandDispatch.Accepted:
                    break;
                case DeviceCommandDispatch.NotSent or DeviceCommandDispatch.Rejected:
                    lock (sync)
                    {
                        if (!haltInProgress && version == haltVersion) stopUnconfirmed = false;
                    }
                    throw new InvalidOperationException($"Focuser move was not performed ({dispatch}).");
                default:
                    throw new FocuserMotionUnconfirmedException("Focuser move dispatch is unconfirmed.");
            }

            await WaitForMoveEndAsync(selected, version).ConfigureAwait(false);

            int? result = null;
            try { result = ToInt((await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false)).Position); }
            catch (Exception ex) { logger.Debug(ex, "Could not read the focuser position after the move."); }
            lock (sync)
            {
                CheckMoveCurrentLocked(selected, version);
                stopUnconfirmed = false;
            }
            logger.Info($"Focuser moved by {steps} step(s); position={result?.ToString() ?? "unknown"}.");
            return result;
        }
        catch (Exception ex) when (ex is not FocuserMotionUnconfirmedException && IsStopUnconfirmed)
        {
            throw new FocuserMotionUnconfirmedException("Focuser motion has not been confirmed stopped.", ex);
        }
        finally
        {
            lock (sync) moveInProgress = false;
        }
    }

    public async Task HaltAsync()
    {
        IFocuserTarget selected;
        lock (sync)
        {
            selected = SelectedLocked ?? throw new InvalidOperationException("No focuser is selected.");
            if (haltInProgress) throw new FocuserMotionUnconfirmedException("A focuser halt is already in progress.");
            haltInProgress = true;
            haltVersion++;
            stopUnconfirmed = true;
        }

        try
        {
            lock (sync) EnsureHaltTargetCurrentLocked(selected);
            var outcome = await FocuserHaltCoordinator.HaltAsync(selected.Motion, CancellationToken.None).ConfigureAwait(false);
            if (outcome != FocuserHaltOutcome.Confirmed)
                throw new FocuserMotionUnconfirmedException($"Focuser halt could not be confirmed ({outcome}).");
            lock (sync)
            {
                EnsureHaltTargetCurrentLocked(selected);
                stopUnconfirmed = false;
            }
            logger.Info("Focuser halt confirmed.");
        }
        catch (Exception ex) when (ex is not FocuserMotionUnconfirmedException)
        {
            throw new FocuserMotionUnconfirmedException("Focuser halt could not be confirmed.", ex);
        }
        finally { lock (sync) haltInProgress = false; }
    }

    private async Task WaitForMoveEndAsync(IFocuserTarget selected, long version)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            CheckMoveCurrent(selected, version);
            var observation = await selected.Motion.ObserveQuiescenceAsync(CancellationToken.None).ConfigureAwait(false);
            CheckMoveCurrent(selected, version);
            switch (observation)
            {
                case FocuserMotionObservation.Stopped:
                    return;
                case FocuserMotionObservation.Unknown:
                    throw new FocuserMotionUnconfirmedException("Focuser motion could not be observed.");
            }
            if (timer.Elapsed > MoveTimeout) throw new TimeoutException("Focuser movement did not finish in time.");
            await Task.Delay(MovePollInterval).ConfigureAwait(false);
        }
    }

    protected static int? ToInt(long? position) => position.HasValue ? checked((int)position.Value) : null;

    private void CheckMoveCurrent(IFocuserTarget target, long version)
    {
        lock (sync) CheckMoveCurrentLocked(target, version);
    }

    private void CheckMoveCurrentLocked(IFocuserTarget target, long version)
    {
        EnsureCurrentLocked(target);
        if (version != haltVersion) throw new InvalidOperationException("Focuser move was interrupted by halt.");
    }
}
