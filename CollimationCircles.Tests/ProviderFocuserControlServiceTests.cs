using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace CollimationCircles.Tests;

[Collection("FocuserQuarantine")]
public class ProviderFocuserControlServiceTests : IDisposable
{
    // The quarantine is process-wide, so an ambiguous move of one test must not block the next one.
    public ProviderFocuserControlServiceTests() => FocuserQuarantine.ClearAll();

    public void Dispose() => FocuserQuarantine.ClearAll();

    [Fact]
    public async Task DiscoverSelectMoveAndHalt_UseAlpacaProtocol()
    {
        await using var harness = new Harness { Devices = Harness.SingleDevice };
        var service = harness.Service;

        var focuser = Assert.Single(await service.DiscoverFocusersAsync("localhost", 11111));
        Assert.Equal(4, focuser.DeviceNumber);
        Assert.Equal("Test focuser", focuser.Name);
        Assert.Equal(100, await service.SelectFocuserAsync(focuser));
        Assert.Equal(110, await service.MoveByAsync(10));
        await service.HaltAsync();

        Assert.Contains("PUT localhost:11111/api/v1/focuser/4/move", harness.Handler.Requests);
        Assert.Contains("Position=110", harness.Handler.Bodies);
        Assert.Contains("PUT localhost:11111/api/v1/focuser/4/halt", harness.Handler.Requests);
        Assert.False(service.IsStopUnconfirmed);
        service.ClearSelectedFocuser();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.MoveByAsync(10));
    }

    [Fact]
    public async Task Discover_ReportsUniqueIdAndFallsBackToDefaultName()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await using var harness = new Harness
        {
            Devices = "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"\",\"UniqueID\":\"abc-123\"}]"
        };

        var focuser = Assert.Single(await harness.Service.DiscoverFocusersAsync("first.test", 1111));

        Assert.Equal(4, focuser.DeviceNumber);
        Assert.Equal("abc-123", focuser.UniqueId);
        Assert.False(string.IsNullOrWhiteSpace(focuser.Name));
        Assert.Equal(100, await harness.Service.SelectFocuserAsync(focuser));
        Assert.Equal(110, await harness.Service.MoveByAsync(10));
        Assert.Contains("PUT first.test:1111/api/v1/focuser/4/move", harness.Handler.Requests);
    }

    [Theory]
    [InlineData(true, 995, 5, 1000)]
    [InlineData(true, 100, -100, 0)]
    [InlineData(false, 100, -50, -50)]
    public async Task Move_WithinLimitsIsSentExactly(bool absolute, int position, int steps, int expectedTarget)
    {
        await using var harness = new Harness { Handler = { Absolute = absolute, Position = position } };
        var service = harness.Service;
        var focuser = Assert.Single(await service.DiscoverFocusersAsync("localhost", 11111), f => f.DeviceNumber == 4);
        Assert.Equal(absolute ? position : null, await service.SelectFocuserAsync(focuser));

        Assert.Equal(absolute ? expectedTarget : null, await service.MoveByAsync(steps));

        Assert.Contains($"Position={expectedTarget}", harness.Handler.Bodies);
        Assert.False(service.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData(true, 995, 10)]
    [InlineData(true, 5, -10)]
    [InlineData(true, 100, 150)]
    [InlineData(false, 100, 150)]
    [InlineData(false, 100, -150)]
    public async Task Move_BeyondLimitsIsRefusedWithoutSending(bool absolute, int position, int steps)
    {
        await using var harness = new Harness { Handler = { Absolute = absolute, Position = position } };
        var service = harness.Service;
        var focuser = Assert.Single(await service.DiscoverFocusersAsync("localhost", 11111), f => f.DeviceNumber == 4);
        await service.SelectFocuserAsync(focuser);

        await Assert.ThrowsAsync<FocuserMoveRefusedException>(() => service.MoveByAsync(steps));

        Assert.DoesNotContain(harness.Handler.Requests, r => r.StartsWith("PUT "));
        Assert.False(service.IsStopUnconfirmed);
        Assert.Equal(absolute ? position + 1 : null, await service.MoveByAsync(1));
    }

    [Fact]
    public async Task Move_ZeroStepsOnlyReadsThePosition()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();

        Assert.Equal(100, await harness.Service.MoveByAsync(0));

        Assert.DoesNotContain(harness.Handler.Requests, r => r.StartsWith("PUT "));
    }

    [Fact]
    public async Task Move_TimesOutWhenTheFocuserKeepsMoving()
    {
        await using var harness = new Harness(moveTimeout: TimeSpan.FromMilliseconds(100));
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/ismoving") ? Reply("true") : null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));

        Assert.True(harness.Service.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));
    }

    [Fact]
    public async Task DiscoveryFromOldServer_CannotBeSelectedAfterServerChangesBack()
    {
        await using var harness = new Harness();
        var service = harness.Service;
        var original = Assert.Single(await service.DiscoverFocusersAsync("first.test", 1111), f => f.DeviceNumber == 4);
        await service.DiscoverFocusersAsync("other.test", 2222);
        await service.DiscoverFocusersAsync("first.test", 1111);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SelectFocuserAsync(original));

        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/maxstep"));
    }

    [Fact]
    public async Task DiscoveryOnAnotherServer_KeepsTheSelectionAndBothSessions()
    {
        await using var harness = new Harness();
        var first = await harness.DiscoverAndSelectAsync();

        var other = Assert.Single(await harness.Service.DiscoverFocusersAsync("other.test", 2222), f => f.DeviceNumber == 4);

        Assert.NotSame(first, other);
        Assert.Equal(("other.test", 2222), (other.ServerAddress, other.ServerPort));
        Assert.Equal(110, await harness.Service.MoveByAsync(10));
        Assert.Contains("PUT first.test:1111/api/v1/focuser/4/move", harness.Handler.Requests);
        Assert.Equal(110, await harness.Service.SelectFocuserAsync(other));
        Assert.Equal(120, await harness.Service.MoveByAsync(10));
        Assert.Contains("PUT other.test:2222/api/v1/focuser/4/move", harness.Handler.Requests);
    }

    [Fact]
    public async Task ReleaseServer_DropsOnlyThatServersSessionAndSelection()
    {
        await using var harness = new Harness();
        var first = await harness.DiscoverAndSelectAsync();
        var other = Assert.Single(await harness.Service.DiscoverFocusersAsync("other.test", 2222), f => f.DeviceNumber == 4);

        await harness.Service.ReleaseServerAsync("other.test", 2222);

        Assert.Equal(110, await harness.Service.MoveByAsync(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.SelectFocuserAsync(other));

        await harness.Service.ReleaseServerAsync("first.test", 1111);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.MoveByAsync(10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.SelectFocuserAsync(first));
    }

    [Fact]
    public async Task PendingDiscovery_CannotReturnAfterServerChangesBack()
    {
        await using var harness = new Harness();
        var entered = Signal();
        var release = Signal();
        var count = 0;
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/management/v1/configureddevices" && Interlocked.Increment(ref count) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var discovery = harness.Service.DiscoverFocusersAsync("first.test", 1111);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Service.DiscoverFocusersAsync("other.test", 2222);
        await harness.Service.DiscoverFocusersAsync("first.test", 1111);
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => discovery);
    }

    [Fact]
    public async Task ClearDuringPendingDiscovery_DiscardsTheLateResult()
    {
        await using var harness = new Harness();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/management/v1/configureddevices")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var discovery = harness.Service.DiscoverFocusersAsync("first.test", 1111);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        harness.Service.ClearSelectedFocuser();
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => discovery);
    }

    [Fact]
    public async Task DiscoveryFailure_IsReportedAndLeavesNoSession()
    {
        await using var harness = new Harness();
        harness.Handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath == "/management/v1/configureddevices"
            ? Task.FromException<HttpResponseMessage?>(new HttpRequestException("unreachable"))
            : Task.FromResult<HttpResponseMessage?>(null);

        await Assert.ThrowsAsync<HttpRequestException>(() => harness.Service.DiscoverFocusersAsync("first.test", 1111));

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 4 }));
    }

    [Fact]
    public async Task SelectionChangedDuringCapabilities_CannotPublishOldSelection()
    {
        await using var harness = new Harness();
        var entered = Signal();
        var release = Signal();
        await harness.Service.DiscoverFocusersAsync("first.test", 1111);
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v1/focuser/4/absolute")
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var first = harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 4 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, await harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal(100, await harness.Service.MoveByAsync(0));
    }

    [Fact]
    public async Task HaltDuringPreflight_PreventsLaterMoveDispatch()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        var positions = 0;
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/position") && Interlocked.Increment(ref positions) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = harness.Service.HaltAsync();
        try
        {
            await halt.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(move.IsCompleted);
            Assert.False(harness.Service.IsStopUnconfirmed);
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        Assert.DoesNotContain("PUT first.test:1111/api/v1/focuser/4/move", harness.Handler.Requests);
        Assert.Contains("PUT first.test:1111/api/v1/focuser/4/halt", harness.Handler.Requests);
    }

    [Fact]
    public async Task HaltDuringMoveDispatch_WaitsForTheMoveResponse()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = harness.Service.HaltAsync();
        try
        {
            Assert.False(halt.IsCompleted);
            Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/halt"));
        }
        finally
        {
            release.TrySetResult();
        }

        await halt.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(await Record.ExceptionAsync(() => move));
        Assert.False(harness.Service.IsStopUnconfirmed);
    }

    [Fact]
    public async Task HaltDuringAmbiguousDispatch_WaitsAndKeepsMotionUnconfirmed()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
                throw new HttpRequestException("ambiguous move");
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = harness.Service.HaltAsync();
        try
        {
            Assert.False(halt.IsCompleted);
            Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/halt"));
        }
        finally
        {
            release.TrySetResult();
        }

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Contains("PUT first.test:1111/api/v1/focuser/4/halt", harness.Handler.Requests);
    }

    [Theory]
    [InlineData("moving")]
    [InlineData("invalid")]
    [InlineData("error")]
    [InlineData("cancel")]
    public async Task HaltWithoutMove_RequiresValidStoppedObservation_AndCanRetry(string failure)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) =>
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

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());

        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Throws<FocuserMotionUnconfirmedException>(() => harness.Service.ClearSelectedFocuser());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        harness.Handler.Intercept = null;
        await harness.Service.HaltAsync();
        Assert.False(harness.Service.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData("move")]
    [InlineData("halt")]
    public async Task MalformedCommandResponse_IsNeverAcknowledged(string command)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/" + command)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"Value\":null}") }
                : null);

        if (command == "move")
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));
        else
            await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());

        Assert.True(harness.Service.IsStopUnconfirmed);
    }

    [Fact]
    public async Task RejectedMove_ReleasesTheFocuserForANewMove()
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/move")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1025,\"ErrorMessage\":\"refused\"}") }
                : null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.MoveByAsync(10));

        Assert.False(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        Assert.Equal(110, await harness.Service.MoveByAsync(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguousMove_QuarantinesTheFocuserEvenAfterHalt(bool canceled)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/move")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));
        harness.Handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));

        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Equal(2, harness.Handler.Requests.Count(r => r == "PUT first.test:1111/api/v1/focuser/4/halt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HaltDispatchFailure_PreservesSelectionAndAllowsRetry(bool canceled)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/halt")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());

        Assert.True(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        await harness.Service.HaltAsync();
        Assert.False(harness.Service.IsStopUnconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationFailureAfterAcceptedMove_RequiresConfirmedHalt(bool canceled)
    {
        await using var harness = new Harness();
        await harness.DiscoverAndSelectAsync();
        harness.Handler.Intercept = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/ismoving")
            ? Task.FromException<HttpResponseMessage?>(canceled ? new OperationCanceledException() : new HttpRequestException("failed"))
            : Task.FromResult<HttpResponseMessage?>(null);

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.MoveByAsync(10));

        Assert.True(harness.Service.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        harness.Handler.Intercept = null;
        await harness.Service.HaltAsync();
        Assert.False(harness.Service.IsStopUnconfirmed);
        Assert.Equal(110, await harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownEndpointChangeBeforeHalt_NeverSendsHalt(bool restore)
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        focuser.DeviceNumber = 5;
        if (restore) focuser.DeviceNumber = 4;

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());

        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/halt"));
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
    }

    [Fact]
    public async Task EndpointChangedAndRestoredDuringMove_HaltIsNotSent()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ismoving"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        focuser.DeviceNumber = 4;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        release.SetResult();

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        Assert.True(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/halt"));
    }

    [Fact]
    public async Task EndpointChangedAndRestoredDuringHalt_RemainsUnconfirmedAndCannotRetry()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/halt"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var halt = harness.Service.HaltAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        focuser.DeviceNumber = 4;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.SelectFocuserAsync(new Focuser { ServerAddress = "first.test", ServerPort = 1111, DeviceNumber = 5 }));
        release.SetResult();

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
        harness.Handler.Intercept = null;
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        Assert.True(harness.Service.IsStopUnconfirmed);
        Assert.Single(harness.Handler.Requests, r => r == "PUT first.test:1111/api/v1/focuser/4/halt");
    }

    [Fact]
    public async Task InvalidationWhileHaltWaitsForMoveDispatch_HaltCannotConfirmStop()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/move"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var halt = harness.Service.HaltAsync();
        Assert.False(halt.IsCompleted);
        focuser.DeviceNumber = 5;
        release.SetResult();

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
    }

    [Fact]
    public async Task InvalidationDuringHaltObservation_DoesNotConfirmStop()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/ismoving"))
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var halt = harness.Service.HaltAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        release.SetResult();

        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => halt);
        Assert.True(harness.Service.IsStopUnconfirmed);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        Assert.Single(harness.Handler.Requests, r => r.EndsWith("/halt"));
    }

    [Fact]
    public async Task InvalidationDuringPreflight_PreventsMoveDispatch()
    {
        await using var harness = new Harness();
        var focuser = await harness.DiscoverAndSelectAsync();
        var entered = Signal();
        var release = Signal();
        var positions = 0;
        harness.Handler.Intercept = async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/position") && Interlocked.Increment(ref positions) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
            return null;
        };
        var move = harness.Service.MoveByAsync(10);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        focuser.DeviceNumber = 5;
        release.SetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(() => move);
        await Assert.ThrowsAsync<FocuserMotionUnconfirmedException>(() => harness.Service.HaltAsync());
        Assert.DoesNotContain(harness.Handler.Requests, r => r.EndsWith("/move") || r.EndsWith("/halt"));
    }

    [Fact]
    public async Task SelectingFocuser_NeverSendsConnectionRequest()
    {
        await using var harness = new Harness();

        await harness.DiscoverAndSelectAsync();

        Assert.DoesNotContain(harness.Handler.Requests, r => r.StartsWith("PUT ") && r.EndsWith("/connected"));
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static HttpResponseMessage Reply(string value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"{{\"ErrorNumber\":0,\"Value\":{value}}}")
    };

    private sealed class Harness : IAsyncDisposable
    {
        public const string SingleDevice = "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Test focuser\"}]";
        private readonly HttpClient http;
        private ProviderFocuserControlService? service;
        private readonly TimeSpan moveTimeout;

        public Harness(TimeSpan? moveTimeout = null)
        {
            this.moveTimeout = moveTimeout ?? TimeSpan.FromSeconds(10);
            http = new HttpClient(Handler);
        }

        public Handler Handler { get; } = new();

        public string Devices
        {
            get => Handler.Devices;
            init => Handler.Devices = value;
        }

        // A long poll interval keeps discovery to its first snapshot so it does not interfere with the requests under test.
        public ProviderFocuserControlService Service => service ??= new ProviderFocuserControlService(
            new DeviceProviderRegistry([new AlpacaDeviceProvider(new AlpacaDeviceStatusService(http), http, TimeSpan.FromMinutes(10))]),
            new DeviceFeatureRegistry<IFocuserMotionCommands>([new AlpacaFocuserMotionFeatureAdapter()]),
            new DeviceFeatureRegistry<IFocuserPositionFeature>([new AlpacaFocuserPositionFeatureAdapter()]),
            TimeSpan.FromMilliseconds(5), moveTimeout, TimeSpan.FromMinutes(10));

        public async Task<Focuser> DiscoverAndSelectAsync()
        {
            var focuser = Assert.Single(await Service.DiscoverFocusersAsync("first.test", 1111), f => f.DeviceNumber == 4);
            Assert.Equal(100, await Service.SelectFocuserAsync(focuser));
            return focuser;
        }

        public async ValueTask DisposeAsync()
        {
            if (service is not null) await service.DisposeAsync();
            http.Dispose();
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public ConcurrentQueue<string> Bodies { get; } = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }
        public string Devices { get; set; } =
            "[{\"DeviceType\":\"Focuser\",\"DeviceNumber\":4,\"DeviceName\":\"Focuser 4\"},{\"DeviceType\":\"Focuser\",\"DeviceNumber\":5,\"DeviceName\":\"Focuser 5\"}]";
        public bool Absolute { get; set; } = true;
        public int Position { get; set; } = 100;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue($"{request.Method} {uri.Host}:{uri.Port}{uri.AbsolutePath}");
            foreach (var part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
                if (!part.StartsWith("Client", StringComparison.Ordinal)) Bodies.Enqueue(part);
            var intercept = Intercept;
            if (intercept is not null)
            {
                var result = await intercept(request, cancellationToken);
                if (result is not null) return result;
            }

            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Put && path.EndsWith("/move") && Absolute)
            {
                var target = body.Split('&').Single(part => part.StartsWith("Position=", StringComparison.Ordinal))["Position=".Length..];
                Position = int.Parse(target, System.Globalization.CultureInfo.InvariantCulture);
            }

            var value = path switch
            {
                "/management/v1/configureddevices" => Devices,
                var p when p.EndsWith("/connected") => "true",
                var p when p.EndsWith("/absolute") => Absolute ? "true" : "false",
                var p when p.EndsWith("/maxstep") => "1000",
                var p when p.EndsWith("/maxincrement") => "100",
                var p when p.EndsWith("/position") => Position.ToString(System.Globalization.CultureInfo.InvariantCulture),
                var p when p.EndsWith("/ismoving") => "false",
                var p when p.EndsWith("/move") || p.EndsWith("/halt") => "null",
                _ => throw new InvalidOperationException($"Unexpected request: {uri}")
            };
            return path == "/management/v1/configureddevices"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value) }
                : Reply(value);
        }
    }
}
