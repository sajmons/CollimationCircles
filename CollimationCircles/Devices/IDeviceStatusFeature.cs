using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Devices;

internal interface IDeviceStatusFeature
{
    Task SetConnectionAsync(bool connected, CancellationToken cancellationToken);
    Task<bool> ReadConnectionAsync(CancellationToken cancellationToken);
    Task<bool> ReadActivityAsync(CancellationToken cancellationToken);
}