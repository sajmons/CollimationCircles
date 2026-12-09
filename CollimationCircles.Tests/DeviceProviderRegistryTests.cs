using CollimationCircles.Devices;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace CollimationCircles.Tests;

public class DeviceProviderRegistryTests
{
    [Fact]
    public async Task OpenConnection_RoutesByProviderIdWithoutProtocolSpecificBranching()
    {
        var alpaca = new FakeProvider("alpaca");
        var indi = new FakeProvider("indi");
        var registry = new DeviceProviderRegistry([alpaca, indi]);
        var connection = new ConnectionIdentity("indi", "observatory-main");

        var opened = await registry.OpenConnectionAsync(connection, CancellationToken.None);

        Assert.Equal(connection, opened.Connection);
        Assert.Equal(connection, indi.OpenedIdentity);
        Assert.Null(alpaca.OpenedIdentity);
        Assert.Equal(new[] { "alpaca", "indi" }, registry.ProviderIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Constructor_RejectsDuplicateProviderIds()
    {
        var first = new FakeProvider("alpaca");
        var second = new FakeProvider("alpaca");

        Assert.Throws<ArgumentException>(() => new DeviceProviderRegistry([first, second]));
    }

    [Fact]
    public async Task OpenConnection_RejectsUnknownProviderAndHonorsCancellation()
    {
        var registry = new DeviceProviderRegistry([new FakeProvider("alpaca")]);

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            registry.OpenConnectionAsync(new ConnectionIdentity("indi", "scope"), CancellationToken.None));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            registry.OpenConnectionAsync(new ConnectionIdentity("alpaca", "scope"), cancellation.Token));
    }

    [Fact]
    public async Task OpenConnection_DisposesConnectionWithMismatchedIdentity()
    {
        var requested = new ConnectionIdentity("alpaca", "requested");
        var different = new ConnectionIdentity("alpaca", "different");
        var returned = new FakeConnection(different);
        var provider = new FakeProvider("alpaca") { ConnectionToReturn = returned };
        var registry = new DeviceProviderRegistry([provider]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.OpenConnectionAsync(requested, CancellationToken.None));

        Assert.True(returned.IsDisposed);
    }

    [Fact]
    public void FeatureRegistry_CreatesFeatureFromMatchingProviderAndConnection()
    {
        var connectionIdentity = new ConnectionIdentity("indi", "scope");
        var deviceIdentity = new DeviceIdentity(connectionIdentity, "mount-1");
        var connection = new FakeConnection(connectionIdentity);
        var adapter = new FakeFeatureAdapter("indi", "mount commands");
        var registry = new DeviceFeatureRegistry<string>([adapter]);

        Assert.True(registry.TryCreate(connection, deviceIdentity, out var feature));
        Assert.Equal("mount commands", feature?.Value);
        Assert.Equal(deviceIdentity, feature?.Identity);
        Assert.Equal(deviceIdentity, adapter.CreatedFor);
    }

    [Fact]
    public void FeatureRegistry_ReportsMissingFeatureAndRejectsCrossConnectionDevice()
    {
        var connectionIdentity = new ConnectionIdentity("alpaca", "scope");
        var connection = new FakeConnection(connectionIdentity);
        var registry = new DeviceFeatureRegistry<string>([]);

        Assert.False(registry.TryCreate(connection,
            new DeviceIdentity(connectionIdentity, "camera-1"), out var feature));
        Assert.Null(feature);
        Assert.Throws<ArgumentException>(() => registry.TryCreate(connection,
            new DeviceIdentity(new ConnectionIdentity("indi", "scope"), "mount-1"), out _));
    }

    [Fact]
    public void FeatureRegistry_RejectsAdapterResultForDifferentDevice()
    {
        var connectionIdentity = new ConnectionIdentity("indi", "scope");
        var connection = new FakeConnection(connectionIdentity);
        var requested = new DeviceIdentity(connectionIdentity, "mount-1");
        var wrongDevice = new DeviceIdentity(connectionIdentity, "mount-2");
        var registry = new DeviceFeatureRegistry<string>([
            new FakeFeatureAdapter("indi", "mount commands") { ResultIdentity = wrongDevice }
        ]);

        Assert.Throws<InvalidOperationException>(() => registry.TryCreate(connection, requested, out _));
    }

    private sealed class FakeFeatureAdapter(string providerId, string value) : IDeviceFeatureAdapter<string>
    {
        public string ProviderId { get; } = providerId;
        public DeviceIdentity? CreatedFor { get; private set; }
        public DeviceIdentity? ResultIdentity { get; init; }

        public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<string>? feature)
        {
            CreatedFor = device;
            feature = new DeviceFeature<string>(ResultIdentity ?? device, value);
            return true;
        }
    }

    private sealed class FakeProvider(string providerId) : IDeviceProvider
    {
        public string ProviderId { get; } = providerId;
        public ConnectionIdentity? OpenedIdentity { get; private set; }
        public FakeConnection? ConnectionToReturn { get; set; }

        public Task<IDeviceProviderConnection> OpenConnectionAsync(ConnectionIdentity connection, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenedIdentity = connection;
            return Task.FromResult<IDeviceProviderConnection>(ConnectionToReturn ?? new FakeConnection(connection));
        }
    }

    private sealed class FakeConnection(ConnectionIdentity connection) : IDeviceProviderConnection
    {
        public ConnectionIdentity Connection { get; } = connection;
        public bool IsDisposed { get; private set; }

        public async IAsyncEnumerable<DeviceChange> ReadChangesAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield break;
        }

        public ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
