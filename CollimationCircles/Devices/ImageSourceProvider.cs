using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal interface IImageSourceSession : IAsyncDisposable
{
    ImageSourceIdentity Identity { get; }
    Task StartAsync(long generation, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

internal interface IImageSourceProvider
{
    string ProviderId { get; }
    Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken);
}

internal interface IImageSourceProviderRegistry
{
    Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken);
}

internal sealed class ImageSourceProviderRegistry : IImageSourceProviderRegistry
{
    private readonly Dictionary<string, IImageSourceProvider> providers = new(StringComparer.Ordinal);

    public ImageSourceProviderRegistry(IEnumerable<IImageSourceProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ArgumentException.ThrowIfNullOrWhiteSpace(provider.ProviderId);
            if (!this.providers.TryAdd(provider.ProviderId, provider))
                throw new ArgumentException($"Duplicate image source provider ID '{provider.ProviderId}'.", nameof(providers));
        }
    }

    public async Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        cancellationToken.ThrowIfCancellationRequested();
        var providerId = identity switch
        {
            ImageSourceIdentity.LocalSource local => local.ProviderId,
            ImageSourceIdentity.DeviceSource device => device.Device.Connection.ProviderId,
            _ => throw new InvalidOperationException("Invalid image source identity.")
        };
        if (!providers.TryGetValue(providerId, out var provider))
            throw new KeyNotFoundException($"No image source provider is registered for '{providerId}'.");
        var session = await provider.OpenAsync(identity, cancellationToken).ConfigureAwait(false);
        if (session is null) throw new InvalidOperationException("Image source provider returned no session.");
        if (cancellationToken.IsCancellationRequested)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        if (session.Identity == identity) return session;
        await session.DisposeAsync().ConfigureAwait(false);
        throw new InvalidOperationException("Image source provider opened a different identity.");
    }
}