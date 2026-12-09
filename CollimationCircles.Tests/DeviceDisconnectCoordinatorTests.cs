using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class DeviceDisconnectCoordinatorTests
{
    [Theory]
    [InlineData((int)DeviceConnectionState.Disconnected, (int)DeviceDisconnectOutcome.Confirmed)]
    [InlineData((int)DeviceConnectionState.Connected, (int)DeviceDisconnectOutcome.Unconfirmed)]
    [InlineData((int)DeviceConnectionState.Unknown, (int)DeviceDisconnectOutcome.Unconfirmed)]
    public async Task AcceptedRequest_RequiresFreshDisconnectedObservation(int observed, int expected)
    {
        var device = new FakeDevice { Observation = (DeviceConnectionState)observed };
        var result = await DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None);
        Assert.Equal((DeviceDisconnectOutcome)expected, result);
        Assert.Equal(new[] { "request", "observe" }, device.Calls);
    }

    [Theory]
    [InlineData((int)DeviceCommandDispatch.NotSent, (int)DeviceDisconnectOutcome.NotSent)]
    [InlineData((int)DeviceCommandDispatch.Rejected, (int)DeviceDisconnectOutcome.Rejected)]
    [InlineData((int)DeviceCommandDispatch.Indeterminate, (int)DeviceDisconnectOutcome.Unconfirmed)]
    public async Task UnacceptedOrUncertainRequest_DoesNotReportConfirmed(int dispatch, int expected)
    {
        var device = new FakeDevice { Dispatch = (DeviceCommandDispatch)dispatch, Observation = DeviceConnectionState.Disconnected };
        var result = await DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None);
        Assert.Equal((DeviceDisconnectOutcome)expected, result);
        Assert.Equal(new[] { "request" }, device.Calls);
    }

    [Fact]
    public async Task CancelledBeforeRequest_NeverCallsDevice()
    {
        var device = new FakeDevice();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal(DeviceDisconnectOutcome.NotSent, await DeviceDisconnectCoordinator.DisconnectAsync(device, cancellation.Token));
        Assert.Empty(device.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWhileRequestOrObservationInFlight_IsUnconfirmed(bool duringObservation)
    {
        var device = new FakeDevice { PauseRequest = !duringObservation, PauseObservation = duringObservation };
        using var cancellation = new CancellationTokenSource();
        var disconnect = DeviceDisconnectCoordinator.DisconnectAsync(device, cancellation.Token);
        await device.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(disconnect.IsCompleted);
        cancellation.Cancel();
        Assert.Equal(DeviceDisconnectOutcome.Unconfirmed, await disconnect.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(duringObservation ? new[] { "request", "observe" } : new[] { "request" }, device.Calls);
    }

    [Fact]
    public async Task UnexpectedFailure_IsPropagatedAndNotReportedAsSuccess()
    {
        var device = new FakeDevice { Failure = new InvalidOperationException("transport failure") };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None));
        Assert.Equal("transport failure", error.Message);
        Assert.Equal(new[] { "request" }, device.Calls);
    }

    [Fact]
    public async Task InvalidProviderOutcomes_AreExplicitErrors()
    {
        var device = new FakeDevice { Dispatch = (DeviceCommandDispatch)99 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None));
        device.Dispatch = DeviceCommandDispatch.Accepted;
        device.Observation = (DeviceConnectionState)99;
        await Assert.ThrowsAsync<InvalidOperationException>(() => DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None));
    }

    [Fact]
    public async Task UnconfirmedOutcome_CanBeRetriedAgainstSameDevice()
    {
        var device = new FakeDevice { Dispatch = DeviceCommandDispatch.Indeterminate };
        var identity = device.Identity;
        Assert.Equal(DeviceDisconnectOutcome.Unconfirmed, await DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None));
        device.Dispatch = DeviceCommandDispatch.Accepted;
        Assert.Equal(DeviceDisconnectOutcome.Confirmed, await DeviceDisconnectCoordinator.DisconnectAsync(device, CancellationToken.None));
        Assert.Equal(identity, device.Identity);
        Assert.Equal(new[] { "request", "request", "observe" }, device.Calls);
    }

    private sealed class FakeDevice : IDeviceConnectionCommands
    {
        public DeviceIdentity Identity { get; } = new(new ConnectionIdentity("provider", "connection"), "device");
        public DeviceCommandDispatch Dispatch { get; set; } = DeviceCommandDispatch.Accepted;
        public DeviceConnectionState Observation { get; set; } = DeviceConnectionState.Disconnected;
        public bool PauseRequest { get; init; }
        public bool PauseObservation { get; init; }
        public Exception? Failure { get; init; }
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<DeviceCommandDispatch> RequestDisconnectAsync(CancellationToken cancellationToken)
        {
            Calls.Add("request");
            if (Failure is not null) throw Failure;
            if (PauseRequest)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Dispatch;
        }

        public async Task<DeviceConnectionState> ObserveConnectionAsync(CancellationToken cancellationToken)
        {
            Calls.Add("observe");
            if (PauseObservation)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return Observation;
        }
    }
}
