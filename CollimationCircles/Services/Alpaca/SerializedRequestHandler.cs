using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca
{
    // Simple Alpaca servers (for example indi_alpaca_server) handle one request at a time and stall on parallel ones,
    // so requests to the same server are serialized across all Alpaca clients. The timeout starts after the gate is
    // acquired, so one stalled request does not make every queued request time out.
    internal sealed class SerializedRequestHandler(HttpMessageHandler inner, TimeSpan timeout) : DelegatingHandler(inner)
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var gate = gates.GetOrAdd(request.RequestUri?.Authority ?? string.Empty, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(timeout);
                try
                {
                    return await base.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TaskCanceledException($"The request was canceled due to the configured timeout of {timeout.TotalSeconds:0} seconds elapsing.", new TimeoutException());
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }
}
