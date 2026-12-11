using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal interface IAlpacaServerService
{
    Task<List<Camera>> ConnectAsync(string address, int port);

    // Cancels a discovery that is still running for the server.
    Task DisconnectAsync(string address, int port);
}

internal sealed class AlpacaServerService(IAlpacaCameraDiscovery discovery) : IAlpacaServerService
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private readonly IAlpacaCameraDiscovery discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
    private readonly object sync = new();
    private readonly Dictionary<Devices.ConnectionIdentity, CancellationTokenSource> discoveries = [];

    public async Task<List<Camera>> ConnectAsync(string address, int port)
    {
        var key = AlpacaDeviceProvider.Identity(address, port);
        await DisconnectAsync(address, port);
        var source = new CancellationTokenSource();
        lock (sync) discoveries[key] = source;

        logger.Info($"Connecting to Alpaca server at {address}:{port}");
        try
        {
            var cameras = await discovery.DiscoverAsync(address, port, source.Token);
            logger.Info($"Connected to Alpaca server at {address}:{port}, found {cameras.Count} camera(s)");
            return cameras;
        }
        catch (Exception ex)
        {
            logger.Warn(ex, $"Alpaca connection failed for {address}:{port}");
            throw;
        }
    }

    public Task DisconnectAsync(string address, int port)
    {
        CancellationTokenSource? source;
        lock (sync) discoveries.Remove(AlpacaDeviceProvider.Identity(address, port), out source);
        if (source is not null)
        {
            try { source.Cancel(); } catch (ObjectDisposedException) { }
            source.Dispose();
        }
        return Task.CompletedTask;
    }
}
