using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

public class AlpacaFocuserIdentityTests
{
    [Fact]
    public async Task DiscoveryFromOldServer_CannotBeSelectedAfterServerChangesBack()
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var original = Assert.Single(await client.DiscoverFocusersAsync("first.test", 1111));
        await client.DiscoverFocusersAsync("other.test", 2222);
        await client.DiscoverFocusersAsync("first.test", 1111);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SelectFocuserAsync(original));
        Assert.DoesNotContain(handler.Requests, r => r.Contains("/api/v1/focuser/"));
    }

    [Fact]
    public async Task PendingDiscovery_CannotReturnAfterServerChangesBack()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        var count = 0;
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/management/v1/configureddevices" && Interlocked.Increment(ref count) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var discovery = client.DiscoverFocusersAsync("first.test", 1111);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.DiscoverFocusersAsync("other.test", 2222);
        await client.DiscoverFocusersAsync("first.test", 1111);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => discovery);
    }

    [Fact]
    public async Task SelectionChangedDuringCapabilities_CannotPublishOldSelection()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/focuser/4/absolute")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        await client.DiscoverFocusersAsync("first.test", 1111);
        var first = client.SelectFocuserAsync(new Focuser { DeviceNumber = 4 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, await client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal(100, await client.GetPositionAsync());
        Assert.DoesNotContain(handler.Requests, r => r.Contains("/focuser/4/maxstep"));
    }

    [Fact]
    public async Task HaltDuringPreflight_PreventsLaterMoveDispatch()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        var positions = 0;
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/position") && Interlocked.Increment(ref positions) == 2)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = client.HaltAsync();
        try
        {
            await halt.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(move.IsCompleted);
            Assert.False(client.IsStopUnconfirmed);
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        Assert.DoesNotContain(handler.Requests, r => r.Contains("PUT first.test:1111/api/v1/focuser/4/move"));
        Assert.Contains(handler.Requests, r => r.Contains("PUT first.test:1111/api/v1/focuser/4/halt"));
    }

    [Fact]
    public async Task HaltDuringMoveDispatch_WaitsForTheMoveResponse()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = client.HaltAsync();
        try
        {
            Assert.False(halt.IsCompleted);
            Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/halt"));
        }
        finally
        {
            release.TrySetResult();
        }
        await halt.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(await Record.ExceptionAsync(() => move));
        Assert.False(client.IsStopUnconfirmed);
    }

    [Fact]
    public async Task EndpointChangedAndRestoredDuringMove_HaltIsNotSent()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ismoving"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        focuser.DeviceNumber = 4;
        await client.DiscoverFocusersAsync("other.test", 2222);
        await client.DiscoverFocusersAsync("first.test", 1111);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        release.SetResult();
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        Assert.True(client.IsStopUnconfirmed);
        handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/halt"));
        Assert.DoesNotContain(handler.Requests, r => r.Contains("other.test:2222/api/v1/focuser/"));
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
    }

    [Fact]
    public async Task EndpointChangedAndRestoredDuringHalt_RemainsUnconfirmedAndCannotRetry()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/halt"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        var halt = client.HaltAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        focuser.DeviceNumber = 4;
        await client.DiscoverFocusersAsync("other.test", 2222);
        await client.DiscoverFocusersAsync("first.test", 1111);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        release.SetResult();
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(client.IsStopUnconfirmed);
        handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
        Assert.Single(handler.Requests, r => r == "PUT first.test:1111/api/v1/focuser/4/halt");
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/ismoving"));
    }

    [Theory]
    [InlineData("moving")]
    [InlineData("invalid")]
    [InlineData("error")]
    [InlineData("cancel")]
    public async Task HaltWithoutMove_RequiresValidStoppedObservation_AndCanRetry(string failure)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        handler.Intercept = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ismoving"))
            {
                return failure switch
                {
                    "moving" => Task.FromResult<HttpResponseMessage?>(Reply("true")),
                    "invalid" => Task.FromResult<HttpResponseMessage?>(Reply("null")),
                    "error" => Task.FromException<HttpResponseMessage?>(new HttpRequestException("failed")),
                    _ => Task.FromException<HttpResponseMessage?>(new OperationCanceledException())
                };
            }
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
        Assert.Throws<FocuserMotionUnconfirmedException>(() => client.ClearSelectedFocuser());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        handler.Intercept = null;
        await client.HaltAsync();
        Assert.False(client.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("halt")]
    public async Task MalformedCommandResponse_IsNeverAcknowledged(string command)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/" + command)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Value\":null}") }
                : null);
        if (command == "move")
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.MoveByAsync(10));
        else
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguousMove_KeepsOriginalEndpointQuarantinedEvenAfterHalt(bool canceled)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/move")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.MoveByAsync(10));
        handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        Assert.True(client.IsStopUnconfirmed);
        Assert.Equal(2, handler.Requests.Count(r => r == "PUT first.test:1111/api/v1/focuser/4/halt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HaltDispatchFailure_PreservesSelectionAndAllowsRetry(bool canceled)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/halt")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
        handler.Intercept = null;
        await client.HaltAsync();
        Assert.False(client.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationFailureAfterAcceptedMove_RequiresConfirmedHalt(bool canceled)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/ismoving")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.MoveByAsync(10));
        Assert.True(client.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
        handler.Intercept = null;
        await client.HaltAsync();
        Assert.False(client.IsStopUnconfirmed);
        Assert.Equal(100, await client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
    }

    [Fact]
    public async Task HaltDuringAmbiguousDispatch_WaitsAndKeepsMotionUnconfirmed()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
                throw new HttpRequestException("ambiguous move");
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = await SelectedAsync(http);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = client.HaltAsync();
        try
        {
            Assert.False(halt.IsCompleted);
            Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/halt"));
        }
        finally
        {
            release.TrySetResult();
        }
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(client.IsStopUnconfirmed);
        Assert.Contains(handler.Requests, r => r == "PUT first.test:1111/api/v1/focuser/4/halt");
    }

    [Theory]
    [InlineData("number", false)]
    [InlineData("number", true)]
    [InlineData("server", false)]
    [InlineData("server", true)]
    public async Task KnownEndpointChangeBeforeHalt_NeverSendsHalt(string change, bool restore)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        if (change == "number")
        {
            focuser.DeviceNumber = 5;
            if (restore) focuser.DeviceNumber = 4;
        }
        else
        {
            await client.DiscoverFocusersAsync("other.test", 2222);
            if (restore) await client.DiscoverFocusersAsync("first.test", 1111);
        }

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.True(client.IsStopUnconfirmed);
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/halt"));
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.SelectFocuserAsync(new Focuser { DeviceNumber = 5 }));
    }

    [Fact]
    public async Task InvalidationWhileHaltWaitsForMoveDispatch_PreventsHaltDispatch()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = client.HaltAsync();
        Assert.False(halt.IsCompleted);
        focuser.DeviceNumber = 5;
        release.SetResult();
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(client.IsStopUnconfirmed);
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/halt"));
    }

    [Fact]
    public async Task InvalidationDuringHaltObservation_DoesNotConfirmStop()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ismoving"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        var halt = client.HaltAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        release.SetResult();
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(client.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.Single(handler.Requests, r => r.EndsWith("/halt"));
    }

    [Fact]
    public async Task InvalidationDuringPreflight_PreventsMoveAndHaltDispatch()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        var positions = 0;
        handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/position") && Interlocked.Increment(ref positions) == 2)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = await DiscoverAndSelectAsync(client);
        var move = client.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => client.HaltAsync());
        Assert.DoesNotContain(handler.Requests, r => r.EndsWith("/move") || r.EndsWith("/halt"));
    }

    [Fact]
    public async Task InvalidationDuringConnectedRead_PreventsConnectionDispatch()
    {
        var handler = new Handler();
        var entered = Signal();
        var release = Signal();
        handler.Intercept = async (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/connected"))
            {
                entered.TrySetResult();
                await release.Task;
                return Reply("false");
            }
            return null;
        };
        using var http = new HttpClient(handler);
        var client = new AlpacaFocuserClient(http);
        var focuser = Assert.Single(await client.DiscoverFocusersAsync("first.test", 1111));
        var selection = client.SelectFocuserAsync(focuser);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => selection);
        Assert.DoesNotContain(handler.Requests, r => r == "PUT first.test:1111/api/v1/focuser/4/connected");
    }

    private static async Task<AlpacaFocuserClient> SelectedAsync(HttpClient http)
    {
        var client = new AlpacaFocuserClient(http);
        await DiscoverAndSelectAsync(client);
        return client;
    }

    private static async Task<Focuser> DiscoverAndSelectAsync(AlpacaFocuserClient client)
    {
        var focuser = Assert.Single(await client.DiscoverFocusersAsync("first.test", 1111));
        Assert.Equal(100, await client.SelectFocuserAsync(focuser));
        return focuser;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Reply(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}")
    };

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");
            var intercept = Intercept;
            if (intercept is not null)
            {
                var result = await intercept(request, cancellationToken);
                if (result is not null) return result;
            }
            var value = uri.AbsolutePath switch
            {
                "/management/v1/configureddevices" => "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Focuser\"}]",
                var path when path.EndsWith("/connected") || path.EndsWith("/absolute") => "true",
                var path when path.EndsWith("/maxstep") => "1000",
                var path when path.EndsWith("/maxincrement") => "100",
                var path when path.EndsWith("/position") => "100",
                var path when path.EndsWith("/ismoving") => "false",
                var path when path.EndsWith("/move") || path.EndsWith("/halt") => "null",
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return Reply(value);
        }
    }
}
