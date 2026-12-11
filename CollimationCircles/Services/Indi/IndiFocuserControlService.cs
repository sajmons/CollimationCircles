using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Focuser selection for INDI focusers, built on the provider features of the open INDI server connection; moving and halting come from the shared workflow.
internal sealed class IndiFocuserControlService(
    IIndiServerService servers,
    IDeviceFeatureRegistry<IFocuserMotionCommands> motionFeatures,
    IDeviceFeatureRegistry<IFocuserPositionFeature> positionFeatures) : FocuserControlServiceBase
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private Selection? selection;

    private sealed record Selection(Focuser Focuser, DeviceIdentity Identity, IFocuserMotionCommands Motion, IFocuserPositionFeature Position) : IFocuserTarget;

    protected override IFocuserTarget? SelectedLocked => selection;

    public override Task<List<Focuser>> DiscoverFocusersAsync(string address, int port) => throw new NotSupportedException("INDI focusers are listed from the server's device snapshot.");

    public override async Task<int?> SelectFocuserAsync(Focuser focuser)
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
        lock (sync)
        {
            selection = selected;
            ResetUnconfirmedStopLocked();
        }
        logger.Info($"INDI focuser '{focuser.Name}': absolute={state.IsAbsolute}, position={state.Position}, range={state.Limits.MinimumPosition}..{state.Limits.MaximumPosition}, maxIncrement={state.Limits.MaximumRelativeSteps}");
        return ToInt(state.Position);
    }

    public override void ClearSelectedFocuser()
    {
        lock (sync)
        {
            selection = null;
            ResetUnconfirmedStopLocked();
        }
    }

    public override Task ReleaseServerAsync(string address, int port)
    {
        lock (sync)
        {
            if (selection?.Focuser is { } focuser && focuser.IsOnIndiServer(address, port))
            {
                selection = null;
                ResetUnconfirmedStopLocked();
            }
        }
        return Task.CompletedTask;
    }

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
