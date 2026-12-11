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
internal sealed class ProviderTelescopeControlService : MountControlServiceBase, IAsyncDisposable
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan DefaultDiscoveryRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IDeviceProviderRegistry providers;
    private readonly IDeviceFeatureRegistry<IMountStateFeature> stateFeatures;
    private readonly IDeviceFeatureRegistry<IMountInfoFeature> infoFeatures;
    private readonly IDeviceFeatureRegistry<IMountMotionCommands> motionFeatures;
    private readonly TimeSpan discoveryRetryDelay;
    private readonly ConditionalWeakTable<TelescopeMount, DiscoveryOrigin> discoveryOrigins = new();
    private readonly Dictionary<ConnectionIdentity, ServerSession> sessions = new();
    // The latest requested discovery per server; a discovery that is no longer the latest must not publish its session.
    private readonly Dictionary<ConnectionIdentity, long> requestedRevisions = new();
    private long revision;
    private Selection? selection;
    private DeviceDiscoverySession? retainedSession;
    // Taken from retainedSession when the pending motion is confirmed stopped, and disposed after the lock is released.
    private DeviceDiscoverySession? sessionToRelease;
    private sealed record DiscoveryOrigin(long SessionRevision);
    private sealed record ServerSession(DeviceDiscoverySession Discovery, long Revision);

    private sealed class Selection(TelescopeMount mount, ConnectionIdentity server, long sessionRevision, long endpointRevision, IDeviceProviderConnection connection, DeviceIdentity identity, long featureRevision, IMountStateFeature state, IMountInfoFeature info, IMountMotionCommands motion) : IMountTarget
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

    public override async Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port)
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

    public override void SelectMount(TelescopeMount mount)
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
    protected override void RefreshFeaturesLocked(IMountTarget target)
    {
        var candidate = (Selection)target;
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

    public override void ClearSelectedMount()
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

    public override async Task ReleaseServerAsync(string address, int port)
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

    // The session of a selection whose motion has not been confirmed stopped outlives a disconnect so the stop can still be sent.
    protected override void OnMotionStopConfirmedLocked()
    {
        sessionToRelease = retainedSession;
        retainedSession = null;
    }

    protected override async Task AfterMotionStopConfirmedAsync()
    {
        DeviceDiscoverySession? release;
        lock (sync)
        {
            release = sessionToRelease;
            sessionToRelease = null;
        }
        if (release is not null) await DisposeQuietlyAsync(release).ConfigureAwait(false);
    }

    protected override IMountTarget? SelectedLocked => selection;

    // Requests use the selection only while it and its endpoint are still the ones the discovery published.
    protected override IMountTarget GetSelection()
    {
        lock (sync)
        {
            var current = selection ?? throw new InvalidOperationException("No telescope mount is selected.");
            if (!IsCurrentLocked(current)) throw new InvalidOperationException("Telescope selection or endpoint changed.");
            RefreshFeaturesLocked(current);
            return current;
        }
    }

    protected override void EnsureCurrent(IMountTarget target)
    {
        lock (sync)
        {
            if (!IsCurrentLocked((Selection)target)) throw new InvalidOperationException("Telescope selection or endpoint changed.");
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
            ClearMotionSelectionLocked();
            revision++;
            requestedRevisions.Clear();
            released.AddRange(sessions.Values.Select(server => server.Discovery));
            sessions.Clear();
            if (sessionToRelease is not null) released.Add(sessionToRelease);
            sessionToRelease = null;
            if (retainedSession is not null) released.Add(retainedSession);
            retainedSession = null;
        }
        foreach (var previous in released) await DisposeQuietlyAsync(previous).ConfigureAwait(false);
    }

    // Returns the session to dispose; one that still carries an unconfirmed motion is kept until the stop is confirmed.
    private DeviceDiscoverySession? RetireSessionLocked(DeviceDiscoverySession? old, long oldRevision)
    {
        if (old is null) return null;
        if (MotionSelectionLocked is Selection moving && moving.SessionRevision == oldRevision)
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
