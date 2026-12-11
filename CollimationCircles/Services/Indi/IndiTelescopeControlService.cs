using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Mount selection for INDI mounts, built on the provider features of the open INDI server connection; motion and mount state come from the shared workflow.
internal sealed class IndiTelescopeControlService(
    IIndiServerService servers,
    IDeviceFeatureRegistry<IMountStateFeature> stateFeatures,
    IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures,
    IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures) : MountControlServiceBase
{
    private Selection? selection;

    private sealed record Selection(TelescopeMount Mount, IMountStateFeature State, IMountInfoFeature Info, IMountMotionCommands Motion) : IMountTarget;

    protected override IMountTarget? SelectedLocked => selection;

    public override Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) =>
        throw new NotSupportedException("INDI mounts are listed from the server's device snapshot.");

    public override void SelectMount(TelescopeMount mount)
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

    public override void ClearSelectedMount()
    {
        lock (sync) selection = null;
    }

    public override Task ReleaseServerAsync(string address, int port)
    {
        lock (sync)
        {
            if (selection?.Mount.IsOnIndiServer(address, port) is true) selection = null;
            if (MotionSelectionLocked?.Mount.IsOnIndiServer(address, port) is true) ClearMotionSelectionLocked();
        }
        return Task.CompletedTask;
    }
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
