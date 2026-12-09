using CollimationCircles.Models;
using CollimationCircles.Services.Alpaca;
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace CollimationCircles.Tests;

public class AlpacaTelescopeMotionTests
{
    [Theory]
    [InlineData("connected")]
    [InlineData("atpark")]
    public async Task StopDuringUnresponsivePreflight_CompletesAndPreventsLateStart(string endpoint)
    {
        var handler = new TelescopeHandler { PauseRead = endpoint, IgnorePrerequisiteCancellation = true, Connected = false };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.SelectMount(new TelescopeMount { Name = "other", DeviceNumber = 1 });
            await client.StopMotion().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompletePrerequisiteRead.Task.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
            handler.CompletePrerequisiteRead.TrySetResult();
            await handler.PrerequisiteResponseReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide" ||
                (request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")));
            if (endpoint == "connected")
                Assert.DoesNotContain(handler.Requests, request => request.Body.Contains("Connected=true"));
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task ReplacementDuringPreflight_DoesNotReceiveStopAndNewMountCanMove()
    {
        var handler = new TelescopeHandler { PauseRead = "connected", Connected = false };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            handler.DeviceUniqueId = "replacement";
            var replacement = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
            client.SelectMount(replacement);
            handler.CompletePrerequisiteRead.TrySetResult();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            await client.StopMotion();
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");

            await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
            await client.StopMotion();
            Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task StopInvalidatesStartsAlreadyQueuedBehindPreflight()
    {
        var handler = new TelescopeHandler { PauseRead = "connected", IgnorePrerequisiteCancellation = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var first = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queued = client.StartMotion(TelescopeDirection.Down, 0.5, CancellationToken.None);
            var stop = client.StopMotion();
            await stop.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
            var queuedFailure = await Record.ExceptionAsync(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(queuedFailure is OperationCanceledException or InvalidOperationException);
            handler.CompletePrerequisiteRead.TrySetResult();
            await handler.PrerequisiteResponseReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide" ||
                (request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")));
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task StopDuringUnresponsiveConnectionPut_DoesNotWaitOrSendLateMotion()
    {
        var handler = new TelescopeHandler { Connected = false, PauseConnectionPut = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.ConnectionPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await client.StopMotion().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompleteConnectionPut.Task.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
            handler.CompleteConnectionPut.TrySetResult();
            await handler.ConnectionPutResponseReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "atpark" || request.Endpoint == "pulseguide" ||
                (request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")));
        }
        finally
        {
            handler.CompleteConnectionPut.TrySetResult();
        }
    }

    [Fact]
    public async Task StopDuringUnresponsiveSecondAxisRead_StopsFirstWithoutLateSecondStart()
    {
        var handler = new TelescopeHandler { PauseAxisRates = 1, IgnoreRateCancellation = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.UpRight, 0.5, CancellationToken.None);
        try
        {
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.SelectMount(new TelescopeMount { Name = "other", DeviceNumber = 1 });
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion().WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompleteAxisRates.Task.IsCompleted);
            handler.CompleteAxisRates.TrySetResult();
            await handler.AxisRatesResponseReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
            AssertOriginalStops(handler);
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
        }
    }

    [Fact]
    public async Task StopAfterRejectedMoveAxisProbes_StillSendsStopCommands()
    {
        var handler = new TelescopeHandler { RejectStartNotImplemented = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")));
        await client.StopMotion();
        Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
    }

    [Fact]
    public async Task StopWaitsForSentMovementBeforeStoppingOriginalEndpoint()
    {
        var handler = new TelescopeHandler { PauseFirstMove = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.FirstMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.SelectMount(new TelescopeMount { Name = "other", DeviceNumber = 1 });
            var stop = client.StopMotion();
            Assert.False(stop.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew");
            handler.CompleteFirstMove.TrySetResult();
            await start.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
            AssertOriginalStops(handler);
        }
        finally
        {
            handler.CompleteFirstMove.TrySetResult();
        }
    }

    [Theory]
    [InlineData("replacement")]
    [InlineData("")]
    public async Task RediscoveredEndpointWithDifferentOrUnknownIdentity_IsNotSentStop(string replacementId)
    {
        var handler = new TelescopeHandler();
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        handler.DeviceUniqueId = replacementId;
        await client.DiscoverMountsAsync("localhost", 11111);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        handler.DeviceUniqueId = "mount-0";
        await client.DiscoverMountsAsync("localhost", 11111);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" ||
            (request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Down, 0.5, CancellationToken.None));
    }

    [Fact]
    public async Task StopWithoutOriginalUniqueId_IsBestEffortAndRemainsUnconfirmed()
    {
        var handler = new TelescopeHandler { DeviceUniqueId = "" };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        AssertOriginalStops(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Down, 0.5, CancellationToken.None));
    }

    [Fact]
    public async Task ReplacementObservedDuringStop_PreventsLaterStopCommandsAndRemainsUnconfirmed()
    {
        var handler = new TelescopeHandler { PauseAbort = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        var stop = client.StopMotion();
        try
        {
            await handler.AbortStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            handler.DeviceUniqueId = "replacement";
            await client.DiscoverMountsAsync("localhost", 11111);
            handler.CompleteAbort.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0"));
        }
        finally
        {
            handler.CompleteAbort.TrySetResult();
        }
    }

    [Theory]
    [InlineData("connected")]
    [InlineData("atpark")]
    public async Task CancellationWhileReadingPrerequisite_DoesNotWaitForResponse(string endpoint)
    {
        var handler = new TelescopeHandler { PauseRead = endpoint };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, cancellation.Token);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompletePrerequisiteRead.Task.IsCompleted);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide" || request.Body.Contains("Connected=true"));
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task NumberChangedBackDuringRateRead_RejectsStartAndDoesNotReuseStaleRates()
    {
        var handler = new TelescopeHandler { PauseAxisRates = 1, AxisRates = "[{\"Minimum\":0.1,\"Maximum\":0.2}]" };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            mount.DeviceNumber = 1;
            mount.DeviceNumber = 0;
            handler.CompleteAxisRates.TrySetResult();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis");
            handler.AxisRates = "[{\"Minimum\":1,\"Maximum\":2}]";
            await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
            await client.StopMotion();
            var movement = Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
            Assert.Contains("Rate=1", movement.Body.Split('&'));
            Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "axisrates"));
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
        }
    }

    [Theory]
    [InlineData("connected")]
    [InlineData("atpark")]
    public async Task CancellationWhileReadIgnoresCancellation_PreventsSideEffects(string endpoint)
    {
        var handler = new TelescopeHandler { PauseRead = endpoint, IgnorePrerequisiteCancellation = true, Connected = false };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, cancellation.Token);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            handler.CompletePrerequisiteRead.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
            if (endpoint == "connected")
                Assert.DoesNotContain(handler.Requests, request => request.Body.Contains("Connected=true"));
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellationAfterConnectionPut_WaitsForItsResponseBeforeReturning()
    {
        var handler = new TelescopeHandler { Connected = false, PauseConnectionPut = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, cancellation.Token);
        try
        {
            await handler.ConnectionPutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.False(handler.ConnectionPutToken.IsCancellationRequested);
            Assert.False(start.IsCompleted);
            handler.CompleteConnectionPut.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "atpark" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
        }
        finally
        {
            handler.CompleteConnectionPut.TrySetResult();
        }
    }

    [Theory]
    [InlineData(TelescopeDirection.Up, false)]
    [InlineData(TelescopeDirection.Up, true)]
    [InlineData(TelescopeDirection.UpRight, false)]
    [InlineData(TelescopeDirection.UpRight, true)]
    public async Task CancellationWhileReadingFirstAxisRates_DoesNotSendMovementOrRequireStop(TelescopeDirection direction, bool failRead)
    {
        var handler = new TelescopeHandler { PauseAxisRates = direction == TelescopeDirection.Up ? 1 : 0, FailAxisRates = failRead, IgnoreRateCancellation = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(direction, 0.5, cancellation.Token);
        try
        {
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            handler.CompleteAxisRates.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
            handler.FailAxisRates = false;
            await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
            await client.StopMotion();
            Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
        }
    }

    [Theory]
    [InlineData(TelescopeDirection.Up, 1)]
    [InlineData(TelescopeDirection.UpRight, 0)]
    [InlineData(TelescopeDirection.UpRight, 1)]
    public async Task Cancellation_AbortsRateReadBeforeServerResponds(TelescopeDirection direction, int blockedAxis)
    {
        var handler = new TelescopeHandler { PauseAxisRates = blockedAxis };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(direction, 0.5, cancellation.Token);
        try
        {
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompleteAxisRates.Task.IsCompleted);
            var starts = handler.Requests.Where(request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")).ToArray();
            if (blockedAxis == 1 && direction == TelescopeDirection.UpRight)
            {
                Assert.Single(starts);
                Assert.Contains("Axis=0", starts[0].Body.Split('&'));
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
                await client.StopMotion().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
            }
            else
            {
                Assert.Empty(starts);
            }
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellationWhileReadingSecondAxisRates_DoesNotStartSecondAxisAndCanStopFirst()
    {
        var handler = new TelescopeHandler { PauseAxisRates = 1, IgnoreRateCancellation = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();
        var start = client.StartMotion(TelescopeDirection.UpRight, 0.5, cancellation.Token);
        try
        {
            await handler.AxisRatesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            handler.CompleteAxisRates.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
            await client.StopMotion();
            var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
            Assert.Equal(3, moves.Length);
            Assert.Contains("Axis=0", moves[0].Body.Split('&'));
            Assert.Contains("Rate=0.5", moves[0].Body.Split('&'));
            Assert.All(moves.Skip(1), move => Assert.Contains("Rate=0", move.Body.Split('&')));
        }
        finally
        {
            handler.CompleteAxisRates.TrySetResult();
        }
    }

    [Fact]
    public async Task CancellationAfterFirstDiagonalAxis_DoesNotStartSecondAxisAndCanStopBoth()
    {
        var handler = new TelescopeHandler { PauseFirstMove = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        using var cancellation = new CancellationTokenSource();

        var start = client.StartMotion(TelescopeDirection.UpRight, 0.5, cancellation.Token);
        await handler.FirstMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        handler.CompleteFirstMove.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        await client.StopMotion();

        var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Equal(3, moves.Length);
        Assert.Contains("Axis=0", moves[0].Body);
        Assert.Contains("Rate=0.5", moves[0].Body);
        Assert.Contains("Axis=0", moves[1].Body);
        Assert.Contains("Rate=0", moves[1].Body);
        Assert.Contains("Axis=1", moves[2].Body);
        Assert.Contains("Rate=0", moves[2].Body);
    }

    [Fact]
    public async Task StartAndStopMotion_SendMovementThenStopForBothAxes()
    {
        var handler = new TelescopeHandler();
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();

        var requests = handler.Requests.ToArray();
        var moves = requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Equal(3, moves.Length);
        Assert.Contains("Axis=1", moves[0].Body);
        Assert.Contains("Rate=0.5", moves[0].Body);
        Assert.Contains("Axis=0", moves[1].Body);
        Assert.Contains("Rate=0", moves[1].Body);
        Assert.Contains("Axis=1", moves[2].Body);
        Assert.Contains("Rate=0", moves[2].Body);
        Assert.Single(requests, request => request.Endpoint == "abortslew");
    }

    [Fact]
    public async Task FailedInactiveAxisAndAbort_DoNotInvalidateSuccessfulActiveAxisStop()
    {
        var handler = new TelescopeHandler { RejectAxisZeroStop = true, RejectAbort = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        Assert.Contains(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Axis=1") && request.Body.Split('&').Contains("Rate=0"));
    }

    [Fact]
    public async Task UnknownMovementResponse_DoesNotTryAnotherAxisAndRequiresStopConfirmation()
    {
        var handler = new TelescopeHandler { LoseStartResponse = true, RejectAxisOneStop = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Down, 0.5, CancellationToken.None));
        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
        handler.RejectAxisOneStop = false;
        await client.StopMotion();
    }

    [Fact]
    public async Task MovementErrorOtherThanNotImplemented_DoesNotTryAnotherAxis()
    {
        var handler = new TelescopeHandler { RejectStartWithError = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis");
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide");
        await client.StopMotion();
    }

    [Fact]
    public async Task TargetInvocationError_SendsZeroRatesBeforePulseGuideFallback()
    {
        var handler = new TelescopeHandler { RejectMoveAxisWithInvocationError = true, CanPulseGuide = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await handler.PulseGuideStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var movement = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Equal(4, movement.Length);
        Assert.Contains("Axis=1", movement[0].Body.Split('&'));
        Assert.Contains("Rate=0.5", movement[0].Body.Split('&'));
        Assert.Contains("Axis=1", movement[1].Body.Split('&'));
        Assert.Contains("Rate=0", movement[1].Body.Split('&'));
        Assert.Contains("Axis=0", movement[2].Body.Split('&'));
        Assert.Contains("Rate=0.5", movement[2].Body.Split('&'));
        Assert.Contains("Axis=0", movement[3].Body.Split('&'));
        Assert.Contains("Rate=0", movement[3].Body.Split('&'));
        Assert.Contains(handler.Requests, request => request.Endpoint == "pulseguide");

        await client.StopMotion();
        Assert.Equal(4, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
    }

    [Fact]
    public async Task TargetInvocationError_RejectingZeroRatePreventsPulseGuideFallback()
    {
        var handler = new TelescopeHandler { RejectMoveAxisWithInvocationError = true, RejectAxisOneStop = true, CanPulseGuide = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0.5"));
        Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0"));
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide");

        handler.RejectAxisOneStop = false;
        await client.StopMotion();
    }

    [Fact]
    public async Task DiagonalStart_WhenRollbackFails_DoesNotTryFallbackUntilStopped()
    {
        var handler = new TelescopeHandler { RejectAxisOneStart = true, RejectAxisZeroStop = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.UpRight, 0.5, CancellationToken.None));
        var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Equal(3, moves.Length);
        Assert.Contains("Axis=0", moves[0].Body.Split('&'));
        Assert.Contains("Axis=1", moves[1].Body.Split('&'));
        Assert.Contains("Rate=0", moves[2].Body.Split('&'));
        Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "pulseguide");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
        handler.RejectAxisZeroStop = false;
        await client.StopMotion();
    }

    [Theory]
    [InlineData(TelescopeDirection.Up, 0.05, "Rate=0.1")]
    [InlineData(TelescopeDirection.Down, 0.5, "Rate=-0.2")]
    [InlineData(TelescopeDirection.Up, 1.0, "Rate=1")]
    [InlineData(TelescopeDirection.Down, 1.5, "Rate=-1.5")]
    [InlineData(TelescopeDirection.Up, 3.0, "Rate=2")]
    public async Task DisjointAxisRates_UseSupportedSpeedAndPreserveDirection(TelescopeDirection direction, double speed, string expected)
    {
        var handler = new TelescopeHandler { AxisRates = "[{\"Minimum\":1,\"Maximum\":2},{\"Minimum\":0.1,\"Maximum\":0.2}]" };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(direction, speed, CancellationToken.None);
        await client.StopMotion();
        var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Contains("Axis=1", moves[0].Body.Split('&'));
        Assert.Contains(expected, moves[0].Body.Split('&'));
        Assert.All(moves.Skip(1), move => Assert.Contains("Rate=0", move.Body.Split('&')));
        Assert.Single(handler.Requests, request => request.Endpoint == "axisrates");
    }

    [Fact]
    public async Task DiagonalMovement_UsesEachAxesOwnRanges()
    {
        var handler = new TelescopeHandler
        {
            AxisZeroRates = "[{\"Minimum\":0.1,\"Maximum\":0.2},{\"Minimum\":1,\"Maximum\":2}]",
            AxisRates = "[{\"Minimum\":0.3,\"Maximum\":0.6}]"
        };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.UpRight, 0.5, CancellationToken.None);
        await client.StopMotion();
        var moves = handler.Requests.Where(request => request.Endpoint == "moveaxis").ToArray();
        Assert.Contains("Axis=0", moves[0].Body.Split('&'));
        Assert.Contains("Rate=0.2", moves[0].Body.Split('&'));
        Assert.Contains("Axis=1", moves[1].Body.Split('&'));
        Assert.Contains("Rate=0.5", moves[1].Body.Split('&'));
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "axisrates"));
    }

    [Theory]
    [InlineData("selection", false)]
    [InlineData("selection", true)]
    [InlineData("number", false)]
    [InlineData("number", true)]
    [InlineData("server", false)]
    [InlineData("server", true)]
    public async Task ChangedTargetDuringPreflight_NeverStartsMotion(string change, bool changeBack)
    {
        var handler = new TelescopeHandler { PauseRead = "connected", Connected = false };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ChangeTargetAsync(client, mount, change, changeBack);
            handler.CompletePrerequisiteRead.TrySetResult();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide" || request.Body.Contains("Connected=true"));
            await client.StopMotion();
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("number")]
    [InlineData("server")]
    public async Task ChangedTargetAfterFirstDiagonalAxis_DoesNotStartSecondAndStopsOriginal(string change)
    {
        var handler = new TelescopeHandler { PauseFirstMove = true };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        var start = client.StartMotion(TelescopeDirection.UpRight, 0.5, CancellationToken.None);
        try
        {
            await handler.FirstMoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ChangeTargetAsync(client, mount, change, true);
            handler.CompleteFirstMove.TrySetResult();
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Single(handler.Requests, request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0"));
            if (change == "number")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
                Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" ||
                    (request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
                AssertOriginalStops(handler);
                Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
                Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
            }
            var requestCount = handler.Requests.Count;
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
            Assert.Equal(requestCount, handler.Requests.Count);
        }
        finally
        {
            handler.CompleteFirstMove.TrySetResult();
        }
    }

    [Fact]
    public async Task AmbiguousStart_StopAndRetryRemainOnOriginalEndpointAcrossChanges()
    {
        var handler = new TelescopeHandler { LoseStartResponse = true, RejectAxisOneStop = true, PauseAbort = true };
        using var http = new HttpClient(handler);
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
        await ChangeTargetAsync(client, mount, "server", false);
        var stop = client.StopMotion();
        try
        {
            await handler.AbortStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await ChangeTargetAsync(client, mount, "server", true);
            handler.CompleteAbort.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TimeSpan.FromSeconds(5)));
            handler.RejectAxisOneStop = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.StopMotion());
            AssertOriginalStops(handler);
            Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "abortslew"));
        }
        finally
        {
            handler.CompleteAbort.TrySetResult();
        }
    }

    private static async Task ChangeTargetAsync(AlpacaTelescopeClient client, TelescopeMount mount, string change, bool changeBack)
    {
        switch (change)
        {
            case "selection":
                client.SelectMount(new TelescopeMount { Name = "other", DeviceNumber = 1 });
                if (changeBack) client.SelectMount(mount);
                break;
            case "number":
                mount.DeviceNumber = 1;
                if (changeBack) mount.DeviceNumber = 0;
                break;
            case "server":
                var other = Assert.Single(await client.DiscoverMountsAsync("otherhost", 22222));
                client.SelectMount(other);
                if (changeBack)
                {
                    await client.DiscoverMountsAsync("localhost", 11111);
                    client.SelectMount(mount);
                }
                break;
        }
    }

    private static void AssertOriginalStops(TelescopeHandler handler)
    {
        var stops = handler.AddressRequests.Where(request => request.Uri.AbsolutePath.EndsWith("/abortslew") ||
            (request.Uri.AbsolutePath.EndsWith("/moveaxis") && request.Body.Split('&').Contains("Rate=0"))).ToArray();
        Assert.NotEmpty(stops);
        Assert.All(stops, request =>
        {
            Assert.Equal("localhost", request.Uri.Host);
            Assert.Equal(11111, request.Uri.Port);
            Assert.StartsWith("/api/v1/telescope/0/", request.Uri.AbsolutePath);
        });
    }

    [Theory]
    [InlineData("[{\"Minimum\":0.1}]")]
    [InlineData("[]")]
    [InlineData("[{\"Minimum\":0.1,\"Maximum\":0.2},{\"Minimum\":2,\"Maximum\":1}]")]
    public async Task FailedAxisRatesRead_IsRetriedOnNextStart(string initialRates)
    {
        var handler = new TelescopeHandler { AxisRates = initialRates };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        handler.AxisRates = "[{\"Minimum\":0.1,\"Maximum\":0.2},{\"Minimum\":1,\"Maximum\":2}]";
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        var starts = handler.Requests.Where(request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Contains("Rate=0.5", starts[0].Body.Split('&'));
        Assert.Contains("Rate=0.2", starts[1].Body.Split('&'));
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "axisrates"));
    }

    [Fact]
    public async Task AxisRatesTimeout_UsesRequestedRateAndRetriesOnNextStart()
    {
        var handler = new TelescopeHandler { TimeoutAxisRates = true, AxisRates = "[{\"Minimum\":0.1,\"Maximum\":0.2}]" };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        handler.TimeoutAxisRates = false;
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();

        var starts = handler.Requests.Where(request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Contains("Rate=0.5", starts[0].Body.Split('&'));
        Assert.Contains("Rate=0.2", starts[1].Body.Split('&'));
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "axisrates"));
    }

    [Fact]
    public async Task ReselectMount_ClearsCachedRanges()
    {
        var handler = new TelescopeHandler { AxisRates = "[{\"Minimum\":0.1,\"Maximum\":0.2}]" };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        handler.AxisRates = "[{\"Minimum\":1,\"Maximum\":2}]";
        client.SelectMount(new TelescopeMount { Name = "replacement", DeviceNumber = 1, UniqueId = "mount-1" });
        await client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        await client.StopMotion();
        var starts = handler.Requests.Where(request => request.Endpoint == "moveaxis" && !request.Body.Split('&').Contains("Rate=0")).ToArray();
        Assert.Equal(2, starts.Length);
        Assert.Contains("Rate=0.2", starts[0].Body.Split('&'));
        Assert.Contains("Rate=1", starts[1].Body.Split('&'));
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "axisrates"));
    }

    [Fact]
    public async Task StopDuringBlockedPreflight_DoesNotStopForeignMotion()
    {
        var handler = new TelescopeHandler { PauseRead = "connected", IgnorePrerequisiteCancellation = true, ForeignMotionActive = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        var start = client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None);
        try
        {
            await handler.PrerequisiteReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await client.StopMotion().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => start.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(handler.CompletePrerequisiteRead.Task.IsCompleted);
            Assert.True(handler.ForeignMotionActive);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");

            handler.CompletePrerequisiteRead.TrySetResult();
            await handler.PrerequisiteResponseReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.StartMotion(TelescopeDirection.Up, 0.5, CancellationToken.None));
            await client.StopMotion();
            Assert.True(handler.ForeignMotionActive);
            Assert.DoesNotContain(handler.Requests, request => request.Endpoint == "abortslew" || request.Endpoint == "moveaxis" || request.Endpoint == "pulseguide");
        }
        finally
        {
            handler.CompletePrerequisiteRead.TrySetResult();
        }
    }

    [Fact]
    public async Task ExplicitStopWithoutPriorStart_StillSendsStopCommands()
    {
        var handler = new TelescopeHandler { ForeignMotionActive = true };
        using var http = new HttpClient(handler);
        var client = await SelectMountAsync(http);
        await client.StopMotion();
        Assert.False(handler.ForeignMotionActive);
        Assert.Single(handler.Requests, request => request.Endpoint == "abortslew");
        Assert.Equal(2, handler.Requests.Count(request => request.Endpoint == "moveaxis" && request.Body.Split('&').Contains("Rate=0")));
        AssertOriginalStops(handler);
    }

    private static async Task<AlpacaTelescopeClient> SelectMountAsync(HttpClient http)
    {
        var client = new AlpacaTelescopeClient(http);
        var mount = Assert.Single(await client.DiscoverMountsAsync("localhost", 11111));
        client.SelectMount(mount);
        return client;
    }

    private sealed class TelescopeHandler : HttpMessageHandler
    {
        private int foreignMotionActive;
        public bool ForeignMotionActive
        {
            get => Volatile.Read(ref foreignMotionActive) != 0;
            set => Volatile.Write(ref foreignMotionActive, value ? 1 : 0);
        }
        public string? PauseRead { get; init; }
        public bool IgnorePrerequisiteCancellation { get; init; }
        public bool Connected { get; init; } = true;
        public bool PauseConnectionPut { get; init; }
        public bool PauseFirstMove { get; init; }
        public bool PauseAbort { get; init; }
        public int? PauseAxisRates { get; init; }
        public bool FailAxisRates { get; set; }
        public bool TimeoutAxisRates { get; set; }
        public bool IgnoreRateCancellation { get; init; }
        public bool RejectAxisZeroStop { get; set; }
        public bool RejectAxisOneStop { get; set; }
        public bool RejectAxisOneStart { get; init; }
        public bool RejectAbort { get; init; }
        public bool LoseStartResponse { get; init; }
        public bool RejectStartWithError { get; init; }
        public bool RejectStartNotImplemented { get; init; }
        public bool RejectMoveAxisWithInvocationError { get; init; }
        public bool CanPulseGuide { get; init; }
        public string DeviceUniqueId { get; set; } = "mount-0";
        public string AxisRates { get; set; } = "[{\"Minimum\":0.1,\"Maximum\":2.0}]";
        public string? AxisZeroRates { get; init; }
        public TaskCompletionSource PrerequisiteReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompletePrerequisiteRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PrerequisiteResponseReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ConnectionPutStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteConnectionPut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ConnectionPutResponseReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ConnectionPutToken { get; private set; }
        public TaskCompletionSource FirstMoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteFirstMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AxisRatesStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteAxisRates { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AxisRatesResponseReleased { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PulseGuideStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AbortStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CompleteAbort { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(string Endpoint, string Body)> Requests { get; } = new();
        public ConcurrentQueue<(Uri Uri, string Body)> AddressRequests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var endpoint = request.RequestUri!.Segments[^1];
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((endpoint, body));
            AddressRequests.Enqueue((request.RequestUri, body));
            var parameters = body.Split('&');
            if (endpoint == "abortslew" || (endpoint == "moveaxis" && parameters.Contains("Rate=0")))
                ForeignMotionActive = false;
            if (endpoint == "abortslew" && PauseAbort && AbortStarted.TrySetResult())
                await CompleteAbort.Task.WaitAsync(cancellationToken);
            if (endpoint == "moveaxis" && LoseStartResponse && !parameters.Contains("Rate=0"))
                throw new HttpRequestException("Movement response unavailable");
            if (endpoint == "moveaxis" && RejectMoveAxisWithInvocationError && !parameters.Contains("Rate=0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":-2146233069,\"ErrorMessage\":\"Exception has been thrown by the target of an invocation.\"}", Encoding.UTF8, "application/json") };
            if (endpoint == "moveaxis" && RejectStartWithError && !parameters.Contains("Rate=0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1025}", Encoding.UTF8, "application/json") };
            if (endpoint == "moveaxis" && RejectStartNotImplemented && !parameters.Contains("Rate=0"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024}", Encoding.UTF8, "application/json") };
            if ((endpoint == "abortslew" && RejectAbort) ||
                (endpoint == "moveaxis" && RejectAxisOneStart && parameters.Contains("Axis=1") && !parameters.Contains("Rate=0")) ||
                (endpoint == "moveaxis" && parameters.Contains("Rate=0") &&
                 ((parameters.Contains("Axis=0") && RejectAxisZeroStop) || (parameters.Contains("Axis=1") && RejectAxisOneStop))))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ErrorNumber\":1024}", Encoding.UTF8, "application/json") };
            if (request.Method == HttpMethod.Get && endpoint == PauseRead)
            {
                PrerequisiteReadStarted.TrySetResult();
                if (IgnorePrerequisiteCancellation) await CompletePrerequisiteRead.Task;
                else await CompletePrerequisiteRead.Task.WaitAsync(cancellationToken);
            }
            if (request.Method == HttpMethod.Put && endpoint == "connected" && PauseConnectionPut)
            {
                ConnectionPutToken = cancellationToken;
                ConnectionPutStarted.TrySetResult();
                await CompleteConnectionPut.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "moveaxis" && PauseFirstMove && FirstMoveStarted.TrySetResult())
            {
                await CompleteFirstMove.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "axisrates" && PauseAxisRates is int axis &&
                request.RequestUri.Query.Contains($"Axis={axis}", StringComparison.Ordinal))
            {
                AxisRatesStarted.TrySetResult();
                if (IgnoreRateCancellation) await CompleteAxisRates.Task;
                else await CompleteAxisRates.Task.WaitAsync(cancellationToken);
            }
            if (endpoint == "axisrates" && FailAxisRates)
                throw new HttpRequestException("Rate discovery failed");
            if (endpoint == "axisrates" && TimeoutAxisRates)
                throw new TaskCanceledException("Rate discovery timed out");
            if (endpoint == "pulseguide")
                PulseGuideStarted.TrySetResult();

            var json = endpoint switch
            {
                "configureddevices" => $"{{\"Value\":[{{\"DeviceType\":\"Telescope\",\"DeviceName\":\"Test mount\",\"DeviceNumber\":0,\"UniqueID\":\"{DeviceUniqueId}\"}}],\"ErrorNumber\":0}}",
                "connected" => $"{{\"Value\":{(Connected ? "true" : "false")},\"ErrorNumber\":0}}",
                "atpark" => "{\"Value\":false,\"ErrorNumber\":0}",
                "slewing" => $"{{\"Value\":{(ForeignMotionActive ? "true" : "false")},\"ErrorNumber\":0}}",
                "canpulseguide" => $"{{\"Value\":{(CanPulseGuide ? "true" : "false")},\"ErrorNumber\":0}}",
                "ispulseguiding" => "{\"Value\":false,\"ErrorNumber\":0}",
                "axisrates" => $"{{\"Value\":{(request.RequestUri.Query.Contains("Axis=0", StringComparison.Ordinal) ? AxisZeroRates ?? AxisRates : AxisRates)},\"ErrorNumber\":0}}",
                _ => "{\"ErrorNumber\":0}"
            };
            if (request.Method == HttpMethod.Get && endpoint == PauseRead) PrerequisiteResponseReleased.TrySetResult();
            if (request.Method == HttpMethod.Put && endpoint == "connected" && PauseConnectionPut) ConnectionPutResponseReleased.TrySetResult();
            if (endpoint == "axisrates" && PauseAxisRates is not null) AxisRatesResponseReleased.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
