using CollimationCircles.Devices;
using System.Collections.Immutable;
using System.Threading.Channels;

namespace CollimationCircles.Tests;

public class DeviceDiscoveryTests
{
    private static readonly ConnectionIdentity Connection = new("provider", "connection");
    private static readonly DeviceIdentity Device = new(Connection, "device");

    private static DeviceState State(DeviceConnectionState connection) =>
        new(Device, connection, DeviceActivityState.Idle, false, []);

    [Fact]
    public async Task Discovery_EmitsEmptyAndFullSnapshotsWithOneSequencePerPoll()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        feed.Send(new DeviceChange.Snapshot(1, ImmutableArray<DeviceState>.Empty));
        feed.Send(new DeviceChange.Snapshot(2, [State(DeviceConnectionState.Connected)]));
        feed.Send(new DeviceChange.Snapshot(3, ImmutableArray<DeviceState>.Empty));
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        Assert.Empty(updates.Current.Devices);
        Assert.Equal(1, updates.Current.Sequence);
        Assert.True(await updates.MoveNextAsync());
        Assert.True(updates.Current.Devices[Device].IsPresent);
        Assert.True(await updates.MoveNextAsync());
        Assert.False(updates.Current.Devices[Device].IsPresent);
        Assert.Equal(3, updates.Current.Sequence);
    }

    [Fact]
    public async Task Discovery_PublishesUpdatesAndRemoval_ThenInvalidatesOnCompletion()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        feed.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        feed.Send(new DeviceChange.Removed(2, Device));
        feed.Complete();
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();

        Assert.True(await updates.MoveNextAsync());
        var first = updates.Current;
        Assert.True(first.Devices[Device].IsPresent);
        Assert.Equal(DeviceConnectionState.Connected, first.Devices[Device].State.Connection);
        Assert.True(await updates.MoveNextAsync());
        var second = updates.Current;
        Assert.False(second.Devices[Device].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, second.Devices[Device].State.Connection);
        Assert.False(catalog.TryUseSnapshot(first.Session, first.Sequence, () => throw new Exception("stale snapshot used")));
        Assert.True(catalog.TryUseSnapshot(second.Session, second.Sequence, () => { }));
        Assert.False(await updates.MoveNextAsync());
        Assert.False(catalog.TryUseSnapshot(second.Session, second.Sequence, () => throw new Exception("ended session used")));
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task Cancellation_EndsSessionAndReleasesFeed()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        using var cancellation = new CancellationTokenSource();
        feed.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        var snapshot = updates.Current;
        var pending = updates.MoveNextAsync().AsTask();
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(catalog.Snapshot()[Device].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Device].State.Connection);
        Assert.False(catalog.TryUseSnapshot(snapshot.Session, snapshot.Sequence, () => { }));
    }

    [Fact]
    public async Task FeedFailure_PropagatesAndInvalidatesPreviouslyObservedState()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        feed.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        feed.Fail(new InvalidOperationException("feed failure"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await updates.MoveNextAsync());
        Assert.Equal("feed failure", error.Message);
        Assert.False(catalog.Snapshot()[Device].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task OutOfSequence_PropagatesAndInvalidatesState()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        feed.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        feed.Send(new DeviceChange.Updated(3, State(DeviceConnectionState.Disconnected)));
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await updates.MoveNextAsync());
        Assert.Contains("OutOfSequence", error.Message);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task SupersededFeed_CannotPublishOrEndNewSession()
    {
        var catalog = new DeviceCatalog(Connection);
        var first = new FakeFeed(Connection);
        var second = new FakeFeed(Connection);
        first.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        second.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Disconnected)));
        await using var oldUpdates = DeviceDiscovery.ObserveAsync(catalog, first).GetAsyncEnumerator();
        await using var newUpdates = DeviceDiscovery.ObserveAsync(catalog, second).GetAsyncEnumerator();
        Assert.True(await oldUpdates.MoveNextAsync());
        var old = oldUpdates.Current;
        Assert.True(await newUpdates.MoveNextAsync());
        var current = newUpdates.Current;
        Assert.False(catalog.TryUseSnapshot(old.Session, old.Sequence, () => throw new Exception("old update published")));
        first.Send(new DeviceChange.Removed(2, Device));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await oldUpdates.MoveNextAsync());
        Assert.Contains("StaleSession", error.Message);
        Assert.True(catalog.TryUseSnapshot(current.Session, current.Sequence, () => { }));
        Assert.Equal(DeviceConnectionState.Disconnected, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task MismatchedConnection_DoesNotReplaceCurrentSession()
    {
        var catalog = new DeviceCatalog(Connection);
        var current = catalog.BeginSession();
        catalog.Upsert(current, 1, State(DeviceConnectionState.Connected));
        var feed = new FakeFeed(new ConnectionIdentity("provider", "other"));
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();
        await Assert.ThrowsAsync<ArgumentException>(async () => await updates.MoveNextAsync());
        Assert.True(catalog.TryUseSnapshot(current, 1, () => { }));
        Assert.Equal(DeviceConnectionState.Connected, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task DisposingEnumerator_InvalidatesActiveState()
    {
        var catalog = new DeviceCatalog(Connection);
        var feed = new FakeFeed(Connection);
        feed.Send(new DeviceChange.Updated(1, State(DeviceConnectionState.Connected)));
        var updates = DeviceDiscovery.ObserveAsync(catalog, feed).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        await updates.DisposeAsync();
        Assert.False(catalog.Snapshot()[Device].IsPresent);
        Assert.Equal(DeviceConnectionState.Unknown, catalog.Snapshot()[Device].State.Connection);
    }

    [Fact]
    public async Task AlreadyCancelledObserver_DoesNotReplaceCurrentSession()
    {
        var catalog = new DeviceCatalog(Connection);
        var current = catalog.BeginSession();
        catalog.Upsert(current, 1, State(DeviceConnectionState.Connected));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await using var updates = DeviceDiscovery.ObserveAsync(catalog, new FakeFeed(Connection), cancellation.Token).GetAsyncEnumerator();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await updates.MoveNextAsync());
        Assert.True(catalog.TryUseSnapshot(current, 1, () => { }));
        Assert.Equal(DeviceConnectionState.Connected, catalog.Snapshot()[Device].State.Connection);
    }

    private sealed class FakeFeed(ConnectionIdentity connection) : IDeviceDiscoveryFeed
    {
        private readonly Channel<DeviceChange> channel = Channel.CreateUnbounded<DeviceChange>();
        public ConnectionIdentity Connection { get; } = connection;
        public IAsyncEnumerable<DeviceChange> ReadChangesAsync(CancellationToken cancellationToken) => channel.Reader.ReadAllAsync(cancellationToken);
        public void Send(DeviceChange change) => Assert.True(channel.Writer.TryWrite(change));
        public void Complete() => channel.Writer.Complete();
        public void Fail(Exception error) => channel.Writer.Complete(error);
    }
}
