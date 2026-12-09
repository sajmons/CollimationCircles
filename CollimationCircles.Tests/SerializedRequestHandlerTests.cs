using CollimationCircles.Services.Alpaca;
using System;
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
        using var client = new HttpClient(new SerializedRequestHandler(inner, TimeSpan.FromSeconds(5)));

        await Task.WhenAll(
            client.GetAsync("http://serialized.test:1/a"),
            client.GetAsync("http://serialized.test:1/b"),
            client.GetAsync("http://serialized.test:1/c"));

        Assert.Equal(1, inner.MaxConcurrent);
    }

    [Fact]
    public async Task StalledRequest_TimesOutWithoutFailingQueuedRequests()
    {
        var inner = new StallFirstHandler();
        using var client = new HttpClient(new SerializedRequestHandler(inner, TimeSpan.FromMilliseconds(300)))
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        var stalled = client.GetAsync("http://stalled.test:1/first");
        var queued = client.GetAsync("http://stalled.test:1/second");

        await Assert.ThrowsAsync<TaskCanceledException>(() => stalled);
        using var response = await queued;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed class StallFirstHandler : HttpMessageHandler
    {
        private int calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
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
