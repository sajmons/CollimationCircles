using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.ScreenCapturing;
using CommunityToolkit.Mvvm.Messaging;
using OpenCvSharp;

namespace CollimationCircles.Tests;

public class ImageSourceSwitchTests
{
    public ImageSourceSwitchTests() => _ = ProfileCompatibilityTests.ServicesConfigured.Value;

    [Fact]
    public async Task ScreenSource_StartReceivesOnlyGenerationAndStopsAlpacaFirst()
    {
        var calls = new List<string>();
        var alpaca = new FakeAlpacaImageSource(calls);
        var screen = new FakeLocalSource(calls);
        var control = new CameraService(Service(alpaca, screen));
        var camera = new Camera { ProviderId = Camera.ScreenCaptureProvider };

        await control.Play(AlpacaCamera());
        calls.Clear();
        await control.Play(camera);
        Assert.Equal(new[] { "alpaca-stop", "screen-start" }, calls);
        Assert.NotEqual(0, screen.Generation);
    }

    [Fact]
    public async Task UnsupportedScreenSource_IsRejectedWithoutStoppingCamera()
    {
        var calls = new List<string>();
        var control = new CameraService(Service(new FakeAlpacaImageSource(calls), null));
        await control.Play(new Camera { ProviderId = Camera.ScreenCaptureProvider });
        Assert.False(control.IsPlaying);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task FailedAlpacaStop_PreventsScreenStart()
    {
        var calls = new List<string>();
        var alpaca = new FakeAlpacaImageSource(calls);
        var control = new CameraService(Service(alpaca, new FakeLocalSource(calls)));
        await control.Play(AlpacaCamera());
        calls.Clear();
        alpaca.FailStop = true;
        await control.Play(new Camera { ProviderId = Camera.ScreenCaptureProvider });
        Assert.False(control.IsPlaying);
        Assert.Contains("alpaca-stop", calls);
        Assert.DoesNotContain("screen-start", calls);
    }

    [Fact]
    public async Task FailedScreenStop_PreventsAlpacaStart()
    {
        var calls = new List<string>();
        var screen = new FakeLocalSource(calls);
        var control = new CameraService(Service(new FakeAlpacaImageSource(calls), screen));
        await control.Play(new Camera { ProviderId = Camera.ScreenCaptureProvider });
        calls.Clear();
        screen.FailStop = true;
        await control.Play(AlpacaCamera());
        Assert.False(control.IsPlaying);
        Assert.Contains("screen-stop", calls);
        Assert.DoesNotContain("alpaca-start", calls);
    }

    [Fact]
    public async Task Stop_StopsTheRunningSourceEvenWhenSelectedCameraChanges()
    {
        var calls = new List<string>();
        var alpaca = new FakeAlpacaImageSource(calls);
        var control = new CameraService(Service(alpaca, new FakeLocalSource(calls)));
        await control.Play(AlpacaCamera());
        calls.Clear();
        var selected = new Camera { ServerAddress = "localhost", ServerPort = 11111, DeviceNumber = 3 };
        await control.Stop(selected);
        Assert.Equal(new[] { "alpaca-stop" }, calls);
    }

    [Fact]
    public async Task SwitchBetweenScreenAndAlpaca_RejectsLateFramesFromBothPriorGenerations()
    {
        var calls = new List<string>();
        var alpaca = new FakeAlpacaImageSource(calls);
        var screen = new FakeLocalSource(calls);
        var service = new CameraService(Service(alpaca, screen));
        var screenCamera = new Camera { ProviderId = Camera.ScreenCaptureProvider };
        var alpacaCamera = AlpacaCamera();
        try
        {
            await service.Play(screenCamera);
            var first = screen.Generation;
            using var image = new Mat(1, 1, MatType.CV_8UC1, Scalar.All(11));
            service.PublishFrame(first, image);
            using (var frame = service.GetLatestFrame()) Assert.Equal(11, frame!.At<byte>(0, 0));

            await service.Play(alpacaCamera);
            var second = alpaca.Generation;
            Assert.NotEqual(first, second);
            Assert.Null(service.GetLatestFrame());
            service.PublishFrame(first, image);
            Assert.Null(service.GetLatestFrame());

            await service.Play(screenCamera);
            var third = screen.Generation;
            Assert.NotEqual(second, third);
            service.PublishFrame(second, image);
            Assert.Null(service.GetLatestFrame());
            service.PublishFrame(third, image, display: false);
            using var latest = service.GetLatestFrame();
            Assert.Equal(11, latest!.At<byte>(0, 0));
            Assert.Equal(new[] { "screen-start", "screen-stop", "alpaca-start", "alpaca-stop", "screen-start" }, calls);
        }
        finally
        {
            await service.Stop(screenCamera);
            WeakReferenceMessenger.Default.UnregisterAll(service);
        }
    }

    [Fact]
    public async Task UnconfirmedScreenStop_BlocksAlpacaUntilStopRetrySucceeds()
    {
        var calls = new List<string>();
        var alpaca = new FakeAlpacaImageSource(calls);
        var screen = new FakeLocalSource(calls);
        var service = new CameraService(Service(alpaca, screen));
        var screenCamera = new Camera { ProviderId = Camera.ScreenCaptureProvider };
        var alpacaCamera = AlpacaCamera();
        try
        {
            await service.Play(screenCamera);
            screen.FailStop = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.Stop(screenCamera));
            Assert.False(service.IsPlaying);

            await service.Play(alpacaCamera);
            Assert.False(service.IsPlaying);
            Assert.DoesNotContain("alpaca-start", calls);

            screen.FailStop = false;
            await service.Stop(screenCamera);
            await service.Play(alpacaCamera);
            Assert.True(service.IsPlaying);
            Assert.Equal(1, calls.Count(call => call == "alpaca-start"));
        }
        finally
        {
            screen.FailStop = false;
            await service.Stop(alpacaCamera);
            WeakReferenceMessenger.Default.UnregisterAll(service);
        }
    }

    private static IImageSourceProviderRegistry Service(FakeAlpacaImageSource alpaca, ILocalImageSource? screen) =>
        new ImageSourceProviderRegistry(screen is null
            ? [alpaca]
            : [alpaca, new ScreenCaptureImageSourceProvider(() => true, () => screen)]);

    private static Camera AlpacaCamera() => new() { ServerAddress = "localhost", ServerPort = 11111 };

    private sealed class FakeLocalSource(List<string> calls) : ILocalImageSource
    {
        public long Generation { get; private set; }
        public bool FailStop { get; set; }
        public Task Start(long generation) { calls.Add("screen-start"); Generation = generation; return Task.CompletedTask; }
        public Task Stop()
        {
            calls.Add("screen-stop");
            if (FailStop) throw new InvalidOperationException("Screen stop failed");
            return Task.CompletedTask;
        }
    }
}