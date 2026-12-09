using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca
{
    // Simple Alpaca servers (for example indi_alpaca_server) handle one request at a time and stall on parallel ones,
    // so requests to the same server are serialized across all Alpaca clients.
    internal sealed class SerializedRequestHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var gate = gates.GetOrAdd(request.RequestUri?.Authority ?? string.Empty, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
