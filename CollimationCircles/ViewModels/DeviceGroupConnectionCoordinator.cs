using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    internal enum ExclusiveConnectOutcome
    {
        ReadyToConnect,
        Conflict
    }

    internal sealed record ExclusiveConnectResult(ExclusiveConnectOutcome Outcome, DiscoveredDevice? ConflictDevice)
    {
        public static ExclusiveConnectResult Ready() => new(ExclusiveConnectOutcome.ReadyToConnect, null);

        public static ExclusiveConnectResult Conflict(DiscoveredDevice device) => new(ExclusiveConnectOutcome.Conflict, device);
    }

    internal sealed class DeviceGroupConnectionCoordinator
    {
        public async Task<ExclusiveConnectResult> EnsureExclusiveConnectAsync(
            DiscoveredDevice target,
            IReadOnlyCollection<DiscoveredDevice> group,
            Func<DiscoveredDevice, Task<bool>> disconnectAsync)
        {
            if (group.Any(other => !ReferenceEquals(other, target) && other.ConnectionStatus is null))
            {
                return ExclusiveConnectResult.Conflict(target);
            }

            foreach (var other in group.Where(other => !ReferenceEquals(other, target) && other.IsConnected))
            {
                if (!await disconnectAsync(other))
                {
                    return ExclusiveConnectResult.Conflict(other);
                }
            }

            return ExclusiveConnectResult.Ready();
        }
    }
}
