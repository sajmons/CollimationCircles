using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Indi;

// Direct INDI (XML over TCP) provider. An INDI connection is stateful: it must stay open while its devices are used, unlike the per-call Alpaca connections.
internal sealed class IndiDeviceProvider : IDeviceProvider
{
    public const string Id = "indi";
    public const int DefaultPort = 7624;
    private readonly TimeSpan settleDelay;
    private readonly TimeSpan observationTimeout;

    public IndiDeviceProvider() : this(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5)) { }

    internal IndiDeviceProvider(TimeSpan settleDelay, TimeSpan observationTimeout)
    {
        if (settleDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(settleDelay));
        if (observationTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(observationTimeout));
        this.settleDelay = settleDelay;
        this.observationTimeout = observationTimeout;
    }

    public string ProviderId => Id;

    public Task<IDeviceProviderConnection> OpenConnectionAsync(ConnectionIdentity connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParse(connection, out var host, out var port))
            throw new ArgumentException("Invalid INDI connection identity.", nameof(connection));
        return Task.FromResult<IDeviceProviderConnection>(new IndiConnection(connection, host, port, settleDelay, observationTimeout));
    }

    internal static ConnectionIdentity Identity(string host, int port = DefaultPort)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new ConnectionIdentity(Id, new UriBuilder("indi", host.Trim().Trim('[', ']'), port).Uri.AbsoluteUri);
    }

    private static bool TryParse(ConnectionIdentity connection, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (connection.ProviderId != Id || !Uri.TryCreate(connection.ConnectionId, UriKind.Absolute, out var uri) ||
            uri.Scheme != "indi" || uri.IsDefaultPort || uri.Port is < 1 or > 65535 || string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        host = uri.Host;
        port = uri.Port;
        return true;
    }
}
