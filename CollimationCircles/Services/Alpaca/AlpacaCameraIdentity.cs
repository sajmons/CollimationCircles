using CollimationCircles.Devices;
using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CollimationCircles.Services.Alpaca;

// Where an Alpaca camera image source points: a server and either a stable unique ID or a plain device number.
internal sealed record AlpacaCameraTarget(ConnectionIdentity Connection, string Host, int Port, int? DeviceNumber, string? UniqueId);

internal static class AlpacaCameraIdentity
{
    private const string CameraType = "camera";
    private const string UniqueIdSegment = "uid";

    public static ImageSourceIdentity.DeviceSource ImageSource(Camera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        var device = AlpacaDeviceProvider.DiscoveredIdentity(
            AlpacaDeviceProvider.Identity(camera.ServerAddress, camera.ServerPort),
            DeviceStatusKind.Camera, camera.DeviceNumber, camera.AlpacaUniqueId);
        return new ImageSourceIdentity.DeviceSource(device, AlpacaImageSourceProvider.ImageStreamId);
    }

    public static bool TryParseTarget(DeviceIdentity device, out AlpacaCameraTarget target)
    {
        target = null!;
        ArgumentNullException.ThrowIfNull(device);
        var connection = device.Connection;
        if (connection.ProviderId != AlpacaDeviceProvider.Id || !Uri.TryCreate(connection.ConnectionId, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp)
            return false;

        var parts = device.SourceId.Split('/');
        if (parts is [CameraType, UniqueIdSegment, { Length: > 0 } escaped])
        {
            target = new AlpacaCameraTarget(connection, uri.Host, uri.Port, null, Uri.UnescapeDataString(escaped));
            return true;
        }

        if (AlpacaDeviceStatusFeatureAdapter.TryParseEndpoint(device.SourceId, out var kind, out int number) && kind == DeviceStatusKind.Camera)
        {
            target = new AlpacaCameraTarget(connection, uri.Host, uri.Port, number, null);
            return true;
        }

        return false;
    }

    // UniqueID can follow a device across renumbering. Without it, only the original endpoint is known.
    // Cameras are null when the server could not confirm its device list.
    public static int ResolveDeviceNumber(AlpacaCameraTarget target, IEnumerable<Camera>? cameras, Exception? discoveryError)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.UniqueId is { } uniqueId)
        {
            if (cameras is null) throw new InvalidOperationException("Cannot verify the selected Alpaca camera identity.", discoveryError);
            var matches = cameras.Where(camera => camera.APIType == APIType.Alpaca &&
                string.Equals(camera.AlpacaUniqueId, uniqueId, StringComparison.Ordinal)).Take(2).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("The selected Alpaca camera could not be uniquely identified after discovery.");
            return matches[0].DeviceNumber;
        }

        int number = target.DeviceNumber ?? throw new ArgumentException("The target has neither a unique ID nor a device number.", nameof(target));
        if (cameras is not null && !cameras.Any(camera => camera.APIType == APIType.Alpaca && camera.DeviceNumber == number))
            throw new InvalidOperationException("The selected Alpaca camera could not be uniquely identified after discovery.");
        return number;
    }

    public static void UpdateEndpoint(Camera selected, int deviceNumber)
    {
        if (selected.DeviceNumber == deviceNumber) return;
        if (string.IsNullOrWhiteSpace(selected.AlpacaUniqueId))
            throw new InvalidOperationException("A camera endpoint cannot be changed without a matching unique identity.");
        selected.ChangeEndpointAndInvalidate(deviceNumber);
    }
}