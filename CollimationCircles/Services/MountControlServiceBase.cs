using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

internal interface IMountTarget
{
    TelescopeMount Mount { get; }
    IMountStateFeature State { get; }
    IMountInfoFeature Info { get; }
    IMountMotionCommands Motion { get; }
}

// The provider-independent mount workflow: manual motion, tracking, parking, optics and coordinates.
// A provider supplies discovery, selection and the check that a selection is still current.
internal abstract class MountControlServiceBase : ITelescopeControlService
{
    // Guards the selection of the derived service together with the pending motion.
    protected readonly object sync = new();
    // The target whose manual motion has not been confirmed stopped.
    private IMountTarget? motionSelection;

    public abstract Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port);
    public abstract void SelectMount(TelescopeMount mount);
    public abstract void ClearSelectedMount();
    public abstract Task ReleaseServerAsync(string address, int port);

    protected abstract IMountTarget? SelectedLocked { get; }

    protected IMountTarget? MotionSelectionLocked => motionSelection;

    protected void ClearMotionSelectionLocked() => motionSelection = null;

    // Returns the selection a request may use, or throws when there is none or it is no longer current.
    protected virtual IMountTarget GetSelection()
    {
        lock (sync) return SelectedLocked ?? throw new InvalidOperationException("No telescope mount is selected.");
    }

    protected virtual void EnsureCurrent(IMountTarget target)
    {
        lock (sync)
        {
            if (!ReferenceEquals(SelectedLocked, target)) throw new InvalidOperationException("The selected telescope mount changed during the request.");
        }
    }

    protected virtual void RefreshFeaturesLocked(IMountTarget target) { }

    // Called under the lock once the pending motion has been confirmed stopped.
    protected virtual void OnMotionStopConfirmedLocked() { }

    protected virtual Task AfterMotionStopConfirmedAsync() => Task.CompletedTask;

    public async Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token)
    {
        var selected = GetSelection();
        token.ThrowIfCancellationRequested();
        var catalog = await selected.Motion.GetMotionRatesAsync(token).ConfigureAwait(false);
        var rate = SelectRate(catalog, speed);
        var (northSouth, eastWest) = ToDirections(direction);
        var request = catalog.CreateRequest(northSouth, eastWest, rate.Id);

        bool hadPendingMotion;
        lock (sync)
        {
            if (motionSelection is not null && !ReferenceEquals(motionSelection, selected))
                throw new MotionNotStartedException("Previous telescope motion has not been stopped.");
            hadPendingMotion = motionSelection is not null;
            motionSelection = selected;
        }

        // An exception here does not prove that nothing was dispatched, so the motion stays pending until a stop is confirmed.
        var dispatch = await selected.Motion.RequestStartAsync(request, token).ConfigureAwait(false);
        if (dispatch == DeviceCommandDispatch.NotSent && !hadPendingMotion)
            lock (sync)
            {
                if (ReferenceEquals(motionSelection, selected)) motionSelection = null;
            }

        EnsureCurrent(selected);
        switch (dispatch)
        {
            case DeviceCommandDispatch.Accepted:
                return;
            case DeviceCommandDispatch.NotSent:
                token.ThrowIfCancellationRequested();
                throw new MotionNotStartedException("Telescope motion was not started.");
            default:
                throw new InvalidOperationException("Telescope motion start was not confirmed.");
        }
    }

    public async Task StopMotion()
    {
        IMountTarget target;
        lock (sync)
        {
            target = motionSelection ?? SelectedLocked ?? throw new InvalidOperationException("No telescope mount is selected.");
            RefreshFeaturesLocked(target);
        }
        var outcome = await MountStopCoordinator.StopAsync(target.Motion, CancellationToken.None).ConfigureAwait(false);
        if (outcome != MountStopOutcome.Confirmed) throw new InvalidOperationException("Telescope motion could not be confirmed stopped.");

        bool cleared = false;
        lock (sync)
        {
            if (ReferenceEquals(motionSelection, target))
            {
                motionSelection = null;
                cleared = true;
                OnMotionStopConfirmedLocked();
            }
        }
        if (cleared) await AfterMotionStopConfirmedAsync().ConfigureAwait(false);
    }

    // The nearest advertised rate on a logarithmic scale, because the speed list is a geometric series of sidereal multiples.
    internal static MountMotionRate SelectRate(MountMotionRateCatalog catalog, double speed)
    {
        double target = Math.Log(Math.Max(TelescopeSpeedScale.ToMultiplier(speed), 1e-9));
        var best = TelescopeSpeedScale.Multipliers
            .Select(m => (Rate: catalog.Rates.FirstOrDefault(r => r.Id == Alpaca.AlpacaMountMotionFeatureAdapter.RateId(m)), Distance: Math.Abs(Math.Log(m) - target)))
            .Where(c => c.Rate is not null)
            .OrderBy(c => c.Distance)
            .FirstOrDefault();
        return best.Rate ?? throw new InvalidOperationException("The telescope advertises no motion rates.");
    }

    internal static (MountNorthSouthDirection NorthSouth, MountEastWestDirection EastWest) ToDirections(TelescopeDirection direction) => direction switch
    {
        TelescopeDirection.Up => (MountNorthSouthDirection.North, MountEastWestDirection.None),
        TelescopeDirection.Down => (MountNorthSouthDirection.South, MountEastWestDirection.None),
        TelescopeDirection.Right => (MountNorthSouthDirection.None, MountEastWestDirection.East),
        TelescopeDirection.Left => (MountNorthSouthDirection.None, MountEastWestDirection.West),
        TelescopeDirection.UpRight => (MountNorthSouthDirection.North, MountEastWestDirection.East),
        TelescopeDirection.UpLeft => (MountNorthSouthDirection.North, MountEastWestDirection.West),
        TelescopeDirection.DownRight => (MountNorthSouthDirection.South, MountEastWestDirection.East),
        TelescopeDirection.DownLeft => (MountNorthSouthDirection.South, MountEastWestDirection.West),
        _ => throw new ArgumentOutOfRangeException(nameof(direction))
    };

    public Task<bool> GetTrackingAsync() => RunAsync(s => s.State.ReadTrackingAsync(CancellationToken.None));

    public Task SetTrackingAsync(bool tracking) => RunAsync(s => s.State.SetTrackingAsync(tracking, CancellationToken.None));

    public Task<bool> GetParkedAsync() => RunAsync(s => s.State.ReadParkedAsync(CancellationToken.None));

    public Task ParkAsync() => RunAsync(s => s.State.ParkAsync(CancellationToken.None));

    public Task UnparkAsync() => RunAsync(s => s.State.UnparkAsync(CancellationToken.None));

    public async Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync()
    {
        var optics = await RunAsync(s => s.Info.ReadOpticsAsync(CancellationToken.None)).ConfigureAwait(false);
        return (optics.FocalLengthMm, optics.ApertureMm);
    }

    public async Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync()
    {
        var coordinates = await RunAsync(s => s.Info.ReadCoordinatesAsync(CancellationToken.None)).ConfigureAwait(false);
        return (coordinates.RightAscensionHours, coordinates.DeclinationDegrees);
    }

    // A result is only returned while the selection is still the one the request started with.
    private async Task<T> RunAsync<T>(Func<IMountTarget, Task<T>> request)
    {
        var selected = GetSelection();
        var result = await request(selected).ConfigureAwait(false);
        EnsureCurrent(selected);
        return result;
    }

    private Task RunAsync(Func<IMountTarget, Task> request) => RunAsync<bool>(async s =>
    {
        await request(s).ConfigureAwait(false);
        return true;
    });
}
