using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

// Keeps a provider connection resolvable by running its discovery feed in the background for the session lifetime.
internal sealed class DeviceDiscoverySession : IAsyncDisposable
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource firstSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan retryDelay;
    private readonly Task pump;
    private DeviceDiscoverySnapshot? latest;
    private int disposed;

    private DeviceDiscoverySession(IDeviceProviderConnection connection, TimeSpan retryDelay)
    {
        Connection = connection;
        this.retryDelay = retryDelay;
        pump = Task.Run(RunAsync);
    }

    public IDeviceProviderConnection Connection { get; }

    public DeviceDiscoverySnapshot? Latest => Volatile.Read(ref latest);

    // Takes ownership of the connection and returns after the first snapshot; the connection is disposed when starting fails.
    public static async Task<DeviceDiscoverySession> StartAsync(IDeviceProviderConnection connection, TimeSpan retryDelay, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (retryDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryDelay));
        var session = new DeviceDiscoverySession(connection, retryDelay);
        try
        {
            await session.firstSnapshot.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task RunAsync()
    {
        var token = lifetime.Token;
        var catalog = new DeviceCatalog(Connection.Connection);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await foreach (var snapshot in DeviceDiscovery.ObserveAsync(catalog, Connection, token).ConfigureAwait(false))
                {
                    Volatile.Write(ref latest, snapshot);
                    firstSnapshot.TrySetResult();
                }
                if (!firstSnapshot.Task.IsCompleted)
                    firstSnapshot.TrySetException(new InvalidOperationException("Device discovery ended without a snapshot."));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Nothing is retried before the first snapshot so that the caller sees the failure.
                if (firstSnapshot.TrySetException(ex)) return;
                logger.Warn(ex, "Device discovery failed; retrying.");
            }

            if (firstSnapshot.Task.IsFaulted) return;
            try { await Task.Delay(retryDelay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        firstSnapshot.TrySetCanceled(token);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lifetime.Cancel();
        try { await pump.ConfigureAwait(false); }
        catch (Exception ex) { logger.Debug(ex, "Device discovery pump ended with an error."); }
        await Connection.DisposeAsync().ConfigureAwait(false);
        lifetime.Dispose();
    }
}
