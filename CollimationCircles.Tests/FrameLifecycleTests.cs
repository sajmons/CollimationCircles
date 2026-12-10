using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class FrameLifecycleTests
{
    public FrameLifecycleTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    internal static async Task<(CameraService Service, FakeControl Control, Camera Camera)> StartAsync()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        var control = new FakeControl();
        var service = new CameraService(control);
        var camera = new Camera();
        await service.Play(camera);
        return (service, control, camera);
    }

    [Fact]
    public async Task Stop_ImmediatelyClearsFrameAndRejectsLateFrameAndWork()
    {
        var (service, control, camera) = await StartAsync();
        var old = control.Generation;
        using var source = NewFrame(11);
        WeakReferenceMessenger.Default.Send(new MatMessage(source, old));
        using var snapshot = service.GetLatestFrame(out var snapshotGeneration);
        Assert.Equal(old, snapshotGeneration);
        Assert.Equal(11, snapshot!.At<byte>(0, 0));

        control.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = service.Stop(camera);
        Assert.Null(service.GetLatestFrame());
        Assert.Null(await service.TakeSnapshotImageAsync());
        WeakReferenceMessenger.Default.Send(new MatMessage(source, old));
        var ran = false;
        Assert.False(service.TryUseGeneration(snapshotGeneration, () => ran = true));
        Assert.False(ran);
        Assert.Null(service.GetLatestFrame());
        control.StopBlock.SetResult();
        await stopping;
        Assert.False(service.IsPlaying);
        Assert.Equal(11, snapshot.At<byte>(0, 0));
    }

    [Fact]
    public async Task Switch_RejectsOldFramesAndOldFailureBeforeAndAfterNewFrame()
    {
        var (service, control, camera) = await StartAsync();
        var old = control.Generation;
        using var oldFrame = NewFrame(10);
        WeakReferenceMessenger.Default.Send(new MatMessage(oldFrame, old));
        await service.Play(camera);
        var current = control.Generation;
        Assert.NotEqual(old, current);
        Assert.Null(service.GetLatestFrame());
        WeakReferenceMessenger.Default.Send(new MatMessage(oldFrame, old));
        service.ReportCaptureFailure(old);
        Assert.True(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        using var newFrame = NewFrame(20);
        WeakReferenceMessenger.Default.Send(new MatMessage(newFrame, current, display: false));
        WeakReferenceMessenger.Default.Send(new MatMessage(oldFrame, old));
        using var latest = service.GetLatestFrame();
        Assert.Equal(20, latest!.At<byte>(0, 0));
        Assert.False(service.TryUseGeneration(old, () => throw new Exception("stale work ran")));
        await service.Stop(camera);
    }

    [Fact]
    public async Task Failure_InvalidatesCurrentFrameButNotSubsequentSession()
    {
        var (service, control, camera) = await StartAsync();
        var failed = control.Generation;
        using var frame = NewFrame(5);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, failed));
        service.ReportCaptureFailure(failed);
        Assert.False(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        await service.Play(camera);
        Assert.Equal(failed, control.Generation);
        await service.Stop(camera);
        await service.Play(camera);
        var current = control.Generation;
        service.ReportCaptureFailure(failed);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, current));
        Assert.True(service.IsPlaying);
        using var latest = service.GetLatestFrame();
        Assert.Equal(5, latest!.At<byte>(0, 0));
        await service.Stop(camera);
    }

    [Fact]
    public async Task StopDuringStart_RejectsLateFramesAndDoesNotReportPlaying()
    {
        var control = new FakeControl { StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = new CameraService(control);
        var camera = new Camera();
        var starting = service.Play(camera);
        var generation = control.Generation;
        Assert.NotEqual(0, generation);
        var stopping = service.Stop(camera);
        using var frame = NewFrame(7);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation));
        Assert.Null(service.GetLatestFrame());
        control.StartBlock.SetResult();
        await Task.WhenAll(starting, stopping);
        Assert.False(service.IsPlaying);
        Assert.Equal(1, control.Stops);
        Assert.Null(service.GetLatestFrame());
    }

    [Fact]
    public async Task RestartDuringStop_WaitsForOldSourceAndKeepsNewSession()
    {
        var (service, control, camera) = await StartAsync();
        var old = control.Generation;
        control.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = service.Stop(camera);
        var restarting = service.Play(camera);
        Assert.False(restarting.IsCompleted);
        using var oldFrame = NewFrame(4);
        WeakReferenceMessenger.Default.Send(new MatMessage(oldFrame, old));
        Assert.Null(service.GetLatestFrame());
        control.StopBlock.SetResult();
        await Task.WhenAll(stopping, restarting);
        var current = control.Generation;
        Assert.NotEqual(old, current);
        Assert.True(service.IsPlaying);
        using var newFrame = NewFrame(9);
        WeakReferenceMessenger.Default.Send(new MatMessage(newFrame, current));
        using var latest = service.GetLatestFrame();
        Assert.Equal(9, latest!.At<byte>(0, 0));
        await service.Stop(camera);
    }

    [Fact]
    public async Task PlayStopPlayDifferentCamera_StillStopsFirstCameraBeforeStartingSecond()
    {
        var control = new FakeControl { StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = new CameraService(control);
        var first = new Camera();
        var second = new Camera();
        var playFirst = service.Play(first);
        var stopFirst = service.Stop(first);
        var playSecond = service.Play(second);
        control.StartBlock.SetResult();
        await Task.WhenAll(playFirst, stopFirst, playSecond);
        Assert.Same(first, Assert.Single(control.StoppedCameras));
        Assert.True(service.IsPlaying);
        await service.Stop(second);
        Assert.Equal(new[] { first, second }, control.StoppedCameras);
    }

    [Fact]
    public async Task GenerationsAreDistinctAcrossServiceInstances()
    {
        var (first, firstControl, firstCamera) = await StartAsync();
        var (second, secondControl, secondCamera) = await StartAsync();
        Assert.NotEqual(firstControl.Generation, secondControl.Generation);
        using var frame = NewFrame(42);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, firstControl.Generation));
        Assert.Null(second.GetLatestFrame());
        await first.Stop(firstCamera);
        await second.Stop(secondCamera);
    }

    [Fact]
    public async Task StartFailure_InvalidatesFrameAndCleansUpSource()
    {
        var control = new FakeControl { FailStart = true };
        var service = new CameraService(control);
        var camera = new Camera();
        await service.Play(camera);
        using var frame = NewFrame(8);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, control.Generation));
        Assert.False(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        Assert.Equal(1, control.Stops);
    }

    [Fact]
    public async Task StopFailure_StillInvalidatesFrameAndPropagatesError()
    {
        var (service, control, camera) = await StartAsync();
        var generation = control.Generation;
        using var frame = NewFrame(8);
        WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation));
        control.FailStop = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(camera));
        Assert.False(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        Assert.False(service.TryUseGeneration(generation, () => { }));
    }

    private static Mat NewFrame(byte value)
    {
        var result = new Mat(1, 1, MatType.CV_8UC1);
        result.Set(0, 0, value);
        return result;
    }

    internal sealed class FakeControl : ICameraControlService
    {
        public long Generation { get; private set; }
        public int Stops { get; private set; }
        public List<Camera> StoppedCameras { get; } = new();
        public List<Camera> StartedCameras { get; } = new();
        public TaskCompletionSource? StartBlock { get; set; }
        public TaskCompletionSource? StopBlock { get; set; }
        public bool FailStart { get; set; }
        public bool FailStop { get; set; }
        public Camera? FailStopCamera { get; set; }
        public bool IsServerConnected => true;
        public Task<List<Camera>> ConnectServer(string address, int port) => Task.FromResult(new List<Camera>());
        public bool IsServerConnectedTo(string address, int port) => true;
        public Task DisconnectServer(string address, int port) => Task.CompletedTask;
        public async Task StartCamera(Camera camera, long generation)
        {
            Generation = generation;
            StartedCameras.Add(camera);
            if (StartBlock is not null) await StartBlock.Task;
            if (FailStart) throw new InvalidOperationException("start failure");
        }
        public async Task StopCamera(Camera camera)
        {
            Stops++;
            StoppedCameras.Add(camera);
            if (StopBlock is not null) await StopBlock.Task;
            if (FailStop || ReferenceEquals(FailStopCamera, camera)) throw new InvalidOperationException("stop failure");
        }
        public void Set(ControlType propertyname, double value, Camera camera) { }
        public void SetAuto(ControlType propertyname, bool isAuto, Camera camera) { }
    }
}
