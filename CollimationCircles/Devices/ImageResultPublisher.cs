using System;

namespace CollimationCircles.Devices;

// One publisher belongs to one consumer and one analysis run; invalidate it before replacing the run.
internal sealed class ImageResultPublisher
{
    private readonly ImageFrameBuffer buffer;
    private readonly ImageFrameBuffer.Session session;
    private long lastPublishedSequence;
    private bool invalidated;
    private bool publishing;

    public ImageResultPublisher(ImageFrameBuffer buffer, ImageFrameBuffer.Session session)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(session);
        this.buffer = buffer;
        this.session = session;
    }

    // The action must be short and synchronous; it must not change the session or analysis run.
    // The sequence is consumed before invocation: an exception may leave partial UI changes.
    public bool TryPublish(ImageFrameBuffer.Frame frame, Action action)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(action);
        if (!ReferenceEquals(frame.Session, session)) return false;

        bool published = false;
        buffer.TryUseSession(session, () =>
        {
            if (invalidated || frame.Sequence <= lastPublishedSequence) return;
            if (publishing) throw new InvalidOperationException("Reentrant result publication is not allowed.");
            lastPublishedSequence = frame.Sequence;
            publishing = true;
            try
            {
                action();
                published = true;
            }
            finally
            {
                publishing = false;
            }
        });
        return published;
    }

    public void Invalidate() => buffer.TryUseSession(session, () => invalidated = true);
}
