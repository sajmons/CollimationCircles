using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CollimationCircles.Services.Alpaca;

internal static class AlpacaCameraIdentity
{
    // UniqueID can follow a device across renumbering. Without it, only the original endpoint is known.
    public static Camera Resolve(Camera selected, IEnumerable<Camera> candidates)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(candidates);
        bool hasId = !string.IsNullOrWhiteSpace(selected.AlpacaUniqueId);
        var matches = candidates.Where(candidate =>
            candidate.APIType == APIType.Alpaca && candidate.ServerPort == selected.ServerPort &&
            string.Equals(candidate.ServerAddress.Trim().Trim('[', ']'), selected.ServerAddress.Trim().Trim('[', ']'), StringComparison.OrdinalIgnoreCase) &&
            (hasId
                ? string.Equals(candidate.AlpacaUniqueId, selected.AlpacaUniqueId, StringComparison.Ordinal)
                : candidate.DeviceNumber == selected.DeviceNumber)).Take(2).ToArray();

        if (matches.Length != 1)
            throw new InvalidOperationException("The selected Alpaca camera could not be uniquely identified after discovery.");
        return matches[0];
    }

    public static void UpdateEndpoint(Camera selected, Camera matched)
    {
        if (selected.DeviceNumber == matched.DeviceNumber) return;
        if (string.IsNullOrWhiteSpace(selected.AlpacaUniqueId) ||
            !string.Equals(selected.AlpacaUniqueId, matched.AlpacaUniqueId, StringComparison.Ordinal))
            throw new InvalidOperationException("A camera endpoint cannot be changed without a matching unique identity.");
        selected.ChangeEndpointAndInvalidate(matched.DeviceNumber);
    }
}