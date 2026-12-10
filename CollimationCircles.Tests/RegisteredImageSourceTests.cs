using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.ScreenCapturing;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Tests;

public class RegisteredImageSourceTests
{
    public RegisteredImageSourceTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public void ProductionRegistration_ResolvesCameraControlAndRegistersAlpacaAndSupportedScreenProviders()
    {
        using var services = new ServiceCollection()
            .AddSingleton(new System.Net.Http.HttpClient())
            .AddSingleton(provider => new AlpacaDeviceStatusService(provider.GetRequiredService<System.Net.Http.HttpClient>()))
            .AddSingleton<IDeviceProvider, AlpacaDeviceProvider>()
            .AddSingleton<IDeviceProviderRegistry, DeviceProviderRegistry>()
            .AddSingleton(typeof(IDeviceFeatureRegistry<>), typeof(DeviceFeatureRegistry<>))
            .AddImageSources()
            .AddAlpacaImageSource()
            .AddSingleton<ICameraControlService, CameraControlService>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.IsType<CameraControlService>(services.GetRequiredService<ICameraControlService>());
        var providers = services.GetServices<IImageSourceProvider>().ToArray();
        Assert.Single(providers, provider => provider is AlpacaImageSourceProvider);
        Assert.Equal(ScreenCaptureBackendFactory.IsSupported ? 1 : 0, providers.Count(provider => provider is ScreenCaptureImageSourceProvider));
        Assert.Equal(ScreenCaptureBackendFactory.IsSupported ? 2 : 1, providers.Length);
    }

    [Fact]
    public async Task ScreenSource_RoutesThroughRegistryAndPassesGenerationWithoutCamera()
    {
        var source = new FakeLocalSource();
        var provider = new ScreenCaptureImageSourceProvider(() => true, () => source);
        var registry = new ImageSourceProviderRegistry([provider]);
        var adapter = new RegisteredScreenCaptureSource(registry);

        await adapter.Start(42);
        Assert.Equal(42, source.Generation);
        Assert.Equal(1, source.Starts);
        await adapter.Stop();
        Assert.Equal(1, source.Stops);
        await adapter.Stop();
        Assert.Equal(1, source.Stops);
    }

    [Fact]
    public async Task RestartScreenSource_StopsPreviousSessionBeforeOpeningNext()
    {
        var first = new FakeLocalSource();
        var second = new FakeLocalSource();
        int created = 0;
        var registry = new ImageSourceProviderRegistry([new ScreenCaptureImageSourceProvider(() => true, () =>
        {
            if (created++ == 0) return first;
            Assert.Equal(1, first.Stops);
            return second;
        })]);
        var adapter = new RegisteredScreenCaptureSource(registry);
        await adapter.Start(1);
        await adapter.Start(2);
        Assert.Equal(2, created);
        Assert.Equal(1, first.Stops);
        Assert.Equal(2, second.Generation);
        await adapter.Stop();
        Assert.Equal(1, second.Stops);
    }

    [Fact]
    public async Task UnconfirmedScreenStop_BlocksAlpacaUntilSameSessionStops()
    {
        var source = new FakeLocalSource { FailStop = true };
        int created = 0;
        var alpaca = new FakeAlpacaImageSource();
        var registry = new ImageSourceProviderRegistry([new ScreenCaptureImageSourceProvider(() => true, () => { created++; return source; }), alpaca]);
        var service = new CameraService(new CameraControlService(registry, new RegisteredScreenCaptureSource(registry)));
        var screen = new Camera { APIType = APIType.ScreenCapture };
        var camera = new Camera { APIType = APIType.Alpaca, ServerAddress = "localhost", ServerPort = 11111 };
        try
        {
            await service.Play(screen);
            Assert.True(service.IsPlaying);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(screen));
            await service.Play(camera);
            Assert.False(service.IsPlaying);
            Assert.Equal(0, alpaca.Starts);
            Assert.Equal(1, created);

            source.FailStop = false;
            await service.Stop(screen);
            await service.Play(camera);
            Assert.True(service.IsPlaying);
            Assert.Equal(1, alpaca.Starts);
            Assert.Equal(2, source.Stops);
        }
        finally
        {
            source.FailStop = false;
            await service.Stop(camera);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(service);
        }
    }

    [Fact]
    public async Task RegisteredScreenAndAlpacaSwitch_RejectsFramesFromPriorSessions()
    {
        var source = new FakeLocalSource();
        var alpaca = new FakeAlpacaImageSource();
        var registry = new ImageSourceProviderRegistry([new ScreenCaptureImageSourceProvider(() => true, () => source), alpaca]);
        var service = new CameraService(new CameraControlService(registry, new RegisteredScreenCaptureSource(registry)));
        var screen = new Camera { APIType = APIType.ScreenCapture };
        var camera = new Camera { APIType = APIType.Alpaca, ServerAddress = "localhost", ServerPort = 11111 };
        try
        {
            await service.Play(screen);
            long first = source.Generation;
            using var image = new OpenCvSharp.Mat(1, 1, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(17));
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new CollimationCircles.Messages.MatMessage(image, first));
            using (var frame = service.GetLatestFrame()) Assert.Equal(17, frame!.At<byte>(0, 0));

            await service.Play(camera);
            long second = alpaca.Generation;
            Assert.NotEqual(first, second);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new CollimationCircles.Messages.MatMessage(image, first));
            Assert.Null(service.GetLatestFrame());

            await service.Play(screen);
            long third = source.Generation;
            Assert.NotEqual(second, third);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new CollimationCircles.Messages.MatMessage(image, second));
            Assert.Null(service.GetLatestFrame());
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.Send(new CollimationCircles.Messages.MatMessage(image, third));
            using var latest = service.GetLatestFrame();
            Assert.Equal(17, latest!.At<byte>(0, 0));
        }
        finally
        {
            await service.Stop(screen);
            CommunityToolkit.Mvvm.Messaging.WeakReferenceMessenger.Default.UnregisterAll(service);
        }
    }

    [Fact]
    public async Task FailedStart_RetainsSessionUntilCleanupSucceeds()
    {
        var source = new FakeLocalSource { FailStart = true, FailStop = true };
        var adapter = new RegisteredScreenCaptureSource(new ImageSourceProviderRegistry(
            [new ScreenCaptureImageSourceProvider(() => true, () => source)]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.Start(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.Stop());
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.Start(2));
        Assert.Equal(1, source.Starts);
        source.FailStop = false;
        await adapter.Stop();
        source.FailStart = false;
        await adapter.Start(3);
        Assert.Equal(3, source.Generation);
        await adapter.Stop();
    }

    [Fact]
    public async Task UnsupportedOrUnknownSource_DoesNotCreateCapture()
    {
        int created = 0;
        var provider = new ScreenCaptureImageSourceProvider(() => false, () => { created++; return new FakeLocalSource(); });
        var registry = new ImageSourceProviderRegistry([provider]);
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => registry.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => registry.OpenAsync(new ImageSourceIdentity.LocalSource(provider.ProviderId, "other"), CancellationToken.None));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => registry.OpenAsync(new ImageSourceIdentity.LocalSource("missing", "desktop"), CancellationToken.None));
        Assert.Equal(0, created);
    }

    [Fact]
    public async Task Session_StopFailureCanBeRetriedAndDisposeStopsActiveSource()
    {
        var source = new FakeLocalSource { FailStop = true };
        var provider = new ScreenCaptureImageSourceProvider(() => true, () => source);
        var session = await provider.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None);
        await session.StartAsync(8, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None));
        source.FailStop = false;
        await session.DisposeAsync();
        Assert.Equal(2, source.Stops);
        await session.DisposeAsync();
        Assert.Equal(2, source.Stops);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.StartAsync(9, CancellationToken.None));
        var replacement = await provider.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None);
        await replacement.DisposeAsync();
    }

    [Fact]
    public async Task FailedSourceCreation_ReleasesProviderForRetry()
    {
        int attempts = 0;
        var provider = new ScreenCaptureImageSourceProvider(() => true, () =>
        {
            if (++attempts == 1) throw new InvalidOperationException("Creation failed");
            return new FakeLocalSource();
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None));
        var session = await provider.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, CancellationToken.None);
        Assert.Equal(2, attempts);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task Registry_RejectsWrongSessionIdentityAndDisposesIt()
    {
        var session = new FakeSession(new ImageSourceIdentity.LocalSource("fake", "wrong"));
        var registry = new ImageSourceProviderRegistry([new FakeProvider(session)]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.OpenAsync(new ImageSourceIdentity.LocalSource("fake", "expected"), CancellationToken.None));
        Assert.True(session.Disposed);
        Assert.Throws<ArgumentException>(() => new ImageSourceProviderRegistry([new FakeProvider(session), new FakeProvider(session)]));
    }

    [Fact]
    public async Task Registry_RoutesLocalAndDeviceIdentitiesToTheirOwnProviders()
    {
        var local = new FakeSession(new ImageSourceIdentity.LocalSource("local", "desktop"));
        var device = new FakeSession(new ImageSourceIdentity.DeviceSource(
            new DeviceIdentity(new ConnectionIdentity("remote", "server"), "camera"), "main"));
        var localProvider = new FakeProvider(local, "local");
        var remoteProvider = new FakeProvider(device, "remote");
        var registry = new ImageSourceProviderRegistry([localProvider, remoteProvider]);
        Assert.Same(local, await registry.OpenAsync(local.Identity, CancellationToken.None));
        Assert.Same(device, await registry.OpenAsync(device.Identity, CancellationToken.None));
        Assert.Equal(1, localProvider.Opens);
        Assert.Equal(1, remoteProvider.Opens);
        await local.DisposeAsync();
        await device.DisposeAsync();
    }

    [Fact]
    public async Task LateOpenAfterCancellation_DisposesSessionAndDoesNotReturnIt()
    {
        var session = new FakeSession(new ImageSourceIdentity.LocalSource("fake", "desktop"));
        var provider = new DelayedProvider();
        var registry = new ImageSourceProviderRegistry([provider]);
        using var cts = new CancellationTokenSource();
        var opening = registry.OpenAsync(session.Identity, cts.Token);
        cts.Cancel();
        provider.Complete(session);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task CancelledOpen_DoesNotCreateCapture()
    {
        int created = 0;
        var provider = new ScreenCaptureImageSourceProvider(() => true, () => { created++; return new FakeLocalSource(); });
        var registry = new ImageSourceProviderRegistry([provider]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.OpenAsync(ScreenCaptureImageSourceProvider.SourceIdentity, cts.Token));
        Assert.Equal(0, created);
    }

    private sealed class FakeLocalSource : ILocalImageSource
    {
        public long Generation { get; private set; }
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool FailStart { get; set; }
        public bool FailStop { get; set; }
        public Task Start(long generation)
        {
            Starts++;
            Generation = generation;
            if (FailStart) throw new InvalidOperationException("Start failed");
            return Task.CompletedTask;
        }
        public Task Stop()
        {
            Stops++;
            if (FailStop) throw new InvalidOperationException("Stop failed");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProvider(IImageSourceSession session, string providerId = "fake") : IImageSourceProvider
    {
        public string ProviderId => providerId;
        public int Opens { get; private set; }
        public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken)
        {
            Opens++;
            return Task.FromResult(session);
        }
    }

    private sealed class DelayedProvider : IImageSourceProvider
    {
        private readonly TaskCompletionSource<IImageSourceSession> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProviderId => "fake";
        public Task<IImageSourceSession> OpenAsync(ImageSourceIdentity identity, CancellationToken cancellationToken) => completion.Task;
        public void Complete(IImageSourceSession session) => completion.SetResult(session);
    }

    private sealed class FakeSession(ImageSourceIdentity identity) : IImageSourceSession
    {
        public ImageSourceIdentity Identity => identity;
        public bool Disposed { get; private set; }
        public Task StartAsync(long generation, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task StopAsync(CancellationToken cancellationToken) => throw new InvalidOperationException();
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}