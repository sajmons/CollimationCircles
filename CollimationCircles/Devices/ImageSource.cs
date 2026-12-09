using System;

namespace CollimationCircles.Devices;

internal abstract record ImageSourceIdentity
{
    private ImageSourceIdentity() { }

    internal sealed record DeviceSource : ImageSourceIdentity
    {
        public DeviceIdentity Device { get; }
        public string StreamId { get; }

        public DeviceSource(DeviceIdentity device, string streamId)
        {
            ArgumentNullException.ThrowIfNull(device);
            ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
            Device = device;
            StreamId = streamId;
        }
    }

    internal sealed record LocalSource : ImageSourceIdentity
    {
        public string ProviderId { get; }
        public string SourceId { get; }

        public LocalSource(string providerId, string sourceId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
            ProviderId = providerId;
            SourceId = sourceId;
        }
    }
}
