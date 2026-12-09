using CollimationCircles.Devices;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class ImageFrameBufferTests
{
    private static readonly ImageSourceIdentity Camera = new ImageSourceIdentity.DeviceSource(
        new DeviceIdentity(new ConnectionIdentity("provider", "server"), "camera"), "main");
    private static readonly ImageSourceIdentity Screen = new ImageSourceIdentity.LocalSource("screen", "display-1");

    [Fact]
    public void Identity_SeparatesDeviceStreamsConnectionsAndLocalSources()
    {
        var device = new DeviceIdentity(new ConnectionIdentity("provider", "server"), "camera");
        Assert.Equal(Camera, new ImageSourceIdentity.DeviceSource(device, "main"));
        Assert.NotEqual(Camera, new ImageSourceIdentity.DeviceSource(device, "guide"));
        Assert.NotEqual(Camera, new ImageSourceIdentity.DeviceSource(new DeviceIdentity(new ConnectionIdentity("provider", "other"), "camera"), "main"));
        Assert.NotEqual(Camera, Screen);
        Assert.NotEqual(Screen, new ImageSourceIdentity.LocalSource("screen", "Display-1"));
        Assert.Throws<ArgumentNullException>(() => new ImageSourceIdentity.DeviceSource(null!, "main"));
        Assert.Throws<ArgumentException>(() => new ImageSourceIdentity.DeviceSource(device, " "));
        Assert.Throws<ArgumentException>(() => new ImageSourceIdentity.LocalSource("", "display"));
        Assert.Throws<ArgumentException>(() => new ImageSourceIdentity.LocalSource("screen", " "));
    }

    [Fact]
    public void Publish_CopiesInputAndCaptureReturnsIndependentlyOwnedFrame()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Camera);
        using var source = NewImage(4);
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(session, 1, source));
        source.Set(0, 0, (byte)9);
        using var first = buffer.Capture();
        using var second = buffer.Capture();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Same(session, first.Session);
        Assert.Equal(Camera, first.Session.Source);
        Assert.Equal(1, first.Sequence);
        Assert.Equal(4, first.Image.At<byte>(0, 0));
        first.Image.Set(0, 0, (byte)7);
        Assert.Equal(4, second.Image.At<byte>(0, 0));
        var owned = first.Image;
        first.Dispose();
        first.Dispose();
        Assert.True(owned.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => first.Image);
        Assert.Equal(4, second.Image.At<byte>(0, 0));
    }

    [Fact]
    public void ReplacementAndRestart_RejectOldSessionsAndKeepExistingCopiesReadable()
    {
        using var buffer = new ImageFrameBuffer();
        var old = buffer.BeginSession(Camera);
        using var source = NewImage(11);
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(old, 1, source));
        using var captured = buffer.Capture();
        var current = buffer.BeginSession(Screen);
        Assert.Null(buffer.Capture());
        Assert.Equal(ImageFramePublishResult.StaleSession, buffer.Publish(old, 2, source));
        Assert.False(buffer.EndSession(old));
        Assert.False(buffer.TryUseSession(old, () => throw new InvalidOperationException("old session used")));
        Assert.Equal(11, captured!.Image.At<byte>(0, 0));
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(current, 1, source));
        Assert.True(buffer.TryUseSession(current, () => { }));
        var restart = buffer.BeginSession(Screen);
        Assert.False(buffer.TryUseSession(current, () => throw new InvalidOperationException("previous session used")));
        Assert.False(buffer.EndSession(current));
        Assert.True(buffer.TryUseSession(restart, () => { }));
    }

    [Fact]
    public void SeparateBuffers_RejectEachOthersSessionsEvenForSameSource()
    {
        using var first = new ImageFrameBuffer();
        using var second = new ImageFrameBuffer();
        var firstSession = first.BeginSession(Camera);
        var secondSession = second.BeginSession(Camera);
        using var source = NewImage(8);
        Assert.Equal(ImageFramePublishResult.StaleSession, second.Publish(firstSession, 1, source));
        Assert.False(second.TryUseSession(firstSession, () => throw new InvalidOperationException("foreign session used")));
        Assert.False(second.EndSession(firstSession));
        Assert.Equal(ImageFramePublishResult.Published, second.Publish(secondSession, 1, source));
        Assert.True(first.TryUseSession(firstSession, () => { }));
    }

    [Fact]
    public void Publish_RejectsLateFramesAndAllowsDroppedSequenceNumbers()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Camera);
        using var first = NewImage(1);
        using var next = NewImage(3);
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(session, 1, first));
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(session, 3, next));
        Assert.Equal(ImageFramePublishResult.OutOfOrder, buffer.Publish(session, 2, first));
        Assert.Equal(ImageFramePublishResult.OutOfOrder, buffer.Publish(session, 3, first));
        using var result = buffer.Capture();
        Assert.Equal(3, result!.Sequence);
        Assert.Equal(3, result.Image.At<byte>(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.Publish(session, 0, first));
        using var empty = new Mat();
        Assert.Throws<ArgumentException>(() => buffer.Publish(session, 4, empty));
        using var afterError = buffer.Capture();
        Assert.Equal(3, afterError!.Sequence);
        Assert.Equal(3, afterError.Image.At<byte>(0, 0));
    }

    [Fact]
    public void EndingAndDisposing_InvalidateSessionWithoutDisposingCapturedCopies()
    {
        var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Screen);
        using var source = NewImage(15);
        buffer.Publish(session, 1, source);
        using var copy = buffer.Capture();
        Assert.True(buffer.EndSession(session));
        Assert.False(buffer.EndSession(session));
        Assert.Null(buffer.Capture());
        Assert.False(buffer.TryUseSession(session, () => throw new InvalidOperationException("ended session used")));
        Assert.Equal(15, copy!.Image.At<byte>(0, 0));
        buffer.Dispose();
        buffer.Dispose();
        Assert.Equal(15, copy.Image.At<byte>(0, 0));
        Assert.Throws<ObjectDisposedException>(() => buffer.BeginSession(Camera));
        Assert.Throws<ObjectDisposedException>(() => buffer.Capture());
        Assert.Throws<ObjectDisposedException>(() => buffer.Publish(session, 2, source));
        Assert.Throws<ObjectDisposedException>(() => buffer.TryUseSession(session, () => { }));
        Assert.Throws<ObjectDisposedException>(() => buffer.EndSession(session));
    }

    [Fact]
    public async Task PublicationGuard_PreventsConcurrentSessionChangeUntilActionCompletes()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Camera);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var guarded = Task.Run(() => buffer.TryUseSession(session, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Guard was not released.");
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var switching = Task.Run(() => buffer.BeginSession(Screen));
            Assert.False(switching.IsCompleted);
            release.Set();
            Assert.True(await guarded.WaitAsync(TimeSpan.FromSeconds(5)));
            var next = await switching.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(buffer.TryUseSession(session, () => throw new InvalidOperationException("old publication")));
            Assert.True(buffer.TryUseSession(next, () => { }));
        }
        finally
        {
            release.Set();
            await guarded.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static Mat NewImage(byte value) => new(1, 1, MatType.CV_8UC1, Scalar.All(value));
}
