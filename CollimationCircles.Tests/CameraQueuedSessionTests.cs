using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CameraQueuedSessionTests
{
    public CameraQueuedSessionTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public async Task SupersededStart_AfterFailedStopDoesNotInvalidateNewestSession()
    {
        var control = new ControlledStopService();
        var service = new CameraService(control);
        var first = new Camera();
        var skipped = new Camera();
        var newest = new Camera();
        await service.Play(first);
        var oldGeneration = control.LastGeneration;

        var firstStop = service.Stop(first);
        Assert.False(firstStop.IsCompleted);
        var staleStart = service.Play(skipped);
        var retryStop = service.Stop(skipped);
        var newestStart = service.Play(newest);
        Assert.False(newestStart.IsCompleted);

        control.FirstStop.SetException(new InvalidOperationException("stop failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => firstStop);
        await staleStart.WaitAsync(TimeSpan.FromSeconds(5));
        await control.RetryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(retryStop.IsCompleted);
        Assert.False(newestStart.IsCompleted);
        Assert.Equal(new[] { first }, control.Started);
        control.RetryStop.SetResult();
        await retryStop.WaitAsync(TimeSpan.FromSeconds(5));
        await newestStart.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { first, newest }, control.Started);
        Assert.Equal(new[] { first, first, skipped }, control.Stopped);
        Assert.NotEqual(oldGeneration, control.LastGeneration);
        Assert.True(service.IsPlaying);
        using var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(42));
        WeakReferenceMessenger.Default.Send(new MatMessage(image, control.LastGeneration));
        using var result = service.GetLatestFrame(out var generation);
        Assert.NotNull(result);
        Assert.Equal(control.LastGeneration, generation);
        Assert.Equal(42, result.At<byte>(0, 0));
        Assert.False(service.TryUseGeneration(oldGeneration, () => throw new InvalidOperationException("stale session")));
        await service.Stop(newest);
    }

    private sealed class ControlledStopService : ICameraControlService
    {
        public TaskCompletionSource FirstStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<Camera> Started { get; } = [];
        public List<Camera> Stopped { get; } = [];
        public long LastGeneration { get; private set; }
        public bool IsServerConnected => true;
        public Task<List<Camera>> ConnectServer(string address, int port) => Task.FromResult(new List<Camera>());
        public bool IsServerConnectedTo(string address, int port) => true;
        public Task DisconnectServer(string address, int port) => Task.CompletedTask;
        public Task StartCamera(Camera camera, long generation)
        {
            Started.Add(camera);
            LastGeneration = generation;
            return Task.CompletedTask;
        }
        public async Task StopCamera(Camera camera)
        {
            Stopped.Add(camera);
            if (Stopped.Count == 1) await FirstStop.Task;
            else if (Stopped.Count == 2)
            {
                RetryStarted.TrySetResult();
                await RetryStop.Task;
            }
        }
        public void Set(ControlType propertyname, double value, Camera camera) { }
        public void SetAuto(ControlType propertyname, bool isAuto, Camera camera) { }
    }
}
