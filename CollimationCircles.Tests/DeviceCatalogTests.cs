using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class DeviceCatalogTests
{
    private static readonly ConnectionIdentity Connection = new("source", "connection-a");
    private static readonly DeviceIdentity Mount = new(Connection, "mount");
    private static readonly DeviceIdentity Camera = new(Connection, "camera");

    private static DeviceState State(DeviceIdentity identity, bool error = false) =>
        new(identity, DeviceConnectionState.Connected, DeviceActivityState.Busy, error,
            [KeyValuePair.Create(DeviceCapability.ImageCapture, CapabilitySupport.Supported)]);

    [Fact]
    public void FullSnapshots_ReplaceAllObservationsAtomicallyAndPreserveMetadataOnRemoval()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        var mount = new DeviceState(Mount, "Mount", DeviceKind.Telescope, DeviceConnectionState.Connected,
            DeviceActivityState.Idle, true, []);
        Assert.Equal(CatalogUpdateResult.Applied, catalog.ApplySnapshot(session, 1, [mount, State(Camera)]));
        var before = catalog.Snapshot();
        Assert.Equal(CatalogUpdateResult.Applied, catalog.ApplySnapshot(session, 2, [State(Camera)]));
        var after = catalog.Snapshot();
        Assert.True(before[Mount].IsPresent);
        Assert.False(after[Mount].IsPresent);
        Assert.Equal("Mount", after[Mount].State.Name);
        Assert.Equal(DeviceKind.Telescope, after[Mount].State.Kind);
        Assert.True(after[Mount].State.HasError);
        Assert.Equal(DeviceConnectionState.Unknown, after[Mount].State.Connection);
        Assert.True(after[Camera].IsPresent);
        Assert.Equal(CatalogUpdateResult.Applied, catalog.ApplySnapshot(session, 3, []));
        Assert.All(catalog.Snapshot().Values, device => Assert.False(device.IsPresent));
        Assert.True(after[Camera].IsPresent);
        Assert.Equal(CatalogUpdateResult.OutOfSequence, catalog.ApplySnapshot(session, 5, []));
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.ApplySnapshot(session, 4, [mount]));
    }

    [Fact]
    public void FullSnapshot_InvalidInputCannotPartiallyUpdateCatalog()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        catalog.Upsert(session, 1, State(Mount));
        var foreign = new DeviceIdentity(new ConnectionIdentity("source", "other"), "camera");
        Assert.Throws<ArgumentException>(() => catalog.ApplySnapshot(session, 2, [State(Camera), State(foreign)]));
        Assert.Throws<ArgumentException>(() => catalog.ApplySnapshot(session, 2, [State(Camera), State(Camera)]));
        Assert.Single(catalog.Snapshot());
        Assert.Equal(CatalogUpdateResult.Applied, catalog.ApplySnapshot(session, 2, []));
        var next = catalog.BeginSession();
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.ApplySnapshot(session, 3, [State(Mount)]));
        Assert.Equal(CatalogUpdateResult.Applied, catalog.ApplySnapshot(next, 1, [State(Camera)]));
    }

    [Fact]
    public void Discovery_UpdatesAndRemovalKeepUnconfirmedDeviceRatherThanClaimDisconnect()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(session, 1, State(Mount, error: true)));
        var before = catalog.Snapshot();
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(session, 2, State(Camera)));
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Remove(session, 3, Mount));

        var current = catalog.Snapshot();
        Assert.Single(before);
        Assert.True(before[Mount].IsPresent);
        Assert.Equal(DeviceConnectionState.Connected, before[Mount].State.Connection);
        Assert.False(current[Mount].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, current[Mount].State.Connection);
        Assert.Equal(DeviceActivityState.Unknown, current[Mount].State.Activity);
        Assert.True(current[Mount].State.HasError);
        Assert.Equal(CapabilitySupport.Unknown, current[Mount].State.GetSupport(DeviceCapability.ImageCapture));
        Assert.True(current[Camera].IsPresent);
        Assert.Equal(DeviceConnectionState.Connected, current[Camera].State.Connection);
    }

    [Fact]
    public void Reconnection_RejectsLateUpdatesAndRequiresFreshObservation()
    {
        var catalog = new DeviceCatalog(Connection);
        var first = catalog.BeginSession();
        catalog.Upsert(first, 1, State(Mount));
        var second = catalog.BeginSession();
        Assert.False(catalog.Snapshot()[Mount].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Mount].State.Connection);
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.Upsert(first, 2, State(Mount)));
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.Remove(first, 2, Mount));
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.EndSession(first));
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(second, 1, State(Mount)));
        Assert.True(catalog.Snapshot()[Mount].IsPresent);
        Assert.Equal(DeviceConnectionState.Connected, catalog.Snapshot()[Mount].State.Connection);
    }

    [Fact]
    public void LostConnection_InvalidatesAllDevicesAndRejectsLateMessages()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        catalog.Upsert(session, 1, State(Mount, error: true));
        catalog.Upsert(session, 2, State(Camera));
        Assert.Equal(CatalogUpdateResult.Applied, catalog.EndSession(session));
        Assert.All(catalog.Snapshot().Values, device =>
        {
            Assert.False(device.IsPresent);
            Assert.Equal(DeviceConnectionState.Unknown, device.State.Connection);
            Assert.Equal(DeviceActivityState.Unknown, device.State.Activity);
        });
        Assert.True(catalog.Snapshot()[Mount].State.HasError);
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.Upsert(session, 4, State(Camera)));
    }

    [Fact]
    public void MissingOrReorderedUpdates_InvalidateSessionAndRequireRediscovery()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(session, 1, State(Mount)));
        Assert.Equal(CatalogUpdateResult.OutOfSequence, catalog.Upsert(session, 3, State(Camera)));
        Assert.False(catalog.Snapshot()[Mount].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Mount].State.Connection);
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.Upsert(session, 2, State(Camera)));
        var next = catalog.BeginSession();
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(next, 1, State(Mount)));
        Assert.Equal(CatalogUpdateResult.OutOfSequence, catalog.Remove(next, 1, Mount));
        Assert.False(catalog.Snapshot()[Mount].IsPresent);
        Assert.Equal(CatalogUpdateResult.StaleSession, catalog.EndSession(next));
    }

    [Fact]
    public void DeviceFromAnotherConnection_IsRejectedEvenWhenSourceIdMatches()
    {
        var catalog = new DeviceCatalog(Connection);
        var session = catalog.BeginSession();
        var foreign = new DeviceIdentity(new ConnectionIdentity("source", "connection-b"), "mount");
        Assert.Throws<ArgumentException>(() => catalog.Upsert(session, 1, State(foreign)));
        Assert.Throws<ArgumentException>(() => catalog.Remove(session, 1, foreign));
        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Upsert(session, 0, State(Mount)));
        Assert.Equal(CatalogUpdateResult.Applied, catalog.Upsert(session, 1, State(Mount)));
        Assert.Single(catalog.Snapshot());
    }
}
