using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class CapturedFrameTests
{
    [Fact]
    public void OwnedFrame_DisposesImageOnceAndRejectsAccessAfterwards()
    {
        var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(12));
        var frame = new CapturedFrame(image, 17);
        Assert.Same(image, frame.Image);
        Assert.Equal(17, frame.SourceGeneration);
        frame.Dispose();
        frame.Dispose();
        Assert.True(image.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => frame.Image);
        Assert.Equal(17, frame.SourceGeneration);
        Assert.Throws<ArgumentNullException>(() => new CapturedFrame(null!, 17));
    }

    [Fact]
    public async Task Capture_WithoutFrameReturnsNull()
    {
        var (camera, _, device) = await FrameLifecycleTests.StartAsync();
        try
        {
            Assert.Null(CameraFrameSource.Capture(camera));
        }
        finally
        {
            await camera.Stop(device);
        }
    }

    [Fact]
    public async Task Capture_OwnsIndependentFrameAndRejectsStalePublicationAfterSwitch()
    {
        var (camera, control, device) = await FrameLifecycleTests.StartAsync();
        try
        {
            var generation = control.Generation;
            using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(25));
            WeakReferenceMessenger.Default.Send(new MatMessage(source, generation));
            using var old = CameraFrameSource.Capture(camera);
            Assert.NotNull(old);
            Assert.Equal(generation, old.SourceGeneration);
            Assert.Equal(1, old.Sequence);
            Assert.Equal(25, old.Image.At<byte>(0, 0));
            source.Set(0, 0, (byte)99);
            using (var independent = CameraFrameSource.Capture(camera))
            {
                Assert.NotNull(independent);
                old.Image.Set(0, 0, (byte)18);
                Assert.Equal(25, independent.Image.At<byte>(0, 0));
            }

            await camera.Play(device);
            Assert.NotEqual(generation, control.Generation);
            Assert.Null(CameraFrameSource.Capture(camera));
            Assert.Equal(18, old.Image.At<byte>(0, 0));
            var published = false;
            Assert.False(camera.TryUseGeneration(old.SourceGeneration, () => published = true));
            Assert.False(published);

            using var newSource = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(42));
            WeakReferenceMessenger.Default.Send(new MatMessage(newSource, control.Generation, sequence: 4));
            using var current = CameraFrameSource.Capture(camera);
            Assert.NotNull(current);
            Assert.Equal(control.Generation, current.SourceGeneration);
            Assert.Equal(4, current.Sequence);
            Assert.Equal(42, current.Image.At<byte>(0, 0));
            Assert.True(camera.TryUseGeneration(current.SourceGeneration, () => published = true));
            Assert.True(published);
        }
        finally
        {
            await camera.Stop(device);
        }
    }

    [Fact]
    public async Task Capture_DropsOutOfOrderFramesAndUsesLegacyArrivalSequence()
    {
        var (camera, control, device) = await FrameLifecycleTests.StartAsync();
        try
        {
            using var newer = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(20));
            using var older = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(10));
            WeakReferenceMessenger.Default.Send(new MatMessage(newer, control.Generation, sequence: 3));
            WeakReferenceMessenger.Default.Send(new MatMessage(older, control.Generation, sequence: 2));
            using var captured = CameraFrameSource.Capture(camera);
            Assert.NotNull(captured);
            Assert.Equal(3, captured.Sequence);
            Assert.Equal(20, captured.Image.At<byte>(0, 0));

            using var legacy = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(30));
            WeakReferenceMessenger.Default.Send(new MatMessage(legacy, control.Generation));
            using var next = CameraFrameSource.Capture(camera);
            Assert.NotNull(next);
            Assert.Equal(4, next.Sequence);
            Assert.Equal(30, next.Image.At<byte>(0, 0));
        }
        finally
        {
            await camera.Stop(device);
        }
    }

    [Fact]
    public async Task Capture_CarriesTheBinningTheFrameWasTakenWith_AndZeroWhenUnknown()
    {
        var (camera, control, device) = await FrameLifecycleTests.StartAsync();
        try
        {
            using var binned = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(1));
            WeakReferenceMessenger.Default.Send(new MatMessage(binned, control.Generation, sequence: 1, binning: 2));
            using (var first = CameraFrameSource.Capture(camera))
            {
                Assert.NotNull(first);
                Assert.Equal(2, first.Binning);
            }

            using var unknown = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(2));
            WeakReferenceMessenger.Default.Send(new MatMessage(unknown, control.Generation, sequence: 2));
            using var second = CameraFrameSource.Capture(camera);
            Assert.NotNull(second);
            Assert.Equal(0, second.Binning);
        }
        finally
        {
            await camera.Stop(device);
        }
    }

    [Fact]
    public async Task Capture_RemainsReadableAfterStopButCannotPublish()
    {
        var (camera, control, device) = await FrameLifecycleTests.StartAsync();
        using var source = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(33));
        WeakReferenceMessenger.Default.Send(new MatMessage(source, control.Generation));
        using var frame = CameraFrameSource.Capture(camera);
        Assert.NotNull(frame);
        await camera.Stop(device);
        Assert.Equal(33, frame.Image.At<byte>(0, 0));
        Assert.False(camera.TryUseGeneration(frame.SourceGeneration, () => throw new InvalidOperationException("stale publication")));
        Assert.Null(CameraFrameSource.Capture(camera));
    }
}
