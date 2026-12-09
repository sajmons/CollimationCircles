using System;
using System.Net.Http;
using System.Threading;

namespace CollimationCircles.Services.Alpaca
{
    internal static class AlpacaHttpClientFactory
    {
        public static HttpClient Create(TimeSpan timeout, int maxConnectionsPerServer = int.MaxValue)
        {
            var client = new HttpClient(new SerializedRequestHandler(new SocketsHttpHandler { MaxConnectionsPerServer = maxConnectionsPerServer }, timeout))
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            client.DefaultRequestHeaders.ConnectionClose = true;
            return client;
        }
    }
}
