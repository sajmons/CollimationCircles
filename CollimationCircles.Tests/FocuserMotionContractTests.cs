using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class FocuserMotionContractTests
{
    [Fact]
    public void Limits_DistinguishUnknownAndKnownInclusiveBounds()
    {
        var limits = new FocuserMotionLimits(10, 100, 25);
        Assert.False(limits.IsWithinKnownPositionLimits(9));
        Assert.True(limits.IsWithinKnownPositionLimits(10));
        Assert.True(limits.IsWithinKnownPositionLimits(100));
        Assert.False(limits.IsWithinKnownPositionLimits(101));
        Assert.False(limits.IsWithinKnownRelativeLimit(0));
        Assert.True(limits.IsWithinKnownRelativeLimit(25));
        Assert.False(limits.IsWithinKnownRelativeLimit(26));
        var unknown = new FocuserMotionLimits(null, null, null);
        Assert.Null(unknown.MinimumPosition);
        Assert.Null(unknown.MaximumPosition);
        Assert.Null(unknown.MaximumRelativeSteps);
        Assert.True(unknown.IsWithinKnownPositionLimits(long.MinValue));
        Assert.True(unknown.IsWithinKnownRelativeLimit(long.MaxValue));
        Assert.Throws<ArgumentException>(() => new FocuserMotionLimits(10, 9, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocuserMotionLimits(null, null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocuserMotionLimits(null, null, -1));
    }

    [Fact]
    public void Request_DistinguishesAbsolutePositionFromRelativeDirectionAndSteps()
    {
        var absolute = new FocuserMoveRequest.Absolute(10);
        var relative = new FocuserMoveRequest.Relative(FocuserDirection.Inward, 10);
        Assert.Equal(10, absolute.Position);
        Assert.Equal(FocuserDirection.Inward, relative.Direction);
        Assert.Equal(10, relative.Steps);
        Assert.NotEqual((FocuserMoveRequest)absolute, relative);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocuserMoveRequest.Relative((FocuserDirection)99, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocuserMoveRequest.Relative(FocuserDirection.Outward, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocuserMoveRequest.Relative(FocuserDirection.Inward, long.MinValue));
    }

    [Theory]
    [InlineData((int)FocuserMotionObservation.Stopped, (int)FocuserHaltOutcome.Confirmed)]
    [InlineData((int)FocuserMotionObservation.Moving, (int)FocuserHaltOutcome.Unconfirmed)]
    [InlineData((int)FocuserMotionObservation.Unknown, (int)FocuserHaltOutcome.Unconfirmed)]
    public async Task AcceptedHalt_RequiresFreshStoppedObservation(int observation, int expected)
    {
        var focuser = new FakeFocuser { Observation = (FocuserMotionObservation)observation };
        Assert.Equal((FocuserHaltOutcome)expected, await FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        Assert.Equal(new[] { "halt", "observe" }, focuser.Calls);
    }

    [Theory]
    [InlineData((int)DeviceCommandDispatch.NotSent, (int)FocuserHaltOutcome.NotSent)]
    [InlineData((int)DeviceCommandDispatch.Rejected, (int)FocuserHaltOutcome.Rejected)]
    [InlineData((int)DeviceCommandDispatch.Indeterminate, (int)FocuserHaltOutcome.Unconfirmed)]
    public async Task OtherDispatchResults_DoNotConfirmHalt(int dispatch, int expected)
    {
        var focuser = new FakeFocuser { Dispatch = (DeviceCommandDispatch)dispatch };
        Assert.Equal((FocuserHaltOutcome)expected, await FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        Assert.Equal(new[] { "halt" }, focuser.Calls);
    }

    [Fact]
    public async Task AcceptedHalt_WaitsForObservationAndSupportsRetry()
    {
        var focuser = new FakeFocuser { PendingObservation = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var halt = FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None);
        Assert.False(halt.IsCompleted);
        Assert.Equal(new[] { "halt", "observe" }, focuser.Calls);
        focuser.PendingObservation.SetResult(FocuserMotionObservation.Unknown);
        Assert.Equal(FocuserHaltOutcome.Unconfirmed, await halt);
        focuser.PendingObservation = null;
        focuser.Observation = FocuserMotionObservation.Stopped;
        Assert.Equal(FocuserHaltOutcome.Confirmed, await FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        Assert.Equal(new[] { "halt", "observe", "halt", "observe" }, focuser.Calls);
    }

    [Fact]
    public async Task CancelledBeforeDispatch_IsNotSent()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var focuser = new FakeFocuser();
        Assert.Equal(FocuserHaltOutcome.NotSent, await FocuserHaltCoordinator.HaltAsync(focuser, cancellation.Token));
        Assert.Empty(focuser.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDuringHaltOrObservation_IsUnconfirmed(bool duringObservation)
    {
        var focuser = new FakeFocuser { PauseHalt = !duringObservation, PauseObservation = duringObservation };
        using var cancellation = new CancellationTokenSource();
        var halt = FocuserHaltCoordinator.HaltAsync(focuser, cancellation.Token);
        await focuser.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(halt.IsCompleted);
        cancellation.Cancel();
        Assert.Equal(FocuserHaltOutcome.Unconfirmed, await halt.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(duringObservation ? new[] { "halt", "observe" } : new[] { "halt" }, focuser.Calls);
    }

    [Fact]
    public async Task ErrorsAndInvalidObservations_ArePropagated()
    {
        var focuser = new FakeFocuser { Dispatch = (DeviceCommandDispatch)99 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        focuser.Dispatch = DeviceCommandDispatch.Accepted;
        focuser.Observation = (FocuserMotionObservation)99;
        await Assert.ThrowsAsync<InvalidOperationException>(() => FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        focuser.Failure = new InvalidOperationException("transport failure");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FocuserHaltCoordinator.HaltAsync(focuser, CancellationToken.None));
        Assert.Equal("transport failure", error.Message);
    }

    private sealed class FakeFocuser : IFocuserMotionCommands
    {
        public DeviceIdentity Identity { get; } = new(new ConnectionIdentity("provider", "connection"), "focuser");
        public DeviceCommandDispatch Dispatch { get; set; } = DeviceCommandDispatch.Accepted;
        public FocuserMotionObservation Observation { get; set; } = FocuserMotionObservation.Stopped;
        public bool PauseHalt { get; init; }
        public bool PauseObservation { get; init; }
        public Exception? Failure { get; set; }
        public TaskCompletionSource<FocuserMotionObservation>? PendingObservation { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Calls { get; } = [];
        public Task<DeviceCommandDispatch> RequestMoveAsync(FocuserMoveRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<FocuserMotionObservation> ObserveQuiescenceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public async Task<DeviceCommandDispatch> RequestHaltAsync(CancellationToken cancellationToken)
        {
            Calls.Add("halt");
            if (Failure is not null) throw Failure;
            if (PauseHalt)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Dispatch;
        }
        public async Task<FocuserMotionObservation> ObserveMotionAsync(CancellationToken cancellationToken)
        {
            Calls.Add("observe");
            if (PauseObservation)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return PendingObservation is { } pending ? await pending.Task.WaitAsync(cancellationToken) : Observation;
        }
    }
}
