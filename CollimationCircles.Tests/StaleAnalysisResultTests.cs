using Avalonia.Threading;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using OpenCvSharp;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class StaleAnalysisResultTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedAnalysis_DoesNotApplyAfterSourceOrRunChanges(bool changeSource)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var camera = new ControlledCamera();
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var analysis = new CollimationAnalysisViewModel(settings, camera, new ScrewCalibrationViewModel());
            analysis.IsStreaming = true;
            analysis.IsLiveAnalysisActive = true;
            try
            {
                using var frame = new CapturedFrame(new Mat(200, 200, MatType.CV_8UC1, Scalar.Black), 1L);
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel)
                    .GetField("liveAnalysisCts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(analysis)!;
                var analyze = typeof(CollimationAnalysisViewModel)
                    .GetMethod("AnalyzeSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var input = new CollimationAnalysisInput(frame, CollimationAnalysisMode.Star, analysis.IsInsideFocus, 0);
                analyze.Invoke(analysis, [input, cts]);
                frame.Dispose();

                if (changeSource)
                {
                    camera.Current = false;
                }
                else
                {
                    analysis.IsLiveAnalysisActive = false;
                    analysis.IsLiveAnalysisActive = true;
                }

                analysis.LiveResultText = "current result";
                analysis.GuidanceText = "current guidance";
                Dispatcher.UIThread.RunJobs();
                Assert.True(camera.Attempts > 0);
                Assert.Equal("current result", analysis.LiveResultText);
                Assert.Equal("current guidance", analysis.GuidanceText);
                Assert.Null(analysis.AnalysisPreview);
                Assert.Empty(analysis.ScrewInstructions);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CurrentAnalysis_PublishesAfterBorrowedFrameIsDisposed()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var camera = new ControlledCamera();
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var analysis = new CollimationAnalysisViewModel(settings, camera, new ScrewCalibrationViewModel());
            analysis.IsStreaming = true;
            analysis.IsLiveAnalysisActive = true;
            try
            {
                using var frame = new CapturedFrame(new Mat(200, 200, MatType.CV_8UC1, Scalar.Black), 1L);
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel)
                    .GetField("liveAnalysisCts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(analysis)!;
                var analyze = typeof(CollimationAnalysisViewModel)
                    .GetMethod("AnalyzeSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var input = new CollimationAnalysisInput(frame, CollimationAnalysisMode.Star, analysis.IsInsideFocus, 0);
                analyze.Invoke(analysis, [input, cts]);
                frame.Dispose();
                Assert.Throws<ObjectDisposedException>(() => input.Frame);
                Dispatcher.UIThread.RunJobs();
                Assert.True(camera.Attempts > 0);
                Assert.Contains("AnalysisStarNotDetected", analysis.LiveResultText);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FocusChange_ClearsPublishedGuidanceAndRejectsQueuedResultsEvenWhenChangedBack()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var camera = new ControlledCamera();
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var originalFocus = settings.IsInsideFocus;
            var analysis = new CollimationAnalysisViewModel(settings, camera, new ScrewCalibrationViewModel());
            analysis.IsStreaming = true;
            analysis.IsLiveAnalysisActive = true;
            try
            {
                using var frame = new CapturedFrame(new Mat(200, 200, MatType.CV_8UC1, Scalar.Black), 1L);
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel)
                    .GetField("liveAnalysisCts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(analysis)!;
                var analyze = typeof(CollimationAnalysisViewModel)
                    .GetMethod("AnalyzeSnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var input = new CollimationAnalysisInput(frame, CollimationAnalysisMode.Star, originalFocus, 0);
                analyze.Invoke(analysis, [input, cts]);
                analysis.LiveResultText = "old result";
                analysis.GuidanceText = "old guidance";
                analysis.ScrewInstructions.Add(new ScrewInstruction());
                analysis.IsInsideFocus = !originalFocus;
                Assert.Equal(string.Empty, analysis.LiveResultText);
                Assert.Equal(string.Empty, analysis.GuidanceText);
                Assert.Empty(analysis.ScrewInstructions);
                analysis.IsInsideFocus = originalFocus;
                analysis.LiveResultText = "current result";
                analysis.GuidanceText = "current guidance";
                Dispatcher.UIThread.RunJobs();
                Assert.True(camera.Attempts > 0);
                Assert.Equal("current result", analysis.LiveResultText);
                Assert.Equal("current guidance", analysis.GuidanceText);
                Assert.Null(analysis.AnalysisPreview);
                Assert.Empty(analysis.ScrewInstructions);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
                settings.IsInsideFocus = originalFocus;
            }
        }, CancellationToken.None);
    }

    private sealed class ControlledCamera : IAnalysisFrameSource
    {
        public event Action<bool>? StreamingChanged { add { } remove { } }
        public int Binning => 1;
        public bool Current { get; set; } = true;
        public int Attempts { get; private set; }
        public CapturedFrame? Capture() => null;
        public bool TryUseGeneration(long generation, Action action)
        {
            Attempts++;
            if (!Current || generation != 1) return false;
            action();
            return true;
        }
    }
}
