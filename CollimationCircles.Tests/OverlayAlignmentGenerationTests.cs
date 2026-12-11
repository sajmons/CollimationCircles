using Avalonia.Threading;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class OverlayAlignmentGenerationTests
{
    [Fact]
    public async Task Alignment_WritesInsideGuardAndCannotOverwriteNewSourceOffsets()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var oldX = settings.GlobalOffsetX;
            var oldY = settings.GlobalOffsetY;
            var oldWidth = settings.MainWindowWidth;
            var oldHeight = settings.MainWindowHeight;
            var oldDocked = settings.DockInMainWindow;
            var camera = new FrameLifecycleTests.FakeControl();
            var service = new CollimationCircles.Services.CameraService(camera);
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(service, () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.DockInMainWindow = false;
                settings.MainWindowWidth = 200;
                settings.MainWindowHeight = 200;
                settings.GlobalOffsetX = 0;
                settings.GlobalOffsetY = 0;
                var source = FrameLifecycleTests.FakeControl.NewCamera(1);
                service.Play(source).GetAwaiter().GetResult();
                var generation = camera.Generation;
                var align = typeof(CollimationAnalysisViewModel).GetMethod("AutoAlignOverlays", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var data = new CollimationCircles.Models.OverlayAlignment(120, 90, 200, 200);
                int appliedX = 0, appliedY = 0;
                Assert.True(service.TryUseGeneration(generation, () =>
                {
                    align.Invoke(analysis, [data]);
                    appliedX = settings.GlobalOffsetX;
                    appliedY = settings.GlobalOffsetY;
                }));

                service.Stop(source).GetAwaiter().GetResult();
                settings.GlobalOffsetX = 31;
                settings.GlobalOffsetY = 32;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(20, appliedX);
                Assert.Equal(-10, appliedY);
                Assert.Equal(31, settings.GlobalOffsetX);
                Assert.Equal(32, settings.GlobalOffsetY);
            }
            finally
            {
                settings.DockInMainWindow = oldDocked;
                settings.MainWindowWidth = oldWidth;
                settings.MainWindowHeight = oldHeight;
                settings.GlobalOffsetX = oldX;
                settings.GlobalOffsetY = oldY;
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Analysis_AlignsFromOuterCenterForBothModes(bool advanced)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var oldX = settings.GlobalOffsetX;
            var oldY = settings.GlobalOffsetY;
            var oldWidth = settings.MainWindowWidth;
            var oldHeight = settings.MainWindowHeight;
            var oldDocked = settings.DockInMainWindow;
            var camera = DispatchProxy.Create<CollimationCircles.Services.ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(camera, () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.DockInMainWindow = false;
                settings.MainWindowWidth = 240;
                settings.MainWindowHeight = 240;
                settings.GlobalOffsetX = 0;
                settings.GlobalOffsetY = 0;
                analysis.IsStreaming = true;
                if (advanced) analysis.IsLiveAnalysisActive = true;
                else analysis.IsLiveRmseActive = true;
                using var image = new OpenCvSharp.Mat(240, 240, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.Black);
                OpenCvSharp.Cv2.Circle(image, new OpenCvSharp.Point(120, 110), 80, OpenCvSharp.Scalar.White, -1);
                OpenCvSharp.Cv2.Circle(image, new OpenCvSharp.Point(130, 110), 30, OpenCvSharp.Scalar.Black, -1);
                using var captured = new CollimationCircles.Models.CapturedFrame(image.Clone(), 1);
                var mode = advanced ? CollimationCircles.Models.CollimationAnalysisMode.Star : CollimationCircles.Models.CollimationAnalysisMode.OpticalTube;
                var input = new CollimationCircles.Models.CollimationAnalysisInput(captured, mode, analysis.IsInsideFocus, 0);
                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel).GetField("liveAnalysisCts", flags)!.GetValue(analysis)!;
                typeof(CollimationAnalysisViewModel).GetMethod("AnalyzeSnapshot", flags)!.Invoke(analysis, [input, cts]);
                Dispatcher.UIThread.RunJobs();
                Assert.InRange(settings.GlobalOffsetX, -1, 1);
                Assert.InRange(settings.GlobalOffsetY, -11, -9);
                Assert.NotNull(analysis.AnalysisPreview);
                if (!advanced)
                {
                    var measurement = Assert.IsType<CollimationCircles.Models.ScrewOffsetMeasurement>(
                        typeof(CollimationAnalysisViewModel).GetField("lastScrewInput", flags)!.GetValue(analysis));
                    Assert.InRange(measurement.Magnitude, 0.11, 0.14);
                    Assert.InRange(measurement.OffsetPx!.Value, 9, 11);
                    Assert.InRange(measurement.AngleDegrees, -1, 1);
                }
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
                analysis.IsLiveRmseActive = false;
                settings.DockInMainWindow = oldDocked;
                settings.MainWindowWidth = oldWidth;
                settings.MainWindowHeight = oldHeight;
                settings.GlobalOffsetX = oldX;
                settings.GlobalOffsetY = oldY;
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyFrame_DoesNotAlignOverlays(bool advanced)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var oldX = settings.GlobalOffsetX;
            var oldY = settings.GlobalOffsetY;
            var camera = DispatchProxy.Create<CollimationCircles.Services.ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(camera, () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.GlobalOffsetX = 31;
                settings.GlobalOffsetY = 32;
                analysis.IsStreaming = true;
                if (advanced) analysis.IsLiveAnalysisActive = true;
                else analysis.IsLiveRmseActive = true;
                using var captured = new CollimationCircles.Models.CapturedFrame(
                    new OpenCvSharp.Mat(240, 240, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.Black), 1);
                var mode = advanced ? CollimationCircles.Models.CollimationAnalysisMode.Star : CollimationCircles.Models.CollimationAnalysisMode.OpticalTube;
                var input = new CollimationCircles.Models.CollimationAnalysisInput(captured, mode, analysis.IsInsideFocus, 0);
                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel).GetField("liveAnalysisCts", flags)!.GetValue(analysis)!;
                typeof(CollimationAnalysisViewModel).GetMethod("AnalyzeSnapshot", flags)!.Invoke(analysis, [input, cts]);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(31, settings.GlobalOffsetX);
                Assert.Equal(32, settings.GlobalOffsetY);
                Assert.Contains(advanced ? "AnalysisStarNotDetected" : "AnalysisNotEnoughCircles", analysis.LiveResultText);
                Assert.Empty(analysis.ScrewInstructions);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
                analysis.IsLiveRmseActive = false;
                settings.GlobalOffsetX = oldX;
                settings.GlobalOffsetY = oldY;
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningNextSource_ClearsPublishedAnalysisBeforeFirstFrame(bool advanced)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var oldX = settings.GlobalOffsetX;
            var oldY = settings.GlobalOffsetY;
            var control = new FrameLifecycleTests.FakeControl();
            var service = new CollimationCircles.Services.CameraService(control);
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(service, () => null), new ScrewCalibrationViewModel());
            var source = FrameLifecycleTests.FakeControl.NewCamera(1);
            try
            {
                await service.Play(source);
                if (advanced) analysis.IsLiveAnalysisActive = true;
                else analysis.IsLiveRmseActive = true;
                analysis.LiveResultText = "old result";
                analysis.GuidanceText = "old guidance";
                analysis.ScrewInstructions.Add(new ScrewInstruction());
                analysis.AnalysisPreview = new Avalonia.Media.Imaging.WriteableBitmap(
                    new Avalonia.PixelSize(2, 2), new Avalonia.Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Unpremul);
                settings.GlobalOffsetX = 31;
                settings.GlobalOffsetY = 32;

                control.StartBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var switching = service.Play(source);
                Assert.False(switching.IsCompleted);
                Assert.False(analysis.IsStreaming);
                Assert.False(analysis.IsAnyLiveAnalysisActive);
                Assert.False(analysis.IsLiveAnalysisActive);
                Assert.False(analysis.IsLiveRmseActive);
                Assert.Equal(string.Empty, analysis.LiveResultText);
                Assert.Equal(string.Empty, analysis.GuidanceText);
                Assert.Null(analysis.AnalysisPreview);
                Assert.Empty(analysis.ScrewInstructions);
                Assert.Equal(31, settings.GlobalOffsetX);
                Assert.Equal(32, settings.GlobalOffsetY);
                Assert.Null(service.GetLatestFrame());
                control.StartBlock.SetResult();
                await switching;
                Assert.True(analysis.IsStreaming);
                Assert.False(analysis.IsAnyLiveAnalysisActive);
                Assert.Null(analysis.AnalysisPreview);
            }
            finally
            {
                control.StartBlock?.TrySetResult();
                await service.Stop(source);
                settings.GlobalOffsetX = oldX;
                settings.GlobalOffsetY = oldY;
            }
            return true;
        }, CancellationToken.None);
    }
}
