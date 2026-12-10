using CollimationCircles.Devices;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Telescope workflow over several Alpaca servers: one discovery session per server, a single active selection. Discovery, tracking, parking, optics, coordinates and manual motion all use provider features.
internal sealed class ProviderTelescopeControlService : ITelescopeControlService, IAsyncDisposable
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan DefaultDiscoveryRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IDeviceProviderRegistry providers;
    private readonly IDeviceFeatureRegistry<IMountStateFeature> stateFeatures;
    private readonly IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures;
    private readonly IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures;
    private readonly TimeSpan discoveryRetryDelay;
    private readonly object sync = new();
    private readonly ConditionalWeakTable<TelescopeMount, DiscoveryOrigin> discoveryOrigins = new();
    private readonly Dictionary<ConnectionIdentity, ServerSession> sessions = new();
    // The latest requested discovery per server; a discovery that is no longer the latest must not publish its session.
    private readonly Dictionary<ConnectionIdentity, long> requestedRevisions = new();
    private long revision;
    private Selection? selection;
    // The selection whose manual motion has not been confirmed stopped; its connection outlives a disconnect so the stop can still be sent.
    private Selection? motionSelection;
    private DeviceDiscoverySession? retainedSession;
    private sealed record DiscoveryOrigin(long SessionRevision);
    private sealed record ServerSession(DeviceDiscoverySession Discovery, long Revision);

    private sealed class Selection(TelescopeMount mount, ConnectionIdentity server, long sessionRevision, long endpointRevision, IDeviceProviderConnection connection, DeviceIdentity identity, long featureRevision, IMountStateFeature state, IMountInfoFeature info, IMountMotionCommands motion)
    {
        public TelescopeMount Mount { get; } = mount;
        public ConnectionIdentity Server { get; } = server;
        public long SessionRevision { get; } = sessionRevision;
        public long EndpointRevision { get; } = endpointRevision;
        public IDeviceProviderConnection Connection { get; } = connection;
        public DeviceIdentity Identity { get; } = identity;
        public long FeatureRevision { get; set; } = featureRevision;
        public IMountStateFeature State { get; set; } = state;
        public IMountInfoFeature Info { get; set; } = info;
        public IMountMotionCommands Motion { get; set; } = motion;
    }

    public ProviderTelescopeControlService(
        IDeviceProviderRegistry providers,
        IDeviceFeatureRegistry<IMountStateFeature> stateFeatures,
        IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures,
        IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures)
        : this(providers, stateFeatures, infoFeatures, motionFeatures, DefaultDiscoveryRetryDelay) { }

    internal ProviderTelescopeControlService(
        IDeviceProviderRegistry providers,
        IDeviceFeatureRegistry<IMountStateFeature> stateFeatures,
        IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures,
        IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures,
        TimeSpan discoveryRetryDelay)
    {
        this.providers = providers ?? throw new ArgumentNullException(nameof(providers));
        this.stateFeatures = stateFeatures ?? throw new ArgumentNullException(nameof(stateFeatures));
        this.infoFeatures = infoFeatures ?? throw new ArgumentNullException(nameof(infoFeatures));
        this.motionFeatures = motionFeatures ?? throw new ArgumentNullException(nameof(motionFeatures));
        this.discoveryRetryDelay = discoveryRetryDelay;
    }

    public async Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port)
    {
        var connectionIdentity = AlpacaDeviceProvider.Identity(address, port);
        long discoveryRevision;
        lock (sync) requestedRevisions[connectionIdentity] = discoveryRevision = ++revision;

        var connection = await providers.OpenConnectionAsync(connectionIdentity, CancellationToken.None).ConfigureAwait(false);
        var started = await DeviceDiscoverySession.StartAsync(connection, discoveryRetryDelay, CancellationToken.None).ConfigureAwait(false);

        List<TelescopeMount> result;
        DeviceDiscoverySession? previous;
        try
        {
            result = ReadMounts(started, address.Trim(), port);
            lock (sync)
            {
                if (!requestedRevisions.TryGetValue(connectionIdentity, out var latest) || latest != discoveryRevision)
                    throw new InvalidOperationException("Telescope discovery endpoint changed.");
                sessions.TryGetValue(connectionIdentity, out var old);
                previous = RetireSessionLocked(old?.Discovery, old?.Revision ?? 0);
                sessions[connectionIdentity] = new ServerSession(started, discoveryRevision);
                if (selection is not null && selection.Server == connectionIdentity) selection = null;
                foreach (var mount in result) discoveryOrigins.Add(mount, new DiscoveryOrigin(discoveryRevision));
            }
        }
        catch
        {
            await DisposeQuietlyAsync(started).ConfigureAwait(false);
            throw;
        }

        if (previous is not null) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
        logger.Info($"Discovered {result.Count} telescope mount(s) at {address}:{port}");
        return result;
    }

    private static List<TelescopeMount> ReadMounts(DeviceDiscoverySession discovery, string address, int port)
    {
        if (discovery.Connection is not AlpacaDeviceProvider.ProviderConnection alpaca)
            throw new InvalidOperationException("The telescope service requires an Alpaca connection.");
        var snapshot = discovery.Latest ?? throw new InvalidOperationException("Telescope discovery returned no snapshot.");
        var mounts = new List<TelescopeMount>();
        foreach (var (identity, device) in snapshot.Devices)
        {
            if (!device.IsPresent || device.State.Kind != DeviceKind.Telescope) continue;
            if (!alpaca.TryGetEndpoint(identity, out var endpoint) || endpoint is null)
                throw new InvalidOperationException("Telescope discovery changed while reading the mount list.");
            mounts.Add(new TelescopeMount
            {
                ServerAddress = address,
                ServerPort = port,
                DeviceNumber = endpoint.Number,
                Name = string.IsNullOrWhiteSpace(device.State.Name)
                    ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultMountName").F(endpoint.Number)
                    : device.State.Name,
                UniqueId = endpoint.UniqueId ?? string.Empty
            });
        }
        return mounts.OrderBy(m => m.Name).ToList();
    }

    public void SelectMount(TelescopeMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        var server = AlpacaDeviceProvider.Identity(mount.ServerAddress, mount.ServerPort);
        lock (sync)
        {
            if (!sessions.TryGetValue(server, out var current)) throw new InvalidOperationException("No telescope server is connected.");
            if (discoveryOrigins.TryGetValue(mount, out var origin) && origin.SessionRevision != current.Revision)
                throw new InvalidOperationException("Telescope discovery endpoint changed.");
            var endpoint = mount.CaptureEndpoint();
            var identity = AlpacaDeviceProvider.DiscoveredIdentity(
                current.Discovery.Connection.Connection, DeviceStatusKind.Telescope, endpoint.Number,
                string.IsNullOrWhiteSpace(mount.UniqueId) ? null : mount.UniqueId);
            if (!stateFeatures.TryCreate(current.Discovery.Connection, identity, out var state) || state is null ||
                !infoFeatures.TryCreate(current.Discovery.Connection, identity, out var info) || info is null ||
                !motionFeatures.TryCreate(current.Discovery.Connection, identity, out var motion) || motion is null)
                throw new InvalidOperationException("The telescope is not available on this server.");
            long featureRevision = (current.Discovery.Connection as AlpacaDeviceProvider.ProviderConnection)?.DiscoveryRevision ?? 0;
            selection = new Selection(mount, server, current.Revision, endpoint.Revision, current.Discovery.Connection, identity, featureRevision, state.Value, info.Value, motion.Value);
        }
    }

    // Provider features reject requests made after the device list changed; the same device keeps working once its features are created again.
    private void RefreshFeaturesLocked(Selection candidate)
    {
        if (candidate.Connection is not AlpacaDeviceProvider.ProviderConnection alpaca) return;
        try
        {
            long current = alpaca.DiscoveryRevision;
            if (current == candidate.FeatureRevision) return;
            if (!stateFeatures.TryCreate(alpaca, candidate.Identity, out var state) || state is null ||
                !infoFeatures.TryCreate(alpaca, candidate.Identity, out var info) || info is null ||
                !motionFeatures.TryCreate(alpaca, candidate.Identity, out var motion) || motion is null) return;
            candidate.State = state.Value;
            candidate.Info = info.Value;
            candidate.Motion = motion.Value;
            candidate.FeatureRevision = current;
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void ClearSelectedMount()
    {
        List<DeviceDiscoverySession> released = [];
        lock (sync)
        {
            selection = null;
            revision++;
            requestedRevisions.Clear();
            foreach (var server in sessions.Values)
                if (RetireSessionLocked(server.Discovery, server.Revision) is { } retired) released.Add(retired);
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
            requestedRevisions.Remove(server);
            if (selection is not null && selection.Server == server) selection = null;
            if (sessions.Remove(server, out var old)) previous = RetireSessionLocked(old.Discovery, old.Revision);
        }
        if (previous is not null) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
    }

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
        Selection target;
        lock (sync)
        {
            target = motionSelection ?? selection ?? throw new InvalidOperationException("No telescope mount is selected.");
            RefreshFeaturesLocked(target);
        }
        var outcome = await MountStopCoordinator.StopAsync(target.Motion, CancellationToken.None).ConfigureAwait(false);
        if (outcome != MountStopOutcome.Confirmed) throw new InvalidOperationException("Telescope motion could not be confirmed stopped.");

        DeviceDiscoverySession? release = null;
        lock (sync)
        {
            if (ReferenceEquals(motionSelection, target))
            {
                motionSelection = null;
                release = retainedSession;
                retainedSession = null;
            }
        }
        if (release is not null) await DisposeQuietlyAsync(release).ConfigureAwait(false);
    }

    // The nearest advertised rate on a logarithmic scale, because the speed list is a geometric series of sidereal multiples.
    internal static MountMotionRate SelectRate(MountMotionRateCatalog catalog, double speed)
    {
        double target = Math.Log(Math.Max(TelescopeSpeedScale.ToMultiplier(speed), 1e-9));
        var best = TelescopeSpeedScale.Multipliers
            .Select(m => (Rate: catalog.Rates.FirstOrDefault(r => r.Id == AlpacaMountMotionFeatureAdapter.RateId(m)), Distance: Math.Abs(Math.Log(m) - target)))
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

    public Task SetTrackingAsync(bool tracking)
    {
        logger.Info("Alpaca PUT tracking={0}", tracking);
        return RunAsync(s => s.State.SetTrackingAsync(tracking, CancellationToken.None));
    }

    public Task<bool> GetParkedAsync() => RunAsync(s => s.State.ReadParkedAsync(CancellationToken.None));

    public Task ParkAsync() => RunAsync(s => s.State.ParkAsync(CancellationToken.None));

    public Task UnparkAsync() => RunAsync(s => s.State.UnparkAsync(CancellationToken.None));

    public async Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync()
    {
        var optics = await RunAsync(s => s.Info.ReadOpticsAsync(CancellationToken.None)).ConfigureAwait(false);
        logger.Info("Telescope optics: focal length={0} mm, aperture={1} mm", optics.FocalLengthMm, optics.ApertureMm);
        return (optics.FocalLengthMm, optics.ApertureMm);
    }

    public async Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync()
    {
        var coordinates = await RunAsync(s => s.Info.ReadCoordinatesAsync(CancellationToken.None)).ConfigureAwait(false);
        return (coordinates.RightAscensionHours, coordinates.DeclinationDegrees);
    }

    // A result is only returned while the selection and its endpoint are still the ones the request started with.
    private async Task<T> RunAsync<T>(Func<Selection, Task<T>> request)
    {
        var selected = GetSelection();
        var result = await request(selected).ConfigureAwait(false);
        EnsureCurrent(selected);
        return result;
    }

    private async Task RunAsync(Func<Selection, Task> request)
    {
        var selected = GetSelection();
        await request(selected).ConfigureAwait(false);
        EnsureCurrent(selected);
    }

    private Selection GetSelection()
    {
        lock (sync)
        {
            var current = selection ?? throw new InvalidOperationException("No telescope mount is selected.");
            if (!IsCurrentLocked(current)) throw new InvalidOperationException("Telescope selection or endpoint changed.");
            RefreshFeaturesLocked(current);
            return current;
        }
    }

    private void EnsureCurrent(Selection candidate)
    {
        lock (sync)
        {
            if (!IsCurrentLocked(candidate)) throw new InvalidOperationException("Telescope selection or endpoint changed.");
        }
    }

    private bool IsCurrentLocked(Selection candidate) =>
        ReferenceEquals(candidate, selection) && sessions.TryGetValue(candidate.Server, out var current) &&
        candidate.SessionRevision == current.Revision && candidate.Mount.IsCurrentEndpoint(candidate.EndpointRevision);

    public async ValueTask DisposeAsync()
    {
        List<DeviceDiscoverySession> released = [];
        lock (sync)
        {
            selection = null;
            motionSelection = null;
            revision++;
            requestedRevisions.Clear();
            released.AddRange(sessions.Values.Select(server => server.Discovery));
            sessions.Clear();
            if (retainedSession is not null) released.Add(retainedSession);
            retainedSession = null;
        }
        foreach (var previous in released) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
    }

    // Returns the session to dispose; one that still carries an unconfirmed motion is kept until the stop is confirmed.
    private DeviceDiscoverySession? RetireSessionLocked(DeviceDiscoverySession? old, long oldRevision)
    {
        if (old is null) return null;
        if (motionSelection is { } moving && moving.SessionRevision == oldRevision)
        {
            var stale = retainedSession;
            retainedSession = old;
            return stale;
        }
        return old;
    }

    private static async Task DisposeQuietlyAsync(DeviceDiscoverySession discovery)
    {
        try { await discovery.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) { logger.Debug(ex, "Could not dispose the telescope discovery session."); }
    }
}
