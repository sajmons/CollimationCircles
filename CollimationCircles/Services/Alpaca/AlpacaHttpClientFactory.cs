using System;
using System.Net.Http;

namespace CollimationCircles.Services.Alpaca
{
    internal static class AlpacaHttpClientFactory
    {
        public static HttpClient Create(TimeSpan timeout, int maxConnectionsPerServer = int.MaxValue)
        {
            var client = new HttpClient(new SerializedRequestHandler(new SocketsHttpHandler { MaxConnectionsPerServer = maxConnectionsPerServer }))
            {
                Timeout = timeout
            };
            client.DefaultRequestHeaders.ConnectionClose = true;
            return client;
        }
    }
}
