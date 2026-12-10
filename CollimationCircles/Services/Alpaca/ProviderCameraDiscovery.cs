using CollimationCircles.Devices;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class ProviderCameraDiscovery(IDeviceProviderRegistry providers) : IAlpacaCameraDiscovery
{
    private const int MaxDirectProbeDeviceNumber = 7;
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    private readonly IDeviceProviderRegistry providers = providers ?? throw new ArgumentNullException(nameof(providers));

    public async Task<List<Camera>> DiscoverAsync(string address, int port, CancellationToken cancellationToken)
    {
        try
        {
            var cameras = await ReadConfiguredAsync(address, port, cancellationToken).ConfigureAwait(false);
            logger.Info($"Alpaca configureddevices discovery found {cameras.Count} camera(s) at {address}:{port}");
            return cameras;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ex is HttpRequestException { StatusCode: null } or OperationCanceledException)
                throw new InvalidOperationException($"Alpaca discovery failed for {address}:{port}.", ex);

            logger.Warn($"Alpaca HTTP configureddevices discovery failed for {address}:{port}. Trying direct camera endpoint probing.");
            var probed = await AlpacaCameraProbe.ProbeAsync(address, port, MaxDirectProbeDeviceNumber, cancellationToken).ConfigureAwait(false);
            if (probed.Count == 0)
                throw new InvalidOperationException($"Alpaca discovery failed for {address}:{port}.", ex);
            return probed;
        }
    }

    public async Task<List<Camera>> ReadConfiguredAsync(string address, int port, CancellationToken cancellationToken)
    {
        var connectionIdentity = AlpacaDeviceProvider.Identity(address, port);
        var connection = await providers.OpenConnectionAsync(connectionIdentity, cancellationToken).ConfigureAwait(false);
        // One snapshot is enough here; the session takes ownership of the connection and releases it on disposal.
        await using var session = await DeviceDiscoverySession.StartAsync(connection, RetryDelay, cancellationToken).ConfigureAwait(false);
        return ReadCameras(session, address, port);
    }

    private static List<Camera> ReadCameras(DeviceDiscoverySession discovery, string address, int port)
    {
        if (discovery.Connection is not AlpacaDeviceProvider.ProviderConnection alpaca)
            throw new InvalidOperationException("Camera discovery requires an Alpaca connection.");
        var snapshot = discovery.Latest ?? throw new InvalidOperationException("Camera discovery returned no snapshot.");
        var cameras = new List<Camera>();
        foreach (var (identity, device) in snapshot.Devices)
        {
            if (!device.IsPresent || device.State.Kind != DeviceKind.Camera) continue;
            if (!alpaca.TryGetEndpoint(identity, out var endpoint) || endpoint is null)
                throw new InvalidOperationException("Camera discovery changed while reading the camera list.");
            cameras.Add(new Camera
            {
                Name = string.IsNullOrWhiteSpace(device.State.Name)
                    ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultCameraName").F(endpoint.Number)
                    : device.State.Name,
                APIType = APIType.Alpaca,
                ServerAddress = address,
                ServerPort = port,
                DeviceNumber = endpoint.Number,
                AlpacaUniqueId = endpoint.UniqueId ?? string.Empty
            });
        }

        cameras = cameras.OrderBy(camera => camera.DeviceNumber).ToList();
        for (int i = 0; i < cameras.Count; i++) cameras[i].Index = i;
        return cameras.OrderBy(camera => camera.Name ?? string.Empty).ToList();
    }
}
