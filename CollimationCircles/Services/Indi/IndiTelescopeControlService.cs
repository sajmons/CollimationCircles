using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Mount workflow for INDI mounts, built on the provider features of the open INDI server connection.
internal sealed class IndiTelescopeControlService(
    IIndiServerService servers,
    IDeviceFeatureRegistry<IMountStateFeature> stateFeatures,
    IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures,
    IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures) : ITelescopeControlService
{
    private readonly object sync = new();
    private Selection? selection;
    private Selection? motionSelection;

    private sealed record Selection(TelescopeMount Mount, IMountStateFeature State, IMountInfoFeature Info, IMountMotionCommands Motion);

    public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) =>
        throw new NotSupportedException("INDI mounts are listed from the server's device snapshot.");

    public void SelectMount(TelescopeMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        var connection = servers.GetConnection(mount.ServerAddress, mount.ServerPort)
            ?? throw new InvalidOperationException("The INDI server of the mount is not connected.");
        var identity = new DeviceIdentity(connection.Connection, mount.Name);
        if (!stateFeatures.TryCreate(connection, identity, out var state) || state is null ||
            !infoFeatures.TryCreate(connection, identity, out var info) || info is null ||
            !motionFeatures.TryCreate(connection, identity, out var motion) || motion is null)
            throw new InvalidOperationException("The INDI mount is not available on this server.");
        lock (sync) selection = new Selection(mount, state.Value, info.Value, motion.Value);
    }

    public void ClearSelectedMount()
    {
        lock (sync) selection = null;
    }

    public Task ReleaseServerAsync(string address, int port)
    {
        lock (sync)
        {
            if (selection?.Mount.IsOnIndiServer(address, port) is true) selection = null;
            if (motionSelection?.Mount.IsOnIndiServer(address, port) is true) motionSelection = null;
        }
        return Task.CompletedTask;
    }

    public async Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token)
    {
        var selected = GetSelection();
        token.ThrowIfCancellationRequested();
        var catalog = await selected.Motion.GetMotionRatesAsync(token).ConfigureAwait(false);
        var rate = Alpaca.ProviderTelescopeControlService.SelectRate(catalog, speed);
        var (northSouth, eastWest) = Alpaca.ProviderTelescopeControlService.ToDirections(direction);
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
        Selection target;
        lock (sync) target = motionSelection ?? selection ?? throw new InvalidOperationException("No telescope mount is selected.");
        var outcome = await MountStopCoordinator.StopAsync(target.Motion, CancellationToken.None).ConfigureAwait(false);
        if (outcome != MountStopOutcome.Confirmed) throw new InvalidOperationException("Telescope motion could not be confirmed stopped.");
        lock (sync)
        {
            if (ReferenceEquals(motionSelection, target)) motionSelection = null;
        }
    }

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

    private Selection GetSelection()
    {
        lock (sync) return selection ?? throw new InvalidOperationException("No telescope mount is selected.");
    }

    // A result is only returned while the selection is still the one the request started with.
    private async Task<T> RunAsync<T>(Func<Selection, Task<T>> request)
    {
        var selected = GetSelection();
        var result = await request(selected).ConfigureAwait(false);
        lock (sync)
        {
            if (!ReferenceEquals(selection, selected)) throw new InvalidOperationException("The selected telescope mount changed during the request.");
        }
        return result;
    }

    private Task RunAsync(Func<Selection, Task> request) => RunAsync<bool>(async s =>
    {
        await request(s).ConfigureAwait(false);
        return true;
    });
}

// Sends each operation to the service of the provider that owns the selected mount.
internal sealed class RoutedTelescopeControlService(ITelescopeControlService alpaca, ITelescopeControlService indi) : ITelescopeControlService
{
    private readonly object sync = new();
    private bool indiActive;

    private ITelescopeControlService Active
    {
        get { lock (sync) return indiActive ? indi : alpaca; }
    }

    public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) => alpaca.DiscoverMountsAsync(address, port);

    public void SelectMount(TelescopeMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        (mount.IsIndi ? indi : alpaca).SelectMount(mount);
        lock (sync) indiActive = mount.IsIndi;
    }

    public void ClearSelectedMount()
    {
        indi.ClearSelectedMount();
        alpaca.ClearSelectedMount();
    }

    public async Task ReleaseServerAsync(string address, int port)
    {
        await indi.ReleaseServerAsync(address, port).ConfigureAwait(false);
        await alpaca.ReleaseServerAsync(address, port).ConfigureAwait(false);
    }

    public Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token) => Active.StartMotion(direction, speed, token);
    public Task StopMotion() => Active.StopMotion();
    public Task<bool> GetTrackingAsync() => Active.GetTrackingAsync();
    public Task SetTrackingAsync(bool tracking) => Active.SetTrackingAsync(tracking);
    public Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync() => Active.GetOpticsAsync();
    public Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync() => Active.GetCoordinatesAsync();
    public Task<bool> GetParkedAsync() => Active.GetParkedAsync();
    public Task ParkAsync() => Active.ParkAsync();
    public Task UnparkAsync() => Active.UnparkAsync();
}
