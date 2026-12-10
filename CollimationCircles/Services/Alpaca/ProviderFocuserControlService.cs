using CollimationCircles.Devices;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Focuser workflow over several Alpaca servers (one discovery session per server, a single active selection) built on provider features. Moves outside the known device limits are refused, never clamped.
internal sealed class ProviderFocuserControlService : IFocuserControlService, IAsyncDisposable
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan DefaultMovePollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DefaultMoveTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultDiscoveryRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IDeviceProviderRegistry providers;
    private readonly IDeviceFeatureRegistry<IFocuserMotionCommands> motionFeatures;
    private readonly IDeviceFeatureRegistry<IFocuserPositionFeature> positionFeatures;
    private readonly TimeSpan movePollInterval;
    private readonly TimeSpan moveTimeout;
    private readonly TimeSpan discoveryRetryDelay;
    private readonly object sync = new();
    private readonly ConditionalWeakTable<Focuser, DiscoveryOrigin> discoveryOrigins = new();
    private readonly Dictionary<ConnectionIdentity, ServerSession> sessions = new();
    // The latest requested discovery per server; a discovery that is no longer the latest must not publish its session.
    private readonly Dictionary<ConnectionIdentity, long> requestedRevisions = new();
    private long revision;
    private Selection? selection;
    private bool moveInProgress;
    private bool haltInProgress;
    private bool stopUnconfirmed;
    private long haltVersion;

    private sealed record DiscoveryOrigin(long SessionRevision);
    private sealed record ServerSession(DeviceDiscoverySession Discovery, long Revision);

    private sealed class Selection(Focuser focuser, ConnectionIdentity server, long sessionRevision, long endpointRevision, IDeviceProviderConnection connection, DeviceIdentity identity, long featureRevision, IFocuserMotionCommands motion, IFocuserPositionFeature position)
    {
        public Focuser Focuser { get; } = focuser;
        public ConnectionIdentity Server { get; } = server;
        public long SessionRevision { get; } = sessionRevision;
        public long EndpointRevision { get; } = endpointRevision;
        public IDeviceProviderConnection Connection { get; } = connection;
        public DeviceIdentity Identity { get; } = identity;
        public long FeatureRevision { get; set; } = featureRevision;
        public IFocuserMotionCommands Motion { get; set; } = motion;
        public IFocuserPositionFeature Position { get; set; } = position;
        public bool Ready { get; set; }
    }

    public ProviderFocuserControlService(
        IDeviceProviderRegistry providers,
        IDeviceFeatureRegistry<IFocuserMotionCommands> motionFeatures,
        IDeviceFeatureRegistry<IFocuserPositionFeature> positionFeatures)
        : this(providers, motionFeatures, positionFeatures, DefaultMovePollInterval, DefaultMoveTimeout, DefaultDiscoveryRetryDelay) { }

    internal ProviderFocuserControlService(
        IDeviceProviderRegistry providers,
        IDeviceFeatureRegistry<IFocuserMotionCommands> motionFeatures,
        IDeviceFeatureRegistry<IFocuserPositionFeature> positionFeatures,
        TimeSpan movePollInterval,
        TimeSpan moveTimeout,
        TimeSpan discoveryRetryDelay)
    {
        this.providers = providers ?? throw new ArgumentNullException(nameof(providers));
        this.motionFeatures = motionFeatures ?? throw new ArgumentNullException(nameof(motionFeatures));
        this.positionFeatures = positionFeatures ?? throw new ArgumentNullException(nameof(positionFeatures));
        this.movePollInterval = movePollInterval;
        this.moveTimeout = moveTimeout;
        this.discoveryRetryDelay = discoveryRetryDelay;
    }

    // A failed or ambiguous dispatch cannot be cleared by a halt observation alone: the
    // server might still execute the earlier request after responding to the halt.
    internal bool IsStopUnconfirmed { get { lock (sync) return stopUnconfirmed; } }

    public async Task<List<Focuser>> DiscoverFocusersAsync(string address, int port)
    {
        var connectionIdentity = AlpacaDeviceProvider.Identity(address, port);
        long discoveryRevision;
        lock (sync)
        {
            EnsureServerSwitchAllowedLocked(connectionIdentity);
            requestedRevisions[connectionIdentity] = discoveryRevision = ++revision;
        }

        var connection = await providers.OpenConnectionAsync(connectionIdentity, CancellationToken.None).ConfigureAwait(false);
        var started = await DeviceDiscoverySession.StartAsync(connection, discoveryRetryDelay, CancellationToken.None).ConfigureAwait(false);

        List<Focuser> result;
        DeviceDiscoverySession? previous;
        try
        {
            result = ReadFocusers(started, address.Trim(), port);
            lock (sync)
            {
                if (!requestedRevisions.TryGetValue(connectionIdentity, out var latest) || latest != discoveryRevision)
                    throw new InvalidOperationException("Focuser discovery endpoint changed.");
                EnsureServerSwitchAllowedLocked(connectionIdentity);
                sessions.TryGetValue(connectionIdentity, out var old);
                previous = old?.Discovery;
                sessions[connectionIdentity] = new ServerSession(started, discoveryRevision);
                if (selection is not null && selection.Server == connectionIdentity) selection = null;
                foreach (var focuser in result) discoveryOrigins.Add(focuser, new DiscoveryOrigin(discoveryRevision));
            }
        }
        catch
        {
            await DisposeQuietlyAsync(started).ConfigureAwait(false);
            throw;
        }

        if (previous is not null) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
        logger.Info($"Discovered {result.Count} focuser(s) at {address}:{port}");
        return result;
    }

    private static List<Focuser> ReadFocusers(DeviceDiscoverySession discovery, string address, int port)
    {
        if (discovery.Connection is not AlpacaDeviceProvider.ProviderConnection alpaca)
            throw new InvalidOperationException("The focuser service requires an Alpaca connection.");
        var snapshot = discovery.Latest ?? throw new InvalidOperationException("Focuser discovery returned no snapshot.");
        var focusers = new List<Focuser>();
        foreach (var (identity, device) in snapshot.Devices)
        {
            if (!device.IsPresent || device.State.Kind != DeviceKind.Focuser) continue;
            if (!alpaca.TryGetEndpoint(identity, out var endpoint) || endpoint is null)
                throw new InvalidOperationException("Focuser discovery changed while reading the focuser list.");
            focusers.Add(new Focuser
            {
                ServerAddress = address,
                ServerPort = port,
                DeviceNumber = endpoint.Number,
                Name = string.IsNullOrWhiteSpace(device.State.Name)
                    ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultFocuserName").F(endpoint.Number)
                    : device.State.Name,
                UniqueId = endpoint.UniqueId ?? string.Empty
            });
        }
        return focusers.OrderBy(f => f.Name).ToList();
    }

    /// <summary>
    /// Selects an already connected focuser and reads its capabilities. Returns the current position when the focuser reports one.
    /// </summary>
    public async Task<int?> SelectFocuserAsync(Focuser focuser)
    {
        ArgumentNullException.ThrowIfNull(focuser);
        var server = AlpacaDeviceProvider.Identity(focuser.ServerAddress, focuser.ServerPort);
        Selection selected;
        lock (sync)
        {
            EnsureSwitchAllowed();
            if (!sessions.TryGetValue(server, out var current)) throw new InvalidOperationException("No focuser server is connected.");
            if (discoveryOrigins.TryGetValue(focuser, out var origin) && origin.SessionRevision != current.Revision)
                throw new InvalidOperationException("Focuser discovery endpoint changed.");
            var endpoint = focuser.CaptureEndpoint();
            var identity = AlpacaDeviceProvider.DiscoveredIdentity(
                current.Discovery.Connection.Connection, DeviceStatusKind.Focuser, endpoint.Number,
                string.IsNullOrWhiteSpace(focuser.UniqueId) ? null : focuser.UniqueId);
            if (!motionFeatures.TryCreate(current.Discovery.Connection, identity, out var motion) || motion is null ||
                !positionFeatures.TryCreate(current.Discovery.Connection, identity, out var position) || position is null)
                throw new InvalidOperationException("The focuser is not available on this server.");
            long featureRevision = (current.Discovery.Connection as AlpacaDeviceProvider.ProviderConnection)?.DiscoveryRevision ?? 0;
            selection = selected = new Selection(focuser, server, current.Revision, endpoint.Revision, current.Discovery.Connection, identity, featureRevision, motion.Value, position.Value);
        }

        var state = await selected.Position.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        lock (sync)
        {
            EnsureCurrentLocked(selected);
            selected.Ready = true;
        }
        logger.Info($"Focuser '{focuser.Name}': absolute={state.IsAbsolute}, maxStep={state.Limits.MaximumPosition}, maxIncrement={state.Limits.MaximumRelativeSteps}");
        return ToInt(state.Position);
    }

    public void ClearSelectedFocuser()
    {
        List<DeviceDiscoverySession> released;
        lock (sync)
        {
            EnsureSwitchAllowed();
            selection = null;
            revision++;
            requestedRevisions.Clear();
            released = sessions.Values.Select(server => server.Discovery).ToList();
            sessions.Clear();
        }
        foreach (var previous in released) _ = DisposeQuietlyAsync(previous);
    }

    public async Task ReleaseServerAsync(string address, int port)
    {
        var server = AlpacaDeviceProvider.Identity(address, port);
        DeviceDiscoverySession? previous = null;
        lock (sync)
        {
            EnsureServerSwitchAllowedLocked(server);
            requestedRevisions.Remove(server);
            if (selection is not null && selection.Server == server) selection = null;
            if (sessions.Remove(server, out var old)) previous = old.Discovery;
        }
        if (previous is not null) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the focuser by a number of steps (negative values move towards zero) and waits until the movement finishes.
    /// Returns the resulting position when the focuser reports one. Requests beyond the focuser limits are refused.
    /// </summary>
    public async Task<int?> MoveByAsync(int steps)
    {
        Selection selected;
        long version;
        lock (sync)
        {
            if (moveInProgress || haltInProgress || stopUnconfirmed)
                throw new FocuserMotionUnconfirmedException("Previous focuser motion has not been confirmed stopped.");
            selected = GetSelectionLocked();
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
        Selection selected;
        lock (sync)
        {
            selected = selection ?? throw new InvalidOperationException("No focuser is selected.");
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

    public async ValueTask DisposeAsync()
    {
        List<DeviceDiscoverySession> released;
        lock (sync)
        {
            selection = null;
            revision++;
            requestedRevisions.Clear();
            released = sessions.Values.Select(server => server.Discovery).ToList();
            sessions.Clear();
        }
        foreach (var previous in released) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
    }

    private async Task WaitForMoveEndAsync(Selection selected, long version)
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
            if (timer.Elapsed > moveTimeout) throw new TimeoutException("Focuser movement did not finish in time.");
            await Task.Delay(movePollInterval).ConfigureAwait(false);
        }
    }

    private static int? ToInt(long? position) => position.HasValue ? checked((int)position.Value) : null;

    private static async Task DisposeQuietlyAsync(DeviceDiscoverySession discovery)
    {
        try { await discovery.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { logger.Debug(ex, "Could not dispose the focuser discovery session."); }
    }

    private void EnsureSwitchAllowed()
    {
        if (moveInProgress || haltInProgress || stopUnconfirmed)
            throw new FocuserMotionUnconfirmedException("Focuser motion has not been confirmed stopped.");
    }

    // Only the server that owns the selected focuser can interrupt its motion by being replaced or released.
    private void EnsureServerSwitchAllowedLocked(ConnectionIdentity server)
    {
        if (selection is not null && selection.Server == server) EnsureSwitchAllowed();
    }

    private Selection GetSelectionLocked()
    {
        var current = selection ?? throw new InvalidOperationException("No focuser is selected.");
        EnsureCurrentLocked(current);
        if (!current.Ready) throw new InvalidOperationException("Focuser selection is not complete.");
        return current;
    }

    private bool IsCurrentLocked(Selection candidate) =>
        ReferenceEquals(candidate, selection) && sessions.TryGetValue(candidate.Server, out var current) &&
        candidate.SessionRevision == current.Revision && candidate.Focuser.IsCurrentEndpoint(candidate.EndpointRevision);

    private void EnsureCurrentLocked(Selection candidate)
    {
        if (!IsCurrentLocked(candidate)) throw new InvalidOperationException("Focuser selection or endpoint changed.");
        RefreshFeaturesLocked(candidate);
    }

    private void EnsureHaltTargetCurrentLocked(Selection candidate)
    {
        if (!IsCurrentLocked(candidate))
            throw new FocuserMotionUnconfirmedException("Focuser selection or endpoint changed; halt cannot be confirmed.");
        RefreshFeaturesLocked(candidate);
    }

    // Provider features reject requests made after the device list changed; the same device keeps working once its features are created again.
    private void RefreshFeaturesLocked(Selection candidate)
    {
        if (candidate.Connection is not AlpacaDeviceProvider.ProviderConnection alpaca) return;
        try
        {
            long current = alpaca.DiscoveryRevision;
            if (current == candidate.FeatureRevision) return;
            if (!motionFeatures.TryCreate(alpaca, candidate.Identity, out var motion) || motion is null ||
                !positionFeatures.TryCreate(alpaca, candidate.Identity, out var position) || position is null) return;
            candidate.Motion = motion.Value;
            candidate.Position = position.Value;
            candidate.FeatureRevision = current;
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void CheckMoveCurrent(Selection candidate, long version)
    {
        lock (sync) CheckMoveCurrentLocked(candidate, version);
    }

    private void CheckMoveCurrentLocked(Selection candidate, long version)
    {
        EnsureCurrentLocked(candidate);
        if (version != haltVersion) throw new InvalidOperationException("Focuser move was interrupted by halt.");
    }
}
