using OpenCvSharp;
using System;
using System.Threading;

namespace CollimationCircles.Devices;

internal enum ImageFramePublishResult
{
    Published,
    StaleSession,
    OutOfOrder
}

// A single selected source, bounded to one cached image. This does not start or stop hardware.
internal sealed class ImageFrameBuffer : IDisposable
{
    internal sealed class Session
    {
        internal Session(ImageSourceIdentity source) => Source = source;
        public ImageSourceIdentity Source { get; }
    }

    internal sealed class Frame : IDisposable
    {
        private Mat? image;

        internal Frame(Session session, long sequence, Mat image, int binning = 0)
        {
            Session = session;
            Sequence = sequence;
            Binning = binning;
            this.image = image;
        }

        public Session Session { get; }
        public long Sequence { get; }
        // Binning the image was captured with; 0 when the source does not say.
        public int Binning { get; }
        // Borrowers must finish before the frame is disposed and must not dispose or retain the image.
        public Mat Image => image ?? throw new ObjectDisposedException(nameof(Frame));
        public Mat TakeImage() => Interlocked.Exchange(ref image, null) ?? throw new ObjectDisposedException(nameof(Frame));
        public void Dispose() => Interlocked.Exchange(ref image, null)?.Dispose();
    }

    private readonly object sync = new();
    private Session? current;
    private Mat? latest;
    private long sequence;
    private int latestBinning;
    private bool disposed;

    public Session BeginSession(ImageSourceIdentity source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            latest?.Dispose();
            latest = null;
            sequence = 0;
            return current = new Session(source);
        }
    }

    // The producer retains ownership of image and must not mutate it during this call.
    // Sequence is assigned in capture order within this session; gaps are allowed.
    public ImageFramePublishResult Publish(Session session, long frameSequence, Mat image, int binning = 0)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(image);
        if (frameSequence <= 0) throw new ArgumentOutOfRangeException(nameof(frameSequence));
        ArgumentOutOfRangeException.ThrowIfNegative(binning);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(current, session)) return ImageFramePublishResult.StaleSession;
            if (frameSequence <= sequence) return ImageFramePublishResult.OutOfOrder;
            if (image.Empty()) throw new ArgumentException("Frame image must not be empty.", nameof(image));
            var copy = image.Clone();
            latest?.Dispose();
            latest = copy;
            sequence = frameSequence;
            latestBinning = binning;
            return ImageFramePublishResult.Published;
        }
    }

    // The caller owns the returned independent frame and must dispose it.
    public Frame? Capture()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return current is null || latest is null ? null : new Frame(current, sequence, latest.Clone(), latestBinning);
        }
    }

    // The action must be short and synchronous. It is atomic with session changes, not newer frames.
    public bool TryUseSession(Session session, Action action)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(action);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(current, session)) return false;
            action();
            return true;
        }
    }

    public bool EndSession(Session session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(current, session)) return false;
            current = null;
            latest?.Dispose();
            latest = null;
            return true;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            current = null;
            latest?.Dispose();
            latest = null;
        }
    }
}
