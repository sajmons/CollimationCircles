using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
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
        var camera = FakeControl.NewCamera(1);
        await service.Play(camera);
        return (service, control, camera);
    }

    [Fact]
    public async Task Stop_ImmediatelyClearsFrameAndRejectsLateFrameAndWork()
    {
        var (service, control, camera) = await StartAsync();
        var old = control.Generation;
        using var source = NewFrame(11);
        service.PublishFrame(old, source);
        using var snapshot = service.GetLatestFrame(out var snapshotGeneration);
        Assert.Equal(old, snapshotGeneration);
        Assert.Equal(11, snapshot!.At<byte>(0, 0));

        control.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = service.Stop(camera);
        Assert.Null(service.GetLatestFrame());
        Assert.Null(await service.TakeSnapshotImageAsync());
        service.PublishFrame(old, source);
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
        service.PublishFrame(old, oldFrame);
        await service.Play(camera);
        var current = control.Generation;
        Assert.NotEqual(old, current);
        Assert.Null(service.GetLatestFrame());
        service.PublishFrame(old, oldFrame);
        service.ReportFailure(old);
        Assert.True(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        using var newFrame = NewFrame(20);
        service.PublishFrame(current, newFrame, display: false);
        service.PublishFrame(old, oldFrame);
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
        service.PublishFrame(failed, frame);
        service.ReportFailure(failed);
        Assert.False(service.IsPlaying);
        Assert.Null(service.GetLatestFrame());
        await service.Play(camera);
        Assert.Equal(failed, control.Generation);
        await service.Stop(camera);
        await service.Play(camera);
        var current = control.Generation;
        service.ReportFailure(failed);
        service.PublishFrame(current, frame);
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
        var camera = FakeControl.NewCamera(1);
        var starting = service.Play(camera);
        var generation = control.Generation;
        Assert.NotEqual(0, generation);
        var stopping = service.Stop(camera);
        using var frame = NewFrame(7);
        service.PublishFrame(generation, frame);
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
        service.PublishFrame(old, oldFrame);
        Assert.Null(service.GetLatestFrame());
        control.StopBlock.SetResult();
        await Task.WhenAll(stopping, restarting);
        var current = control.Generation;
        Assert.NotEqual(old, current);
        Assert.True(service.IsPlaying);
        using var newFrame = NewFrame(9);
        service.PublishFrame(current, newFrame);
        using var latest = service.GetLatestFrame();
        Assert.Equal(9, latest!.At<byte>(0, 0));
        await service.Stop(camera);
    }

    [Fact]
    public async Task PlayStopPlayDifferentCamera_StillStopsFirstCameraBeforeStartingSecond()
    {
        var control = new FakeControl { StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = new CameraService(control);
        var first = FakeControl.NewCamera(1);
        var second = FakeControl.NewCamera(2);
        var playFirst = service.Play(first);
        var stopFirst = service.Stop(first);
        var playSecond = service.Play(second);
        control.StartBlock.SetResult();
        await Task.WhenAll(playFirst, stopFirst, playSecond);
        Assert.Equal(FakeControl.SourceOf(first), Assert.Single(control.Stopped));
        Assert.True(service.IsPlaying);
        await service.Stop(second);
        Assert.Equal(new[] { FakeControl.SourceOf(first), FakeControl.SourceOf(second) }, control.Stopped);
    }

    [Fact]
    public async Task GenerationsAreDistinctAcrossServiceInstances()
    {
        var (first, firstControl, firstCamera) = await StartAsync();
        var (second, secondControl, secondCamera) = await StartAsync();
        Assert.NotEqual(firstControl.Generation, secondControl.Generation);
        using var frame = NewFrame(42);
        first.PublishFrame(firstControl.Generation, frame);
        Assert.Null(second.GetLatestFrame());
        await first.Stop(firstCamera);
        await second.Stop(secondCamera);
    }

    [Fact]
    public async Task StartFailure_InvalidatesFrameAndCleansUpSource()
    {
        var control = new FakeControl { FailStart = true };
        var service = new CameraService(control);
        var camera = FakeControl.NewCamera(1);
        await service.Play(camera);
        using var frame = NewFrame(8);
        service.PublishFrame(control.Generation, frame);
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
        service.PublishFrame(generation, frame);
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

    // Image source registry whose sessions record how the camera service starts and stops them.
    internal sealed class FakeControl : IImageSourceProviderRegistry
    {
        public long Generation { get; private set; }
        public int Stops { get; private set; }
        public List<ImageSourceIdentity> Stopped { get; } = new();
        public List<ImageSourceIdentity> Started { get; } = new();
        public TaskCompletionSource? StartBlock { get; set; }
        public TaskCompletionSource? StopBlock { get; set; }
        public bool FailStart { get; set; }
        public bool FailStop { get; set; }
        // Runs on every stop with the 1-based stop count, before FailStop is applied.
        public Func<int, Task>? StopHook { get; set; }

        public static Camera NewCamera(int number) => new()
        {
            ServerAddress = "localhost",
            ServerPort = 11111,
            DeviceNumber = number,
            Name = $"Camera {number}"
        };

        public static ImageSourceIdentity SourceOf(Camera camera) => AlpacaCameraIdentity.ImageSource(camera);

        public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken) =>
            Task.FromResult<IImageSourceSession>(new Session(this, identity));

        private sealed class Session(FakeControl owner, ImageSourceIdentity identity) : IImageSourceSession
        {
            public ImageSourceIdentity Identity { get; } = identity;

            public async Task StartAsync(long generation, CancellationToken cancellationToken)
            {
                owner.Generation = generation;
                owner.Started.Add(Identity);
                if (owner.StartBlock is not null) await owner.StartBlock.Task;
                if (owner.FailStart) throw new InvalidOperationException("start failure");
            }

            public async Task StopAsync(CancellationToken cancellationToken)
            {
                var count = ++owner.Stops;
                owner.Stopped.Add(Identity);
                if (owner.StopHook is not null) await owner.StopHook(count);
                if (owner.StopBlock is not null) await owner.StopBlock.Task;
                if (owner.FailStop) throw new InvalidOperationException("stop failure");
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
