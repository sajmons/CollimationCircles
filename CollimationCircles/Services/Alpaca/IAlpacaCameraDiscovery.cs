using CollimationCircles.Models;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal interface IAlpacaCameraDiscovery
{
    // Lists the cameras the server is configured with, falling back to probing device numbers on servers without a management API.
    Task<List<Camera>> DiscoverAsync(string address, int port, CancellationToken cancellationToken);

    // Management API only: throws when the server cannot confirm its device list.
    Task<List<Camera>> ReadConfiguredAsync(string address, int port, CancellationToken cancellationToken);
}
