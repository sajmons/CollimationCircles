using System;

namespace CollimationCircles.Devices;

internal sealed record ConnectionIdentity
{
    public string ProviderId { get; }
    public string ConnectionId { get; }

    public ConnectionIdentity(string providerId, string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ProviderId = providerId;
        ConnectionId = connectionId;
    }
}

internal sealed record DeviceIdentity
{
    public ConnectionIdentity Connection { get; }
    public string SourceId { get; }

    public DeviceIdentity(ConnectionIdentity connection, string sourceId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        Connection = connection;
        SourceId = sourceId;
    }
}
