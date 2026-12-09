using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal interface IDeviceProvider
{
    string ProviderId { get; }

    Task<IDeviceProviderConnection> OpenConnectionAsync(
        ConnectionIdentity connection,
        CancellationToken cancellationToken);
}

internal interface IDeviceProviderConnection : IDeviceDiscoveryFeed, IAsyncDisposable
{
}

internal interface IDeviceProviderRegistry
{
    IReadOnlyCollection<string> ProviderIds { get; }

    bool TryGetProvider(string providerId, out IDeviceProvider? provider);

    Task<IDeviceProviderConnection> OpenConnectionAsync(
        ConnectionIdentity connection,
        CancellationToken cancellationToken);
}

internal sealed record DeviceFeature<TFeature> where TFeature : class
{
    public DeviceIdentity Identity { get; }
    public TFeature Value { get; }

    public DeviceFeature(DeviceIdentity identity, TFeature value)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(value);
        Identity = identity;
        Value = value;
    }
}

internal interface IDeviceFeatureAdapter<TFeature> where TFeature : class
{
    string ProviderId { get; }

    bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<TFeature>? feature);
}

internal interface IDeviceFeatureRegistry<TFeature> where TFeature : class
{
    bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<TFeature>? feature);
}

internal sealed class DeviceFeatureRegistry<TFeature> : IDeviceFeatureRegistry<TFeature> where TFeature : class
{
    private readonly Dictionary<string, IDeviceFeatureAdapter<TFeature>> adapters;

    public DeviceFeatureRegistry(IEnumerable<IDeviceFeatureAdapter<TFeature>> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        this.adapters = new Dictionary<string, IDeviceFeatureAdapter<TFeature>>(StringComparer.Ordinal);
        foreach (var adapter in adapters)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            ArgumentException.ThrowIfNullOrWhiteSpace(adapter.ProviderId);
            if (!this.adapters.TryAdd(adapter.ProviderId, adapter))
                throw new ArgumentException($"Duplicate {typeof(TFeature).Name} adapter for provider '{adapter.ProviderId}'.", nameof(adapters));
        }
    }

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<TFeature>? feature)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(device);
        if (connection.Connection != device.Connection)
            throw new ArgumentException("Device belongs to a different provider connection.", nameof(device));
        if (!adapters.TryGetValue(connection.Connection.ProviderId, out var adapter))
        {
            feature = null;
            return false;
        }

        var supported = adapter.TryCreate(connection, device, out feature);
        if (supported != (feature is not null))
            throw new InvalidOperationException("Feature adapter returned an inconsistent support result.");
        if (feature is not null && feature.Identity != device)
            throw new InvalidOperationException("Feature adapter returned a feature for a different device identity.");
        return supported;
    }
}

internal sealed class DeviceProviderRegistry : IDeviceProviderRegistry
{
    private readonly Dictionary<string, IDeviceProvider> providers;

    public DeviceProviderRegistry(IEnumerable<IDeviceProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = new Dictionary<string, IDeviceProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.ProviderId);
            if (!this.providers.TryAdd(provider.ProviderId, provider))
                throw new ArgumentException($"Duplicate device provider ID '{provider.ProviderId}'.", nameof(providers));
        }
    }

    public IReadOnlyCollection<string> ProviderIds => providers.Keys;

    public bool TryGetProvider(string providerId, out IDeviceProvider? provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        return providers.TryGetValue(providerId, out provider);
    }

    public async Task<IDeviceProviderConnection> OpenConnectionAsync(
        ConnectionIdentity connection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        if (!providers.TryGetValue(connection.ProviderId, out var provider))
            throw new KeyNotFoundException($"No device provider is registered for '{connection.ProviderId}'.");

        var opened = await provider.OpenConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (opened is null)
            throw new InvalidOperationException($"Device provider '{provider.ProviderId}' returned no connection.");
        if (opened.Connection == connection) return opened;

        await opened.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException($"Device provider '{provider.ProviderId}' opened a different connection identity.");
    }
}
