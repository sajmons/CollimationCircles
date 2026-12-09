using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class CameraStopLifecycleTests
{
    [Fact]
    public async Task Stop_InvalidatesImmediatelyButReportsStoppedOnlyAfterCompletion()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            var camera = new Camera();
            var states = new StateObserver();
            WeakReferenceMessenger.Default.Register<CameraStateMessage>(states, (r, m) => ((StateObserver)r).States.Add((m.Value, m.Failed)));
            try
            {
                await service.Play(camera);
                var generation = control.Generation;
                using var frame = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(12));
                WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation));
                states.States.Clear();
                control.StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var stop = service.Stop(camera);
                Assert.False(stop.IsCompleted);
                Assert.Equal(new[] { (CameraState.Stopping, false) }, states.States);
                Assert.Null(service.GetLatestFrame());
                WeakReferenceMessenger.Default.Send(new MatMessage(frame, generation));
                Assert.Null(service.GetLatestFrame());
                control.StopBlock.SetResult();
                await stop;
                Assert.Equal(new[] { (CameraState.Stopping, false), (CameraState.Stopped, false) }, states.States);
            }
            finally
            {
                control.StopBlock?.TrySetResult();
                WeakReferenceMessenger.Default.UnregisterAll(states);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StopFailure_DoesNotClaimStoppedOrAllowRestartUntilRetrySucceeds()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CameraService(control);
            var camera = new Camera();
            var states = new StateObserver();
            WeakReferenceMessenger.Default.Register<CameraStateMessage>(states, (r, m) => ((StateObserver)r).States.Add((m.Value, m.Failed)));
            try
            {
                await service.Play(camera);
                var oldGeneration = control.Generation;
                control.FailStop = true;
                states.States.Clear();
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(camera));
                Assert.Equal(new[] { (CameraState.Stopping, false), (CameraState.StopFailed, true) }, states.States);
                Assert.Null(service.GetLatestFrame());
                Assert.False(service.TryUseGeneration(oldGeneration, () => throw new Exception("stale")));

                states.States.Clear();
                await service.Play(camera);
                Assert.Equal(oldGeneration, control.Generation);
                Assert.Equal(new[] { (CameraState.Opening, false), (CameraState.StopFailed, true) }, states.States);
                control.FailStop = false;
                states.States.Clear();
                await service.Stop(camera);
                Assert.Equal(new[] { (CameraState.Stopping, false), (CameraState.Stopped, false) }, states.States);
                await service.Play(camera);
                Assert.NotEqual(oldGeneration, control.Generation);
                await service.Stop(camera);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(states);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FailedStartAndCleanup_KeepStopUnconfirmedUntilSuccessfulRetry()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var control = new FrameLifecycleTests.FakeControl
            {
                FailStart = true,
                FailStop = true,
                StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            var service = new CameraService(control);
            var camera = new Camera();
            var states = new StateObserver();
            WeakReferenceMessenger.Default.Register<CameraStateMessage>(states, (r, m) => ((StateObserver)r).States.Add((m.Value, m.Failed)));
            try
            {
                var start = service.Play(camera);
                var failedGeneration = control.Generation;
                Assert.False(start.IsCompleted);
                Assert.Equal(new[] { (CameraState.Opening, false), (CameraState.Stopping, false) }, states.States);
                Assert.False(service.TryUseGeneration(failedGeneration, () => throw new Exception("stale")));
                control.StopBlock.SetResult();
                await start;
                Assert.Equal(new[] { (CameraState.Opening, false), (CameraState.Stopping, false), (CameraState.StopFailed, true) }, states.States);
                control.FailStart = false;
                states.States.Clear();
                await service.Play(camera);
                Assert.Equal(failedGeneration, control.Generation);
                Assert.Equal(new[] { (CameraState.Opening, false), (CameraState.StopFailed, true) }, states.States);

                control.FailStop = false;
                await service.Stop(camera);
                await service.Play(camera);
                Assert.NotEqual(failedGeneration, control.Generation);
                await service.Stop(camera);
            }
            finally
            {
                control.StopBlock?.TrySetResult();
                WeakReferenceMessenger.Default.UnregisterAll(states);
            }
        }, CancellationToken.None);
    }

    private sealed class StateObserver
    {
        public List<(CameraState, bool)> States { get; } = [];
    }
}
