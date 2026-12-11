using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;

namespace CollimationCircles.Tests;

public class CameraQueueOrderTests
{
    public CameraQueueOrderTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public async Task ManySequentialOperations_RunStrictlyInCallOrder()
    {
        var control = new FrameLifecycleTests.FakeControl { StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = new CameraService(control);
        Camera a = Source(1), b = Source(2), c = Source(3);
        var tasks = new[]
        {
            service.Play(a), service.Stop(a), service.Play(b), service.Stop(b), service.Play(c)
        };
        Assert.All(tasks, t => Assert.False(t.IsCompleted));
        control.StartBlock.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(Sources(a), control.Stopped);
        Assert.Equal(Sources(a, c), control.Started); // a was already starting; b was invalidated before its turn
        Assert.True(service.IsPlaying);
        await service.Stop(c);
        Assert.Equal(Sources(a, c), control.Stopped);
    }

    [Fact]
    public async Task FailedStop_BlocksNextStartAndTheRetryStopsTheSameSessionFirst()
    {
        var control = new FrameLifecycleTests.FakeControl();
        var service = new CameraService(control);
        Camera a = Source(1), b = Source(2);
        await service.Play(a);

        control.FailStop = true;
        var failing = service.Stop(a);
        var next = service.Play(b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        await next;

        Assert.Equal(Sources(a), control.Started);
        Assert.False(service.IsPlaying);

        control.FailStop = false;
        await service.Stop(b);
        Assert.Equal(Sources(a, a), control.Stopped);

        await service.Play(b);
        Assert.Equal(Sources(a, b), control.Started);
        Assert.True(service.IsPlaying);
        await service.Stop(b);
    }

    [Fact]
    public async Task RepeatedStopFailure_KeepsRetryingTheSameSessionUntilItIsConfirmed()
    {
        var control = new FrameLifecycleTests.FakeControl();
        var service = new CameraService(control);
        Camera a = Source(1), b = Source(2);
        await service.Play(a);
        control.FailStop = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(a));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(b));
        control.FailStop = false;
        await service.Stop(b);
        Assert.Equal(Sources(a, a, a), control.Stopped);
    }

    private static Camera Source(int number) => FrameLifecycleTests.FakeControl.NewCamera(number);

    private static ImageSourceIdentity[] Sources(params Camera[] cameras) =>
        [.. cameras.Select(FrameLifecycleTests.FakeControl.SourceOf)];
}
