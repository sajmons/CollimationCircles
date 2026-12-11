using Avalonia.Media;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using OpenCvSharp;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class AnalysisUiRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StarFrame_UpdatesResultsAndGuidance_WhenScrewGeometryAndFocusChange(bool independentSource)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var previousFocus = settings.IsInsideFocus;
            var previousOffsetX = settings.GlobalOffsetX;
            var previousOffsetY = settings.GlobalOffsetY;
            var camera = DispatchProxy.Create<ICameraService, FrameCameraProxy>();
            var cameraSource = (FrameCameraProxy)camera;
            var independent = new AnalysisFrameSource();
            IAnalysisFrameSource source = independentSource ? independent : new CameraFrameSource(camera, () => null);
            void SetFrame(Mat frame)
            {
                if (independentSource) independent.SetFrame(frame);
                else cameraSource.SetFrame(frame);
            }
            var analysis = new CollimationAnalysisViewModel(settings, source, new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Count = 4, RotationAngle = -90, ItemColor = Colors.Gold };
                settings.Items.Add(screw);
                var outside = WaitForResult(analysis, "AnalysisFocusOutside");
                using var frame = StarFrame();
                SetFrame(frame);
                if (independentSource) independent.SetStreaming(true);
                else analysis.IsStreaming = true;
                analysis.IsInsideFocus = false;
                analysis.IsLiveAnalysisActive = true;
                await outside.WaitAsync(TimeSpan.FromSeconds(10));

                if (independentSource)
                {
                    Assert.True(independent.CapturedFrames > 0);
                    Assert.True(independent.GenerationChecks > 0);
                }
                Assert.NotNull(analysis.AnalysisPreview);
                Assert.Equal(200, analysis.AnalysisPreview.PixelSize.Width);
                Assert.Equal(new[] { 1, 2, 3, 4 }, analysis.ScrewInstructions.Select(x => x.Id));
                Assert.All(analysis.ScrewInstructions, x => Assert.Equal(Colors.Gold, x.Color));
                Assert.Contains(analysis.ScrewInstructions, x => x.IsActive);
                Assert.All(analysis.ScrewInstructions, x => Assert.InRange(x.Turns, 0, 0.125));
                var initial = analysis.ScrewInstructions.Select(x => (x.Direction, x.Turns)).ToArray();
                screw.RotationAngle = 90;
                Assert.False(initial.SequenceEqual(analysis.ScrewInstructions.Select(x => (x.Direction, x.Turns))));
                screw.Count = 3;
                Assert.Equal(3, analysis.ScrewInstructions.Count);
                screw.ItemColor = Colors.CornflowerBlue;
                Assert.All(analysis.ScrewInstructions, x => Assert.Equal(Colors.CornflowerBlue, x.Color));

                var inside = WaitForResult(analysis, "AnalysisFocusInside");
                analysis.IsInsideFocus = true;
                SetFrame(frame);
                await inside.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(3, analysis.ScrewInstructions.Count);

                var missing = WaitForResult(analysis, "AnalysisStarNotDetected");
                using var empty = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
                SetFrame(empty);
                await missing.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Empty(analysis.ScrewInstructions);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
                settings.IsInsideFocus = previousFocus;
                settings.GlobalOffsetX = previousOffsetX;
                settings.GlobalOffsetY = previousOffsetY;
                independent.Clear();
                cameraSource.Clear();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OpticalTubeFrame_UpdatesResultsAndGuidanceFromIndependentSource()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var previousOffsetX = settings.GlobalOffsetX;
            var previousOffsetY = settings.GlobalOffsetY;
            var previousPixelSize = settings.CameraPixelSizeUm;
            var source = new AnalysisFrameSource();
            var analysis = new CollimationAnalysisViewModel(settings, source, new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                settings.Items.Add(new ScrewViewModel { Count = 4, RotationAngle = -90, ItemColor = Colors.Gold });
                settings.CameraPixelSizeUm = 0;
                using var image = StarFrame();
                source.SetFrame(image);
                var result = WaitForResult(analysis, "AnalysisRmseHeader");
                source.SetStreaming(true);
                analysis.IsLiveRmseActive = true;
                await result.WaitAsync(TimeSpan.FromSeconds(10));

                Assert.True(source.CapturedFrames > 0);
                Assert.True(source.GenerationChecks > 0);
                Assert.NotNull(analysis.AnalysisPreview);
                Assert.Equal(200, analysis.AnalysisPreview.PixelSize.Width);
                Assert.Equal(new[] { 1, 2, 3, 4 }, analysis.ScrewInstructions.Select(x => x.Id));
                Assert.All(analysis.ScrewInstructions, x => Assert.Equal(Colors.Gold, x.Color));
                Assert.Contains(analysis.ScrewInstructions, x => x.IsActive);
                var measurement = Assert.IsType<ScrewOffsetMeasurement>(typeof(CollimationAnalysisViewModel)
                    .GetField("lastScrewInput", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(analysis));
                Assert.InRange(measurement.Magnitude, 0.15, 0.19);
                Assert.InRange(measurement.OffsetPx!.Value, 9, 11);
                Assert.InRange(measurement.AngleDegrees, -1, 1);
            }
            finally
            {
                analysis.IsLiveRmseActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
                settings.GlobalOffsetX = previousOffsetX;
                settings.GlobalOffsetY = previousOffsetY;
                settings.CameraPixelSizeUm = previousPixelSize;
                source.Clear();
            }
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AnalysisSourceComposition_TracksSelectedCameraBinning()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var stream = Ioc.Default.GetRequiredService<StreamViewModel>();
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var source = Ioc.Default.GetRequiredService<IAnalysisFrameSource>();
            var previousCamera = stream.SelectedCamera;
            var previousCameraName = settings.LastSelectedCamera;
            try
            {
                var camera = new Camera { Name = "test source" };
                var binning = new CameraControl(ControlType.Binning, camera) { Value = 3 };
                camera.Controls.Add(binning);
                stream.SelectedCamera = camera;
                Assert.Equal(3, source.Binning);
                binning.Value = 2;
                Assert.Equal(2, source.Binning);
                stream.SelectedCamera = null;
                Assert.Equal(1, source.Binning);
            }
            finally
            {
                stream.SelectedCamera = previousCamera;
                settings.LastSelectedCamera = previousCameraName;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CameraAdapter_ReadsSelectedCameraBinningWithExistingFallbackAndRounding()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            Camera? selected = null;
            var source = new CameraFrameSource(DispatchProxy.Create<ICameraService, FrameCameraProxy>(), () => selected);
            Assert.Equal(1, source.Binning);
            selected = new Camera();
            Assert.Equal(1, source.Binning);
            var binning = new CameraControl(ControlType.Binning, selected);
            selected.Controls.Add(binning);
            binning.Value = 2.5;
            Assert.Equal(2, source.Binning);
            binning.Value = 3.5;
            Assert.Equal(4, source.Binning);
            binning.Value = 0;
            Assert.Equal(1, source.Binning);
            selected = null;
            Assert.Equal(1, source.Binning);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task IndependentSource_BinningControlsPhysicalScaleAndGuidance()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var previousPixelSize = settings.CameraPixelSizeUm;
            var previousAperture = settings.TelescopeApertureMm;
            var previousFocalLength = settings.TelescopeFocalLengthMm;
            var source = new AnalysisFrameSource();
            var analysis = new CollimationAnalysisViewModel(settings, source, new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                settings.Items.Add(new ScrewViewModel { Count = 4, RotationAngle = -90 });
                settings.CameraPixelSizeUm = 3;
                settings.TelescopeApertureMm = 100;
                settings.TelescopeFocalLengthMm = 1000;
                analysis.IsAnyLiveAnalysisActive = true;
                var fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var pixelSize = typeof(CollimationAnalysisViewModel).GetMethod("GetBinnedPixelUm", fields)!;
                var deadZone = typeof(CollimationAnalysisViewModel).GetMethod("GetDeadZonePx", fields)!;
                var publish = typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", fields)!;
                var measurement = new ScrewOffsetMeasurement(0.1, 0, 60);

                source.Binning = 1;
                Assert.Equal(3, (double)pixelSize.Invoke(analysis, [0])!, 10);
                Assert.Equal(4.88 * 0.55 * 100 / 3, (double)deadZone.Invoke(analysis, [0])!, 10);
                publish.Invoke(analysis, [measurement, false]);
                Assert.All(analysis.ScrewInstructions, instruction => Assert.Equal("Fixed", instruction.Direction));

                source.Binning = 2;
                Assert.Equal(6, (double)pixelSize.Invoke(analysis, [0])!, 10);
                Assert.Equal(4.88 * 0.55 * 100 / 6, (double)deadZone.Invoke(analysis, [0])!, 10);
                publish.Invoke(analysis, [measurement, false]);
                Assert.Contains(analysis.ScrewInstructions, instruction => instruction.Direction != "Fixed");

                // The binning the frame carries wins over the source's current setting.
                Assert.Equal(3, (double)pixelSize.Invoke(analysis, [1])!, 10);
                Assert.Equal(12, (double)pixelSize.Invoke(analysis, [4])!, 10);
            }
            finally
            {
                analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
                settings.CameraPixelSizeUm = previousPixelSize;
                settings.TelescopeApertureMm = previousAperture;
                settings.TelescopeFocalLengthMm = previousFocalLength;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task IndependentSource_ControlsStreamingAndRejectsResultAfterStop()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var source = new AnalysisFrameSource();
            var analysis = new CollimationAnalysisViewModel(settings, source, new ScrewCalibrationViewModel());
            try
            {
                source.SetStreaming(true);
                Assert.True(analysis.IsStreaming);
                analysis.IsLiveAnalysisActive = true;
                Assert.True(analysis.IsStreaming);
                Assert.True(analysis.IsLiveAnalysisActive);

                var fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel).GetField("liveAnalysisCts", fields)!.GetValue(analysis)!;
                using var captured = new CapturedFrame(StarFrame(), 1);
                var input = new CollimationAnalysisInput(captured, CollimationAnalysisMode.Star, analysis.IsInsideFocus, 0);
                typeof(CollimationAnalysisViewModel).GetMethod("AnalyzeSnapshot", fields)!.Invoke(analysis, [input, cts]);

                source.SetStreaming(false);
                source.SetStreaming(true);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.True(analysis.IsStreaming);
                Assert.False(analysis.IsLiveAnalysisActive);
                Assert.False(analysis.IsAnyLiveAnalysisActive);
                Assert.Equal(string.Empty, analysis.LiveResultText);
                Assert.Null(analysis.AnalysisPreview);
                Assert.Empty(analysis.ScrewInstructions);
                Assert.True(source.GenerationChecks > 0);
            }
            finally
            {
                source.SetStreaming(false);
                source.Clear();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CameraAdapter_MapsCameraStateToStreamingEvents()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var camera = DispatchProxy.Create<ICameraService, FrameCameraProxy>();
            var source = new CameraFrameSource(camera, () => null);
            var states = new List<bool>();
            source.StreamingChanged += states.Add;
            foreach (var state in new[] { CameraState.Playing, CameraState.Opening,
                         CameraState.Stopping, CameraState.StopFailed, CameraState.Stopped, CameraState.Playing })
            {
                ((FrameCameraProxy)camera).RaiseState(state);
            }
            Assert.Equal(new[] { true, false, false, false, false, true }, states);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CalibratedGuidance_UpdatesUiAndRecalculatesAfterCalibrationInvalidation()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var calibration = new ScrewCalibrationViewModel();
            var camera = DispatchProxy.Create<ICameraService, FrameCameraProxy>();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(camera, () => null), calibration);
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Count = 3, RotationAngle = -90, ItemColor = Colors.Gold };
                settings.Items.Add(screw);
                var fields = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(ScrewCalibrationViewModel).GetField("screwResponse", fields)!.SetValue(calibration,
                    new List<(double X, double Y)> { (0, 1), (1, 0), (-1, 0) });
                typeof(ScrewCalibrationViewModel).GetField("calibratedScrew", fields)!.SetValue(calibration, screw);
                typeof(ScrewCalibrationViewModel).GetField("calibratedRotation", fields)!.SetValue(calibration, screw.RotationAngle);
                calibration.HasCalibration = true;
                analysis.IsAnyLiveAnalysisActive = true;
                var result = new CollimationCircles.Models.ScrewOffsetMeasurement(0.1, 0, null);
                typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", fields)!.Invoke(analysis, [result, false]);

                Assert.Equal(new[] { "Fixed", "CCW", "Fixed" }, analysis.ScrewInstructions.Select(x => x.Direction));
                Assert.Equal(0.1, analysis.ScrewInstructions[1].Turns, 10);
                Assert.All(analysis.ScrewInstructions, x => Assert.Equal(Colors.Gold, x.Color));
                Assert.Equal("GuidanceTurnOneScrew", analysis.GuidanceText);

                screw.RotationAngle = 90;
                Assert.False(calibration.HasCalibration);
                Assert.Equal("CCW", analysis.ScrewInstructions[0].Direction);
                Assert.Equal(0.125, analysis.ScrewInstructions[0].Turns, 10);
                Assert.Equal("Fixed", analysis.ScrewInstructions[1].Direction);
            }
            finally
            {
                analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task GeometryRefresh_UsesCapturedMeasurementAfterSourceChanges()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var analysis = new CollimationAnalysisViewModel(settings,
                new CameraFrameSource(DispatchProxy.Create<ICameraService, FrameCameraProxy>(), () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Count = 4, RotationAngle = -90, ItemColor = Colors.Gold };
                settings.Items.Add(screw);
                analysis.IsAnyLiveAnalysisActive = true;
                var result = new Dictionary<string, double> { ["ComaMagnitude"] = 0.1, ["ComaAngle"] = 0 };
                var measurement = CollimationCircles.Models.ScrewOffsetMeasurement.FromAnalysis(result);
                typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(analysis, [measurement, false]);
                Assert.Equal("CW", analysis.ScrewInstructions[0].Direction);
                result["ComaMagnitude"] = 0;
                result["ComaAngle"] = 180;
                screw.RotationAngle = 90;
                Assert.Equal("CCW", analysis.ScrewInstructions[0].Direction);
                Assert.Equal(0.125, analysis.ScrewInstructions[0].Turns, 10);
            }
            finally
            {
                analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QueuedFrame_UsesCurrentScrewGeometryAtPublication()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var previousOffsetX = settings.GlobalOffsetX;
            var previousOffsetY = settings.GlobalOffsetY;
            var camera = DispatchProxy.Create<ICameraService, FrameCameraProxy>();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(camera, () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Count = 4, RotationAngle = -90, ItemColor = Colors.Gold };
                settings.Items.Add(screw);
                analysis.IsStreaming = true;
                analysis.IsLiveAnalysisActive = true;
                var fields = BindingFlags.Instance | BindingFlags.NonPublic;
                var cts = (CancellationTokenSource)typeof(CollimationAnalysisViewModel).GetField("liveAnalysisCts", fields)!.GetValue(analysis)!;
                using var captured = new CollimationCircles.Models.CapturedFrame(StarFrame(), 1);
                var input = new CollimationCircles.Models.CollimationAnalysisInput(captured,
                    CollimationCircles.Models.CollimationAnalysisMode.Star, analysis.IsInsideFocus, 0);
                typeof(CollimationAnalysisViewModel).GetMethod("AnalyzeSnapshot", fields)!.Invoke(analysis, [input, cts]);
                screw.Count = 3;
                screw.RotationAngle = 90;
                screw.ItemColor = Colors.CornflowerBlue;
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Contains("AnalysisFocus", analysis.LiveResultText);
                Assert.Equal(new[] { 1, 2, 3 }, analysis.ScrewInstructions.Select(instruction => instruction.Id));
                Assert.All(analysis.ScrewInstructions, instruction => Assert.Equal(Colors.CornflowerBlue, instruction.Color));
                Assert.Contains(analysis.ScrewInstructions, instruction => instruction.IsActive);
            }
            finally
            {
                analysis.IsLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
                settings.GlobalOffsetX = previousOffsetX;
                settings.GlobalOffsetY = previousOffsetY;
            }
        }, CancellationToken.None);
    }

    private static Task WaitForResult(CollimationAnalysisViewModel analysis, string key)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        System.ComponentModel.PropertyChangedEventHandler? handler = null;
        handler = (_, e) =>
        {
            if (e.PropertyName == nameof(analysis.LiveResultText) && analysis.LiveResultText.Contains(key))
            {
                analysis.PropertyChanged -= handler;
                completion.TrySetResult();
            }
        };
        analysis.PropertyChanged += handler;
        return completion.Task;
    }

    private static Mat StarFrame()
    {
        var frame = new Mat(200, 200, MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(frame, new Point(100, 100), 60, Scalar.White, -1);
        Cv2.Circle(frame, new Point(110, 100), 20, Scalar.Black, -1);
        return frame;
    }

    private sealed class AnalysisFrameSource : IAnalysisFrameSource
    {
        public event Action<bool>? StreamingChanged;
        private readonly object gate = new();
        private Mat? pending;
        private int capturedFrames;
        private int generationChecks;

        public int CapturedFrames => Volatile.Read(ref capturedFrames);
        public int GenerationChecks => Volatile.Read(ref generationChecks);
        public int Binning { get; set; } = 1;

        public void SetStreaming(bool streaming) => StreamingChanged?.Invoke(streaming);
        public void SetFrame(Mat frame) { lock (gate) { pending?.Dispose(); pending = frame.Clone(); } }
        public void Clear() { lock (gate) { pending?.Dispose(); pending = null; } }

        public CapturedFrame? Capture()
        {
            lock (gate)
            {
                if (pending is null) return null;
                var frame = pending;
                pending = null;
                Interlocked.Increment(ref capturedFrames);
                return new CapturedFrame(frame, 1);
            }
        }

        public bool TryUseGeneration(long generation, Action action)
        {
            Interlocked.Increment(ref generationChecks);
            if (generation != 1) return false;
            action();
            return true;
        }
    }

    public class FrameCameraProxy : DispatchProxy
    {
        private readonly object gate = new();
        private Mat? pending;
        public void SetFrame(Mat frame) { lock (gate) { pending?.Dispose(); pending = frame.Clone(); } }
        public void Clear() { lock (gate) { pending?.Dispose(); pending = null; } }
        public void RaiseState(CameraState state, bool failed = false) => stateChanged?.Invoke(new CameraStateChange(state, failed));

        private Action<CameraStateChange>? stateChanged;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "add_StateChanged":
                    stateChanged += (Action<CameraStateChange>)args![0]!;
                    return null;
                case "remove_StateChanged":
                    stateChanged -= (Action<CameraStateChange>)args![0]!;
                    return null;
            }

            if (method?.Name == "GetLatestFrame")
            {
                lock (gate)
                {
                    args![0] = 1L;
                    var frame = pending;
                    pending = null;
                    return frame;
                }
            }
            if (method?.Name == "TryUseGeneration")
            {
                ((Action)args![1]!)();
                return true;
            }
            throw new InvalidOperationException($"Unexpected camera call: {method?.Name}");
        }
    }
}
