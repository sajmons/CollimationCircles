using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Focuser workflow for INDI focusers, built on the provider features of the open INDI server connection. Moves outside the known limits are refused, never clamped.
internal sealed class IndiFocuserControlService(
    IIndiServerService servers,
    IDeviceFeatureRegistry<IFocuserMotionCommands> motionFeatures,
    IDeviceFeatureRegistry<IFocuserPositionFeature> positionFeatures) : IFocuserControlService
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private readonly object sync = new();
    private Selection? selection;
    private bool moveInProgress;

    internal TimeSpan MovePollInterval { get; set; } = TimeSpan.FromMilliseconds(200);
    internal TimeSpan MoveTimeout { get; set; } = TimeSpan.FromSeconds(120);

    private sealed record Selection(Focuser Focuser, DeviceIdentity Identity, IFocuserMotionCommands Motion, IFocuserPositionFeature Position);

    public Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) => throw new NotSupportedException("INDI focusers are listed from the server's device snapshot.");

    public async Task<int?> SelectFocuserAsync(Focuser focuser)
    {
        ArgumentNullException.ThrowIfNull(focuser);
        var connection = servers.GetConnection(focuser.ServerAddress, focuser.ServerPort)
            ?? throw new InvalidOperationException("The INDI server of the focuser is not connected.");
        var identity = new DeviceIdentity(connection.Connection, focuser.Name);
        if (!motionFeatures.TryCreate(connection, identity, out var motion) || motion is null ||
            !positionFeatures.TryCreate(connection, identity, out var position) || position is null)
            throw new InvalidOperationException("The INDI focuser is not available on this server.");

        var selected = new Selection(focuser, identity, motion.Value, position.Value);
        var state = await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        lock (sync) selection = selected;
        logger.Info($"INDI focuser '{focuser.Name}': absolute={state.IsAbsolute}, position={state.Position}, range={state.Limits.MinimumPosition}..{state.Limits.MaximumPosition}, maxIncrement={state.Limits.MaximumRelativeSteps}");
        return ToInt(state.Position);
    }

    public void ClearSelectedFocuser()
    {
        lock (sync) selection = null;
    }

    public Task ReleaseServerAsync(string address, int port)
    {
        lock (sync)
        {
            if (selection?.Focuser is { } focuser && focuser.IsOnIndiServer(address, port)) selection = null;
        }
        return Task.CompletedTask;
    }

    public async Task<int?> MoveByAsync(int steps)
    {
        Selection selected;
        lock (sync)
        {
            selected = selection ?? throw new InvalidOperationException("No focuser is selected.");
            if (moveInProgress) throw new FocuserMotionUnconfirmedException("Previous focuser motion has not finished.");
            moveInProgress = true;
        }

        var dispatched = false;
        try
        {
            var state = await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (steps == 0) return ToInt(state.Position);

            var size = Math.Abs((long)steps);
            if (!state.Limits.IsWithinKnownRelativeLimit(size) ||
                (state.IsAbsolute && !state.Limits.IsWithinKnownPositionLimits(state.Position!.Value + steps)))
                throw new FocuserMoveRefusedException($"Focuser move by {steps} step(s) is outside the focuser limits.");

            var request = new FocuserMoveRequest.Relative(steps < 0 ? FocuserDirection.Inward : FocuserDirection.Outward, size);
            dispatched = true;
            var dispatch = await selected.Motion.RequestMoveAsync(request, CancellationToken.None).ConfigureAwait(false);
            switch (dispatch)
            {
                case DeviceCommandDispatch.Accepted:
                    break;
                case DeviceCommandDispatch.NotSent or DeviceCommandDispatch.Rejected:
                    dispatched = false;
                    throw new InvalidOperationException($"Focuser move was not performed ({dispatch}).");
                default:
                    throw new FocuserMotionUnconfirmedException("Focuser move dispatch is unconfirmed.");
            }

            await WaitForMoveEndAsync(selected).ConfigureAwait(false);
            int? result = null;
            try { result = ToInt((await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false)).Position); }
            catch (Exception ex) { logger.Debug(ex, "Could not read the INDI focuser position after the move."); }
            logger.Info($"INDI focuser moved by {steps} step(s); position={result?.ToString() ?? "unknown"}.");
            return result;
        }
        catch (Exception ex) when (dispatched && ex is not FocuserMotionUnconfirmedException)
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
        Selection selected;
        lock (sync) selected = selection ?? throw new InvalidOperationException("No focuser is selected.");

        try
        {
            var outcome = await FocuserHaltCoordinator.HaltAsync(selected.Motion, CancellationToken.None).ConfigureAwait(false);
            if (outcome != FocuserHaltOutcome.Confirmed)
                throw new FocuserMotionUnconfirmedException($"Focuser halt could not be confirmed ({outcome}).");
            logger.Info("INDI focuser halt confirmed.");
        }
        catch (Exception ex) when (ex is not FocuserMotionUnconfirmedException)
        {
            throw new FocuserMotionUnconfirmedException("Focuser halt could not be confirmed.", ex);
        }
    }

    private async Task WaitForMoveEndAsync(Selection selected)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var observation = await selected.Motion.ObserveQuiescenceAsync(CancellationToken.None).ConfigureAwait(false);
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

    private static int? ToInt(long? position) => position.HasValue ? checked((int)position.Value) : null;
}

// Sends each focuser operation to the service of the provider that owns the selected focuser; only that provider's selection is active.
internal sealed class RoutedFocuserControlService(IFocuserControlService alpaca, IFocuserControlService indi) : IFocuserControlService
{
    private readonly object sync = new();
    private bool indiActive;

    public Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) => alpaca.DiscoverFocusersAsync(address, port);

    public async Task<int?> SelectFocuserAsync(Focuser focuser)
    {
        ArgumentNullException.ThrowIfNull(focuser);
        var position = await (focuser.IsIndi ? indi.SelectFocuserAsync(focuser) : alpaca.SelectFocuserAsync(focuser)).ConfigureAwait(false);
        lock (sync) indiActive = focuser.IsIndi;
        return position;
    }

    public void ClearSelectedFocuser()
    {
        indi.ClearSelectedFocuser();
        alpaca.ClearSelectedFocuser();
    }

    public async Task ReleaseServerAsync(string address, int port)
    {
        await indi.ReleaseServerAsync(address, port).ConfigureAwait(false);
        await alpaca.ReleaseServerAsync(address, port).ConfigureAwait(false);
    }

    public Task<int?> MoveByAsync(int steps) => Active().MoveByAsync(steps);

    public Task HaltAsync() => Active().HaltAsync();

    private IFocuserControlService Active()
    {
        lock (sync) return indiActive ? indi : alpaca;
    }
}
