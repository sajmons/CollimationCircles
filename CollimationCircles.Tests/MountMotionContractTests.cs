using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class MountMotionContractTests
{
    [Fact]
    public void Request_PreservesBothDirectionsAndOpaqueRate()
    {
        var request = new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.West, "rate-A", 4);
        Assert.Equal(MountNorthSouthDirection.North, request.NorthSouth);
        Assert.Equal(MountEastWestDirection.West, request.EastWest);
        Assert.Equal("rate-A", request.RateId);
        Assert.Equal(4, request.RateRevision);
        Assert.NotEqual(request, new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.West, "rate-a", 4));
        Assert.NotEqual(request, new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.West, "rate-A", 5));
    }

    [Fact]
    public void Request_RejectsMissingDirectionRateAndInvalidValues()
    {
        Assert.Throws<ArgumentException>(() => new MountMotionRequest(MountNorthSouthDirection.None, MountEastWestDirection.None, "rate", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MountMotionRequest((MountNorthSouthDirection)99, MountEastWestDirection.West, "rate", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MountMotionRequest(MountNorthSouthDirection.North, (MountEastWestDirection)99, "rate", 1));
        Assert.Throws<ArgumentException>(() => new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, " ", 1));
        Assert.Throws<ArgumentNullException>(() => new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, null!, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MountMotionRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, "rate", 0));
    }

    [Fact]
    public void RateCatalog_PreservesOpaqueChoicesAndSnapshotRevision()
    {
        var identity = new DeviceIdentity(new ConnectionIdentity("alpaca", "local"), "telescope:0");
        var catalog = new MountMotionRateCatalog(identity, 7,
        [
            new MountMotionRate("rate-low", "Low"),
            new MountMotionRate("Rate-low", "High")
        ]);

        Assert.Same(identity, catalog.Identity);
        Assert.Equal(7, catalog.Revision);
        Assert.Collection(catalog.Rates,
            rate => { Assert.Equal("rate-low", rate.Id); Assert.Equal("Low", rate.DisplayName); },
            rate => { Assert.Equal("Rate-low", rate.Id); Assert.Equal("High", rate.DisplayName); });
        Assert.Throws<NotSupportedException>(() => ((System.Collections.Generic.IList<MountMotionRate>)catalog.Rates)[0] = new MountMotionRate("other", "Other"));
    }

    [Fact]
    public void RateCatalog_RejectsInvalidRevisionAndDuplicateIds()
    {
        var identity = new DeviceIdentity(new ConnectionIdentity("alpaca", "local"), "telescope:0");
        Assert.Throws<ArgumentOutOfRangeException>(() => new MountMotionRateCatalog(identity, 0, []));
        Assert.Throws<ArgumentException>(() => new MountMotionRateCatalog(identity, 1, [null!]));
        Assert.Throws<ArgumentException>(() => new MountMotionRateCatalog(identity, 1,
        [new MountMotionRate("same", "First"), new MountMotionRate("same", "Second")]));
        Assert.Throws<ArgumentException>(() => new MountMotionRate(" ", "Empty ID"));
        Assert.Throws<ArgumentException>(() => new MountMotionRate("valid", " "));
    }

    [Fact]
    public void RateCatalog_CreatesRevisionBoundRequestsAndRejectsStaleChoices()
    {
        var identity = new DeviceIdentity(new ConnectionIdentity("alpaca", "local"), "telescope:0");
        var catalog = new MountMotionRateCatalog(identity, 8, [new MountMotionRate("rate-1", "Low")]);

        var request = catalog.CreateRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, "rate-1");
        var refreshedCatalog = new MountMotionRateCatalog(identity, 9, [new MountMotionRate("rate-2", "High")]);

        Assert.Equal(8, request.RateRevision);
        Assert.Equal("rate-1", request.RateId);
        Assert.Equal(9, refreshedCatalog.Revision);
        Assert.Throws<ArgumentException>(() => catalog.CreateRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, "RATE-1"));
        Assert.Throws<ArgumentException>(() => catalog.CreateRequest(MountNorthSouthDirection.North, MountEastWestDirection.None, "removed-rate"));
    }

    [Theory]
    [InlineData((int)MountManualMotionObservation.Stopped, (int)MountStopOutcome.Confirmed)]
    [InlineData((int)MountManualMotionObservation.Moving, (int)MountStopOutcome.Unconfirmed)]
    [InlineData((int)MountManualMotionObservation.Unknown, (int)MountStopOutcome.Unconfirmed)]
    public async Task AcceptedStop_RequiresPostRequestObservation(int observation, int expected)
    {
        var mount = new FakeMount { Observation = (MountManualMotionObservation)observation };
        var result = await MountStopCoordinator.StopAsync(mount, CancellationToken.None);
        Assert.Equal((MountStopOutcome)expected, result);
        Assert.Equal(new[] { "stop", "observe" }, mount.Calls);
    }

    [Fact]
    public async Task AcceptedStop_DoesNotCompleteBeforeObservation()
    {
        var mount = new FakeMount { ObservationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var stopping = MountStopCoordinator.StopAsync(mount, CancellationToken.None);
        await mount.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stopping.IsCompleted);
        Assert.Equal(new[] { "stop", "observe" }, mount.Calls);
        mount.ObservationCompletion.SetResult(MountManualMotionObservation.Stopped);
        Assert.Equal(MountStopOutcome.Confirmed, await stopping.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData((int)DeviceCommandDispatch.NotSent, (int)MountStopOutcome.NotSent)]
    [InlineData((int)DeviceCommandDispatch.Rejected, (int)MountStopOutcome.Rejected)]
    [InlineData((int)DeviceCommandDispatch.Indeterminate, (int)MountStopOutcome.Unconfirmed)]
    public async Task OtherDispatchResults_NeverConfirmStop(int dispatch, int expected)
    {
        var mount = new FakeMount { Dispatch = (DeviceCommandDispatch)dispatch };
        Assert.Equal((MountStopOutcome)expected, await MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        Assert.Equal(new[] { "stop" }, mount.Calls);
    }

    [Fact]
    public async Task CancellationBeforeDispatch_IsNotSent()
    {
        var mount = new FakeMount();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal(MountStopOutcome.NotSent, await MountStopCoordinator.StopAsync(mount, cancellation.Token));
        Assert.Empty(mount.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringStopOrObservation_IsUnconfirmed(bool duringObservation)
    {
        var mount = new FakeMount { PauseStop = !duringObservation, PauseObservation = duringObservation };
        using var cancellation = new CancellationTokenSource();
        var stopping = MountStopCoordinator.StopAsync(mount, cancellation.Token);
        await mount.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stopping.IsCompleted);
        cancellation.Cancel();
        Assert.Equal(MountStopOutcome.Unconfirmed, await stopping.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(duringObservation ? new[] { "stop", "observe" } : new[] { "stop" }, mount.Calls);
    }

    [Fact]
    public async Task InvalidProviderValuesAndUnexpectedErrors_AreNotSuccess()
    {
        var mount = new FakeMount { Dispatch = (DeviceCommandDispatch)99 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        mount.Dispatch = DeviceCommandDispatch.Accepted;
        mount.Observation = (MountManualMotionObservation)99;
        await Assert.ThrowsAsync<InvalidOperationException>(() => MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        mount.Failure = new InvalidOperationException("transport failure");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        Assert.Equal("transport failure", error.Message);
    }

    [Fact]
    public async Task UnconfirmedStop_CanBeRetried()
    {
        var mount = new FakeMount { Observation = MountManualMotionObservation.Moving };
        Assert.Equal(MountStopOutcome.Unconfirmed, await MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        mount.Observation = MountManualMotionObservation.Stopped;
        Assert.Equal(MountStopOutcome.Confirmed, await MountStopCoordinator.StopAsync(mount, CancellationToken.None));
        Assert.Equal(new[] { "stop", "observe", "stop", "observe" }, mount.Calls);
    }

    private sealed class FakeMount : IMountMotionCommands
    {
        public DeviceIdentity Identity { get; } = new(new ConnectionIdentity("provider", "connection"), "mount");
        public DeviceCommandDispatch Dispatch { get; set; } = DeviceCommandDispatch.Accepted;
        public MountManualMotionObservation Observation { get; set; } = MountManualMotionObservation.Stopped;
        public bool PauseStop { get; init; }
        public bool PauseObservation { get; init; }
        public Exception? Failure { get; set; }
        public TaskCompletionSource<MountManualMotionObservation>? ObservationCompletion { get; init; }
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<MountMotionRateCatalog> GetMotionRatesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new MountMotionRateCatalog(Identity, 1, [new MountMotionRate("default", "Default")]));

        public Task<DeviceCommandDispatch> RequestStartAsync(MountMotionRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public async Task<DeviceCommandDispatch> RequestStopAsync(CancellationToken cancellationToken)
        {
            Calls.Add("stop");
            if (Failure is not null) throw Failure;
            if (PauseStop)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Dispatch;
        }

        public async Task<MountManualMotionObservation> ObserveManualMotionAsync(CancellationToken cancellationToken)
        {
            Calls.Add("observe");
            if (ObservationCompletion is { } completion)
            {
                Started.TrySetResult();
                return await completion.Task.WaitAsync(cancellationToken);
            }
            if (PauseObservation)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Observation;
        }
    }
}
