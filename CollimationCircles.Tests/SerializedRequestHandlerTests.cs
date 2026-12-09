using CollimationCircles.Services.Alpaca;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CollimationCircles.Tests;

public class SerializedRequestHandlerTests
{
    [Fact]
    public async Task RequestsToSameServer_RunOneAtATime()
    {
        var inner = new CountingHandler();
        using var client = new HttpClient(new SerializedRequestHandler(inner));

        await Task.WhenAll(
            client.GetAsync("http://serialized.test:1/a"),
            client.GetAsync("http://serialized.test:1/b"),
            client.GetAsync("http://serialized.test:1/c"));

        Assert.Equal(1, inner.MaxConcurrent);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private int current;
        public int MaxConcurrent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int now = Interlocked.Increment(ref current);
            int max;
            while (now > (max = MaxConcurrent) && Interlocked.CompareExchange(ref MaxConcurrent, now, max) != max) { }
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref current);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
