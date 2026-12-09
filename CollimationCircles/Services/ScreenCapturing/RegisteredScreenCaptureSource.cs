using CollimationCircles.Devices;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.ScreenCapturing;

internal sealed class RegisteredScreenCaptureSource(IImageSourceProviderRegistry registry) : ILocalImageSource
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IImageSourceSession? session;

    public async Task Start(long generation)
    {
        await gate.WaitAsync();
        try
        {
            await CloseSession();
            session = await registry.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None);
            await session.StartAsync(generation, CancellationToken.None);
        }
        finally { gate.Release(); }
    }

    public async Task Stop()
    {
        await gate.WaitAsync();
        try
        {
            await CloseSession();
        }
        finally { gate.Release(); }
    }

    private async Task CloseSession()
    {
        if (session is null) return;
        await session.StopAsync(CancellationToken.None);
        await session.DisposeAsync();
        session = null;
    }
}