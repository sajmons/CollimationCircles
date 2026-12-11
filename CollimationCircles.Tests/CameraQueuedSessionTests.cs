using CollimationCircles.Models;
using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CameraQueuedSessionTests
{
    public CameraQueuedSessionTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public async Task SupersededStart_AfterFailedStopDoesNotInvalidateNewestSession()
    {
        var control = new FrameLifecycleTests.FakeControl();
        var firstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.StopHook = async count =>
        {
            if (count == 1) await firstStop.Task;
            else if (count == 2)
            {
                retryStarted.TrySetResult();
                await retryStop.Task;
            }
        };
        var service = new CameraService(control);
        var first = FrameLifecycleTests.FakeControl.NewCamera(1);
        var skipped = FrameLifecycleTests.FakeControl.NewCamera(2);
        var newest = FrameLifecycleTests.FakeControl.NewCamera(3);
        var firstSource = FrameLifecycleTests.FakeControl.SourceOf(first);
        var newestSource = FrameLifecycleTests.FakeControl.SourceOf(newest);
        await service.Play(first);
        var oldGeneration = control.Generation;

        var stopFirst = service.Stop(first);
        Assert.False(stopFirst.IsCompleted);
        var staleStart = service.Play(skipped);
        var retryStopTask = service.Stop(skipped);
        var newestStart = service.Play(newest);
        Assert.False(newestStart.IsCompleted);

        firstStop.SetException(new InvalidOperationException("stop failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => stopFirst);
        await staleStart.WaitAsync(TimeSpan.FromSeconds(5));
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(retryStopTask.IsCompleted);
        Assert.False(newestStart.IsCompleted);
        Assert.Equal(new[] { firstSource }, control.Started);
        retryStop.SetResult();
        await retryStopTask.WaitAsync(TimeSpan.FromSeconds(5));
        await newestStart.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { firstSource, newestSource }, control.Started);
        Assert.Equal(new[] { firstSource, firstSource }, control.Stopped);
        Assert.NotEqual(oldGeneration, control.Generation);
        Assert.True(service.IsPlaying);
        using var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(42));
        service.PublishFrame(control.Generation, image);
        using var result = service.GetLatestFrame(out var generation);
        Assert.NotNull(result);
        Assert.Equal(control.Generation, generation);
        Assert.Equal(42, result.At<byte>(0, 0));
        Assert.False(service.TryUseGeneration(oldGeneration, () => throw new InvalidOperationException("stale session")));
        await service.Stop(newest);
    }
}
