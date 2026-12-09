using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal abstract record DeviceChange(long Sequence)
{
    public sealed record Updated(long Sequence, DeviceState State) : DeviceChange(Sequence);
    public sealed record Removed(long Sequence, DeviceIdentity Identity) : DeviceChange(Sequence);
    public sealed record Snapshot(long Sequence, ImmutableArray<DeviceState> States) : DeviceChange(Sequence);
}

internal interface IDeviceDiscoveryFeed
{
    ConnectionIdentity Connection { get; }
    IAsyncEnumerable<DeviceChange> ReadChangesAsync(CancellationToken cancellationToken);
}

internal sealed record DeviceDiscoverySnapshot(
    DeviceCatalog.Session Session,
    long Sequence,
    ImmutableDictionary<DeviceIdentity, DiscoveredDeviceSnapshot> Devices);

internal static class DeviceDiscovery
{
    public static async IAsyncEnumerable<DeviceDiscoverySnapshot> ObserveAsync(
        DeviceCatalog catalog,
        IDeviceDiscoveryFeed feed,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(feed);
        if (catalog.Connection != feed.Connection)
            throw new ArgumentException("Discovery feed belongs to another connection.", nameof(feed));
        cancellationToken.ThrowIfCancellationRequested();

        var session = catalog.BeginSession();
        try
        {
            await foreach (var change in feed.ReadChangesAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = change switch
                {
                    DeviceChange.Updated updated => catalog.Upsert(session, updated.Sequence, updated.State),
                    DeviceChange.Removed removed => catalog.Remove(session, removed.Sequence, removed.Identity),
                    DeviceChange.Snapshot full => catalog.ApplySnapshot(session, full.Sequence, full.States),
                    _ => throw new InvalidOperationException("Invalid discovery change.")
                };
                if (result != CatalogUpdateResult.Applied)
                    throw new InvalidOperationException($"Discovery update rejected: {result}.");
                ImmutableDictionary<DeviceIdentity, DiscoveredDeviceSnapshot>? snapshot = null;
                if (!catalog.TryUseSnapshot(session, change.Sequence, () => snapshot = catalog.Snapshot()))
                    throw new InvalidOperationException("Discovery session was superseded.");
                cancellationToken.ThrowIfCancellationRequested();
                yield return new DeviceDiscoverySnapshot(session, change.Sequence, snapshot!);
            }
        }
        finally
        {
            catalog.EndSession(session);
        }
    }
}
