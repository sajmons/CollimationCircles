using CollimationCircles.Devices;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.ScreenCapturing;

internal sealed class ScreenCaptureImageSourceProvider : IImageSourceProvider
{
    internal static readonly ImageSourceIdentity.LocalSource SourceIdentity = new("screen-capture", "desktop");
    private readonly Func<bool> supported;
    private readonly Func<ILocalImageSource> createSource;
    private int activeSession;

    public ScreenCaptureImageSourceProvider(IImageFrameSink sink)
        : this(() => ScreenCaptureBackendFactory.IsSupported, () => new ScreenCaptureCameraClient(sink)) { }

    internal ScreenCaptureImageSourceProvider(Func<bool> supported, Func<ILocalImageSource> createSource)
    {
        this.supported = supported ?? throw new ArgumentNullException(nameof(supported));
        this.createSource = createSource ?? throw new ArgumentNullException(nameof(createSource));
    }

    public string ProviderId => SourceIdentity.ProviderId;

    public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (identity != SourceIdentity) throw new ArgumentException("Unknown screen capture source.", nameof(identity));
        if (!supported()) throw new PlatformNotSupportedException("Screen capture is not supported on this platform.");
        if (Interlocked.CompareExchange(ref activeSession, 1, 0) != 0)
            throw new InvalidOperationException("The screen capture source already has an active session.");
        bool transferred = false;
        try
        {
            var source = createSource() ?? throw new InvalidOperationException("Screen capture provider returned no source.");
            IImageSourceSession session = new Session(source, () => Interlocked.Exchange(ref activeSession, 0));
            transferred = true;
            return Task.FromResult(session);
        }
        finally
        {
            if (!transferred) Interlocked.Exchange(ref activeSession, 0);
        }
    }

    private sealed class Session(ILocalImageSource source, Action release) : IImageSourceSession
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool requiresStop;
        private bool disposed;

        public ImageSourceIdentity Identity => SourceIdentity;

        public async Task StartAsync(long generation, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (requiresStop) throw new InvalidOperationException("Screen capture must be stopped before it can be started again.");
                requiresStop = true;
                await source.Start(generation);
            }
            finally { gate.Release(); }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!requiresStop) return;
                cancellationToken.ThrowIfCancellationRequested();
                await source.Stop();
                requiresStop = false;
            }
            finally { gate.Release(); }
        }

        public async ValueTask DisposeAsync()
        {
            await gate.WaitAsync();
            try
            {
                if (disposed) return;
                if (requiresStop)
                {
                    await source.Stop();
                    requiresStop = false;
                }
                disposed = true;
                release();
            }
            finally { gate.Release(); }
        }
    }
}