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
        Camera a = new(), b = new(), c = new();
        var tasks = new[]
        {
            service.Play(a), service.Stop(a), service.Play(b), service.Stop(b), service.Play(c)
        };
        Assert.All(tasks, t => Assert.False(t.IsCompleted));
        control.StartBlock.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(new[] { a, b }, control.StoppedCameras);
        Assert.Equal(new[] { a, c }, control.StartedCameras); // a was already starting; b was invalidated before its turn
        Assert.True(service.IsPlaying);
        await service.Stop(c);
        Assert.Equal(new[] { a, b, c }, control.StoppedCameras);
    }

    [Fact]
    public async Task FailedStop_BlocksNextStartAndRetryStopsOriginalCameraFirst()
    {
        var control = new FrameLifecycleTests.FakeControl();
        var service = new CameraService(control);
        Camera a = new(), b = new();
        await service.Play(a);

        control.FailStop = true;
        var failing = service.Stop(a);
        var next = service.Play(b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        await next;

        Assert.Equal(new[] { a }, control.StartedCameras);
        Assert.False(service.IsPlaying);

        control.FailStop = false;
        await service.Stop(b);
        Assert.Equal(new[] { a, a, b }, control.StoppedCameras);

        await service.Play(b);
        Assert.Equal(new[] { a, b }, control.StartedCameras);
        Assert.True(service.IsPlaying);
        await service.Stop(b);
    }

    [Fact]
    public async Task Retry_WhenNextStopFails_RetainsTheNewFailedCamera()
    {
        var control = new FrameLifecycleTests.FakeControl();
        var service = new CameraService(control);
        Camera a = new(), b = new(), c = new();
        await service.Play(a);
        control.FailStopCamera = a;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(a));
        control.FailStopCamera = b;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(b));
        control.FailStopCamera = null;
        await service.Stop(c);
        Assert.Equal(new[] { a, a, b, b, c }, control.StoppedCameras);
    }
}
