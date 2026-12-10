using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

// A focuser whose move or halt may still take effect stays blocked for new moves across reconnects of its server until it is safely re-adopted.
// Re-adoption needs a halt that was accepted, a settle time since the ambiguity and consecutive idle observations.
internal static class FocuserQuarantine
{
    private static readonly Dictionary<DeviceIdentity, DateTime> entries = [];
    private static readonly object sync = new();

    internal static TimeSpan SettleTime { get; set; } = TimeSpan.FromSeconds(20);

    internal static TimeSpan ProbeInterval { get; set; } = TimeSpan.FromSeconds(1);

    internal static int RequiredIdleObservations { get; set; } = 2;

    public static void Mark(DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (sync) entries[device] = DateTime.UtcNow;
    }

    public static bool IsQuarantined(DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (sync) return entries.ContainsKey(device);
    }

    internal static void Clear(DeviceIdentity device)
    {
        ArgumentNullException.ThrowIfNull(device);
        lock (sync) entries.Remove(device);
    }

    internal static void ClearAll()
    {
        lock (sync) entries.Clear();
    }

    // isMoving returns null when the state cannot be read; any non-idle or unreadable answer keeps the quarantine.
    public static async Task<bool> TryReadoptAsync(DeviceIdentity device, Func<CancellationToken, Task<bool?>> isMoving, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(isMoving);
        DateTime since;
        lock (sync)
        {
            if (!entries.TryGetValue(device, out since)) return true;
        }

        if (DateTime.UtcNow - since < SettleTime) return false;

        for (int i = 0; i < RequiredIdleObservations; i++)
        {
            if (i > 0) await Task.Delay(ProbeInterval, cancellationToken).ConfigureAwait(false);
            if (await isMoving(cancellationToken).ConfigureAwait(false) is not false) return false;
        }

        lock (sync)
        {
            // A newer ambiguity during the probe wins.
            if (entries.TryGetValue(device, out var current) && current != since) return false;
            entries.Remove(device);
        }
        return true;
    }
}
