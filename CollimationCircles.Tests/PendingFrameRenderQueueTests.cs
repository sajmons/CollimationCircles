using Avalonia;
using CollimationCircles.Services;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class PendingFrameRenderQueueTests
{
    [Fact]
    public void OverlayBurst_SchedulesOneDrainAndKeepsLatestSizeAndGeneration()
    {
        var queue = new PendingFrameRenderQueue();
        var scheduled = 0;
        for (var i = 1; i <= 1000; i++)
        {
            if (queue.Enqueue(new(null, new PixelSize(i, i + 1), i))) scheduled++;
        }

        Assert.Equal(1, scheduled);
        using var latest = queue.Take();
        Assert.NotNull(latest);
        Assert.Null(latest.Frame);
        Assert.Equal(new PixelSize(1000, 1001), latest.Size);
        Assert.Equal(1000, latest.Generation);
        Assert.Null(queue.Take());
        Assert.True(queue.Enqueue(new(null, new PixelSize(2, 3), 1001)));
        queue.Close();
    }

    [Fact]
    public void SwitchingModes_DisposesReplacedFramesAndTransfersLatestOwnership()
    {
        var queue = new PendingFrameRenderQueue();
        var first = NewFrame(1);
        var second = NewFrame(2);
        Assert.True(queue.Enqueue(new(first, new PixelSize(1, 1), 1)));
        Assert.False(queue.Enqueue(new(null, new PixelSize(4, 5), 2)));
        Assert.True(first.IsDisposed);
        Assert.False(queue.Enqueue(new(second, new PixelSize(1, 1), 3)));
        using (var latest = queue.Take())
        {
            Assert.NotNull(latest);
            Assert.Same(second, latest.Frame);
            Assert.Equal(3, latest.Generation);
            Assert.Equal(2, second.At<byte>(0, 0));
            queue.Clear();
            Assert.False(second.IsDisposed);
        }
        Assert.True(second.IsDisposed);
        queue.Close();
    }

    [Fact]
    public void Clear_LeavesScheduledDrainForNextSourceAndReleasesPendingFrame()
    {
        var queue = new PendingFrameRenderQueue();
        var old = NewFrame(8);
        Assert.True(queue.Enqueue(new(old, new PixelSize(1, 1), 1)));
        queue.Clear();
        Assert.True(old.IsDisposed);
        Assert.False(queue.Enqueue(new(null, new PixelSize(10, 20), 2)));
        using var latest = queue.Take();
        Assert.NotNull(latest);
        Assert.Equal(2, latest.Generation);
        Assert.Equal(new PixelSize(10, 20), latest.Size);
        Assert.True(queue.Enqueue(new(null, new PixelSize(30, 40), 2)));
        queue.Close();
    }

    [Fact]
    public void Close_ReleasesPendingAndRejectsLateFrames()
    {
        var queue = new PendingFrameRenderQueue();
        var pending = NewFrame(1);
        Assert.True(queue.Enqueue(new(pending, new PixelSize(1, 1), 1)));
        queue.Close();
        Assert.True(pending.IsDisposed);
        var late = NewFrame(2);
        Assert.False(queue.Enqueue(new(late, new PixelSize(1, 1), 2)));
        Assert.True(late.IsDisposed);
        Assert.Null(queue.Take());
    }

    [Fact]
    public void FrameArrivingDuringDrain_SchedulesAnotherDrainWithoutDisposingTakenFrame()
    {
        var queue = new PendingFrameRenderQueue();
        var first = NewFrame(1);
        Assert.True(queue.Enqueue(new(first, new PixelSize(1, 1), 1)));
        using var draining = queue.Take();
        Assert.NotNull(draining);
        Assert.True(queue.Enqueue(new(null, new PixelSize(3, 4), 1)));
        Assert.False(first.IsDisposed);
        using var next = queue.Take();
        Assert.NotNull(next);
        Assert.Null(next.Frame);
        Assert.Equal(new PixelSize(3, 4), next.Size);
        queue.Close();
    }

    [Fact]
    public void ConcurrentOverlayBurst_RequiresExactlyOneScheduledDrain()
    {
        var queue = new PendingFrameRenderQueue();
        var scheduled = 0;
        Parallel.For(1, 1001, i =>
        {
            if (queue.Enqueue(new(null, new PixelSize(i, i + 1), i)))
                Interlocked.Increment(ref scheduled);
        });

        Assert.Equal(1, scheduled);
        using var latest = queue.Take();
        Assert.NotNull(latest);
        Assert.InRange(latest.Generation, 1, 1000);
        Assert.Equal(latest.Generation, latest.Size.Width);
        Assert.Null(queue.Take());
        queue.Close();
    }

    private static Mat NewFrame(byte value) => new(1, 1, MatType.CV_8UC1, new Scalar(value));
}
