using CollimationCircles.Devices;
using CollimationCircles.Services;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

internal sealed record IndiDeviceInfo(string Name, DeviceKind Kind, bool? Connected, bool Busy, bool HasError);

internal interface IIndiServerService
{
    // Opens the connection and returns the devices the server reported; onDevices receives every later change and onLost runs if the connection drops.
    Task<IReadOnlyList<IndiDeviceInfo>> ConnectAsync(string host, int port, Action<IReadOnlyList<IndiDeviceInfo>> onDevices, Action onLost, CancellationToken cancellationToken);

    Task DisconnectAsync(string host, int port);

    // The open connection of a server, or null when it is not connected; used to create device features.
    IDeviceProviderConnection? GetConnection(string host, int port);
    // Returns once the server reports the requested state; throws DeviceStatusException when it does not.
    Task SetDeviceConnectionAsync(string host, int port, string deviceName, bool connect, CancellationToken cancellationToken);
}

internal sealed class IndiServerService(IDeviceProviderRegistry providers) : IIndiServerService
{
    private static readonly Logger logger = LogManager.GetCurrentClassLogger();
    private readonly IDeviceProviderRegistry providers = providers ?? throw new ArgumentNullException(nameof(providers));
    private readonly Dictionary<ConnectionIdentity, Session> sessions = [];
    private readonly object sync = new();

    internal TimeSpan ConfirmationTimeout { get; set; } = TimeSpan.FromSeconds(20);

    internal TimeSpan ConfirmationDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    public async Task<IReadOnlyList<IndiDeviceInfo>> ConnectAsync(string host, int port, Action<IReadOnlyList<IndiDeviceInfo>> onDevices, Action onLost, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onDevices);
        ArgumentNullException.ThrowIfNull(onLost);
        var identity = IndiDeviceProvider.Identity(host, port);
        await DisconnectAsync(identity).ConfigureAwait(false);

        var connection = await providers.OpenConnectionAsync(identity, cancellationToken).ConfigureAwait(false);
        var lifetime = new CancellationTokenSource();
        var enumerator = connection.ReadChangesAsync(lifetime.Token).GetAsyncEnumerator(lifetime.Token);
        try
        {
            if (!await enumerator.MoveNextAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("INDI server ended discovery.");

            var devices = enumerator.Current is DeviceChange.Snapshot snapshot ? Describe(snapshot) : [];
            var session = new Session(connection, lifetime);
            session.Monitor = Task.Run(() => MonitorAsync(identity, session, enumerator, onDevices, onLost));
            lock (sync) sessions[identity] = session;
            return devices;
        }
        catch
        {
            lifetime.Cancel();
            try { await enumerator.DisposeAsync().ConfigureAwait(false); } catch { }
            await connection.DisposeAsync().ConfigureAwait(false);
            lifetime.Dispose();
            throw;
        }
    }

    public IDeviceProviderConnection? GetConnection(string host, int port)
    {
        lock (sync) return sessions.TryGetValue(IndiDeviceProvider.Identity(host, port), out var session) ? session.Connection : null;
    }

    public Task DisconnectAsync(string host, int port) => DisconnectAsync(IndiDeviceProvider.Identity(host, port));

    private async Task DisconnectAsync(ConnectionIdentity identity)
    {
        Session? session;
        lock (sync)
        {
            if (!sessions.Remove(identity, out session)) return;
        }

        session.Lifetime.Cancel();
        if (session.Monitor is not null) await session.Monitor.ConfigureAwait(false);
        await session.Connection.DisposeAsync().ConfigureAwait(false);
        session.Lifetime.Dispose();
    }

    public async Task SetDeviceConnectionAsync(string host, int port, string deviceName, bool connect, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);
        var identity = IndiDeviceProvider.Identity(host, port);
        Session? session;
        lock (sync) sessions.TryGetValue(identity, out session);
        if (session?.Connection is not IndiConnection indi)
            throw new DeviceStatusException($"INDI server {identity.ConnectionId} is not connected.");

        var device = new DeviceIdentity(identity, deviceName);
        if (!connect)
        {
            var outcome = await DeviceDisconnectCoordinator.DisconnectAsync(
                new IndiDeviceConnectionCommands(indi, device, ConfirmationTimeout, ConfirmationDelay), cancellationToken).ConfigureAwait(false);
            if (outcome == DeviceDisconnectOutcome.Confirmed) return;
            if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
            throw new DeviceStatusException(outcome switch
            {
                DeviceDisconnectOutcome.NotSent => $"INDI device '{deviceName}' disconnect request was not sent.",
                DeviceDisconnectOutcome.Rejected => $"INDI device '{deviceName}' rejected the disconnect request.",
                _ => $"INDI device '{deviceName}' did not report connected=False in time."
            });
        }

        using var timeout = new CancellationTokenSource(ConfirmationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await indi.SetConnectionAsync(device, connect, linked.Token).ConfigureAwait(false);
            // Drivers apply the change asynchronously, so the first answer can still show the previous state.
            while (true)
            {
                if (connect && indi.TryGetConnectionFailure(device, out var reason))
                    throw new DeviceStatusException($"INDI device '{deviceName}' could not connect: {(string.IsNullOrWhiteSpace(reason) ? "the driver reported an error" : reason)}");
                if (await indi.ReadConnectionAsync(device, linked.Token).ConfigureAwait(false) == connect) break;
                await Task.Delay(ConfirmationDelay, linked.Token).ConfigureAwait(false);
            }
            if (connect) await indi.WaitForDefinitionsAsync(device, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DeviceStatusException($"INDI device '{deviceName}' did not report connected={connect} in time.");
        }
        catch (Exception ex) when (ex is not DeviceStatusException and not OperationCanceledException)
        {
            throw new DeviceStatusException($"INDI device '{deviceName}' connection request failed.", ex);
        }
    }

    private static IReadOnlyList<IndiDeviceInfo> Describe(DeviceChange.Snapshot snapshot) =>
    [
        .. snapshot.States.Select(state => new IndiDeviceInfo(
            state.Name,
            state.Kind,
            state.Connection switch { DeviceConnectionState.Connected => true, DeviceConnectionState.Disconnected => false, _ => null },
            state.Activity == DeviceActivityState.Busy,
            state.HasError))
    ];

    private async Task MonitorAsync(ConnectionIdentity identity, Session session, IAsyncEnumerator<DeviceChange> enumerator, Action<IReadOnlyList<IndiDeviceInfo>> onDevices, Action onLost)
    {
        try
        {
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                if (enumerator.Current is not DeviceChange.Snapshot snapshot || session.Lifetime.IsCancellationRequested) continue;
                try { onDevices(Describe(snapshot)); }
                catch (Exception ex) { logger.Warn(ex, "Handling INDI device update of {0} failed.", identity.ConnectionId); }
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.Warn(ex, "INDI server connection {0} was lost.", identity.ConnectionId);
            bool current;
            lock (sync) current = sessions.TryGetValue(identity, out var active) && ReferenceEquals(active, session);
            if (current) onLost();
        }
        finally
        {
            try { await enumerator.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private sealed class Session(IDeviceProviderConnection connection, CancellationTokenSource lifetime)
    {
        public IDeviceProviderConnection Connection { get; } = connection;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public Task? Monitor { get; set; }
    }
}
