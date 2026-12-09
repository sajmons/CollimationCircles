using CollimationCircles.Devices;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class ImageResultPublisherTests
{
    private static readonly ImageSourceIdentity Source = new ImageSourceIdentity.LocalSource("screen", "display");

    [Fact]
    public void DelayedOlderResult_CannotOverwriteNewerResult()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 2);
        first.Dispose();
        second.Dispose();
        var displayed = 0;
        Assert.True(publisher.TryPublish(second, () => displayed = 2));
        Assert.False(publisher.TryPublish(first, () => displayed = 1));
        Assert.False(publisher.TryPublish(second, () => displayed = 99));
        Assert.Equal(2, displayed);
    }

    [Fact]
    public void NewFrameArrival_AloneDoesNotStarveAnOlderResult()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 3);
        var published = new List<int>();
        Assert.True(publisher.TryPublish(first, () => published.Add(1)));
        Assert.True(publisher.TryPublish(second, () => published.Add(3)));
        Assert.Equal(new[] { 1, 3 }, published);
    }

    [Fact]
    public void Publishers_TrackIndependentConsumersAndRunInvalidation()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        using var frame = PublishAndCapture(buffer, session, 1);
        var analysis = new ImageResultPublisher(buffer, session);
        var display = new ImageResultPublisher(buffer, session);
        var count = 0;
        Assert.True(analysis.TryPublish(frame, () => count++));
        Assert.True(display.TryPublish(frame, () => count++));
        analysis.Invalidate();
        analysis.Invalidate();
        using var next = PublishAndCapture(buffer, session, 2);
        Assert.False(analysis.TryPublish(next, () => count += 100));
        Assert.True(display.TryPublish(next, () => count++));
        var newRun = new ImageResultPublisher(buffer, session);
        Assert.True(newRun.TryPublish(next, () => count++));
        Assert.Equal(4, count);
    }

    [Fact]
    public void EndAndRestart_RejectResultsFromOldOrForeignSessions()
    {
        using var buffer = new ImageFrameBuffer();
        var oldSession = buffer.BeginSession(Source);
        var oldPublisher = new ImageResultPublisher(buffer, oldSession);
        using var oldFrame = PublishAndCapture(buffer, oldSession, 1);
        Assert.True(buffer.EndSession(oldSession));
        Assert.False(oldPublisher.TryPublish(oldFrame, () => throw new InvalidOperationException("ended")));
        oldPublisher.Invalidate();
        var newSession = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, newSession);
        using var newFrame = PublishAndCapture(buffer, newSession, 1);
        Assert.False(oldPublisher.TryPublish(oldFrame, () => throw new InvalidOperationException("old")));
        Assert.False(publisher.TryPublish(oldFrame, () => throw new InvalidOperationException("foreign")));
        Assert.True(publisher.TryPublish(newFrame, () => { }));
    }

    [Fact]
    public void ThrowingAction_ConsumesSequenceAndPropagatesFailure()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 2);
        var count = 0;
        var error = Assert.Throws<InvalidOperationException>(() => publisher.TryPublish(second, () =>
        {
            count++;
            throw new InvalidOperationException("partial publication");
        }));
        Assert.Equal("partial publication", error.Message);
        Assert.False(publisher.TryPublish(first, () => count += 100));
        Assert.False(publisher.TryPublish(second, () => count += 100));
        Assert.Equal(1, count);
        using var third = PublishAndCapture(buffer, session, 3);
        Assert.True(publisher.TryPublish(third, () => count++));
        Assert.Equal(2, count);
    }

    [Fact]
    public void ReentrantPublication_DoesNotPermitOlderOrDuplicateResults()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 2);
        var count = 0;
        Assert.True(publisher.TryPublish(second, () =>
        {
            Assert.False(publisher.TryPublish(first, () => count += 100));
            Assert.False(publisher.TryPublish(second, () => count += 100));
            count++;
        }));
        Assert.Equal(1, count);
    }

    [Fact]
    public void ReentrantNewerResult_IsRejectedUntilOuterPublicationCompletes()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 2);
        var displayed = 0;
        Assert.True(publisher.TryPublish(first, () =>
        {
            Assert.Throws<InvalidOperationException>(() => publisher.TryPublish(second, () => displayed = 2));
            displayed = 1;
        }));
        Assert.True(publisher.TryPublish(second, () => displayed = 2));
        Assert.Equal(2, displayed);
    }

    [Fact]
    public async Task ConcurrentResults_AreSerializedAndOlderResultCannotRunAfterNewer()
    {
        using var buffer = new ImageFrameBuffer();
        var session = buffer.BeginSession(Source);
        var publisher = new ImageResultPublisher(buffer, session);
        using var first = PublishAndCapture(buffer, session, 1);
        using var second = PublishAndCapture(buffer, session, 2);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var displayed = 0;
        var newer = Task.Run(() => publisher.TryPublish(second, () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Publication not released.");
            displayed = 2;
        }));
        Task<bool>? older = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            older = Task.Run(() => publisher.TryPublish(first, () => displayed = 1));
            release.Set();
            Assert.True(await newer.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(await older.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, displayed);
        }
        finally
        {
            release.Set();
            await newer.WaitAsync(TimeSpan.FromSeconds(5));
            if (older is not null) await older.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static ImageFrameBuffer.Frame PublishAndCapture(ImageFrameBuffer buffer, ImageFrameBuffer.Session session, long sequence)
    {
        using var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(sequence));
        Assert.Equal(ImageFramePublishResult.Published, buffer.Publish(session, sequence, image));
        return Assert.IsType<ImageFrameBuffer.Frame>(buffer.Capture());
    }
}
