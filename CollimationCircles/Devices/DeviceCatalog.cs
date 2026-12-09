using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace CollimationCircles.Devices;

internal enum CatalogUpdateResult
{
    Applied,
    StaleSession,
    OutOfSequence
}

internal sealed record DiscoveredDeviceSnapshot(DeviceState State, bool IsPresent);

internal sealed class DeviceCatalog
{
    internal sealed class Session
    {
        internal Session() { }
    }

    private readonly object sync = new();
    private readonly ConnectionIdentity connection;
    private ImmutableDictionary<DeviceIdentity, DiscoveredDeviceSnapshot> devices =
        ImmutableDictionary<DeviceIdentity, DiscoveredDeviceSnapshot>.Empty;
    private Session? currentSession;
    private long lastSequence;

    public DeviceCatalog(ConnectionIdentity connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        this.connection = connection;
    }

    public ConnectionIdentity Connection => connection;

    public Session BeginSession()
    {
        lock (sync)
        {
            InvalidateObservations();
            lastSequence = 0;
            return currentSession = new Session();
        }
    }

    public ImmutableDictionary<DeviceIdentity, DiscoveredDeviceSnapshot> Snapshot()
    {
        lock (sync) return devices;
    }

    public bool TryUseSnapshot(Session session, long sequence, Action action)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(action);
        lock (sync)
        {
            if (!ReferenceEquals(currentSession, session) || lastSequence != sequence) return false;
            action();
            return true;
        }
    }

    public CatalogUpdateResult Upsert(Session session, long sequence, DeviceState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ValidateIdentity(state.Identity);
        lock (sync)
        {
            var result = CheckUpdate(session, sequence);
            if (result != CatalogUpdateResult.Applied) return result;
            devices = devices.SetItem(state.Identity, new DiscoveredDeviceSnapshot(state, true));
            lastSequence = sequence;
            return result;
        }
    }

    public CatalogUpdateResult Remove(Session session, long sequence, DeviceIdentity identity)
    {
        ValidateIdentity(identity);
        lock (sync)
        {
            var result = CheckUpdate(session, sequence);
            if (result != CatalogUpdateResult.Applied) return result;
            var hasError = devices.TryGetValue(identity, out var existing) && existing.State.HasError;
            devices = devices.SetItem(identity, new DiscoveredDeviceSnapshot(existing is null ? UnknownState(identity, hasError) : UnknownState(existing.State), false));
            lastSequence = sequence;
            return result;
        }
    }

    public CatalogUpdateResult ApplySnapshot(Session session, long sequence, IEnumerable<DeviceState> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        var incoming = ImmutableDictionary.CreateBuilder<DeviceIdentity, DeviceState>();
        foreach (var state in states)
        {
            ArgumentNullException.ThrowIfNull(state);
            ValidateIdentity(state.Identity);
            incoming.Add(state.Identity, state);
        }

        lock (sync)
        {
            var result = CheckUpdate(session, sequence);
            if (result != CatalogUpdateResult.Applied) return result;
            var next = devices.ToBuilder();
            foreach (var (identity, snapshot) in devices)
                if (!incoming.ContainsKey(identity))
                    next[identity] = new DiscoveredDeviceSnapshot(UnknownState(snapshot.State), false);
            foreach (var (identity, state) in incoming)
                next[identity] = new DiscoveredDeviceSnapshot(state, true);
            devices = next.ToImmutable();
            lastSequence = sequence;
            return result;
        }
    }

    public CatalogUpdateResult EndSession(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            if (!ReferenceEquals(currentSession, session)) return CatalogUpdateResult.StaleSession;
            InvalidateObservations();
            currentSession = null;
            return CatalogUpdateResult.Applied;
        }
    }

    private CatalogUpdateResult CheckUpdate(Session session, long sequence)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (sequence <= 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        if (!ReferenceEquals(currentSession, session)) return CatalogUpdateResult.StaleSession;
        if (lastSequence != long.MaxValue && sequence == lastSequence + 1) return CatalogUpdateResult.Applied;
        InvalidateObservations();
        currentSession = null;
        return CatalogUpdateResult.OutOfSequence;
    }

    private void ValidateIdentity(DeviceIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Connection != connection)
            throw new ArgumentException("Device does not belong to this connection.", nameof(identity));
    }

    private void InvalidateObservations()
    {
        foreach (var (identity, snapshot) in devices)
            devices = devices.SetItem(identity, new DiscoveredDeviceSnapshot(UnknownState(snapshot.State), false));
    }

    private static DeviceState UnknownState(DeviceIdentity identity, bool hasError) =>
        new(identity, DeviceConnectionState.Unknown, DeviceActivityState.Unknown, hasError, []);

    private static DeviceState UnknownState(DeviceState state) =>
        new(state.Identity, state.Name, state.Kind, DeviceConnectionState.Unknown, DeviceActivityState.Unknown, state.HasError, []);
}
