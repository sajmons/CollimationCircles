using Avalonia.Media;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class ScrewCalibrationRegressionTests
{
    [Theory]
    [InlineData("replace")]
    [InlineData("remove")]
    [InlineData("reorder")]
    [InlineData("count")]
    [InlineData("rotation")]
    public async Task ChangedSelectedScrew_InvalidatesCompletedCalibration(string change)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var calibration = new ScrewCalibrationViewModel();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(DispatchProxy.Create<ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>(), () => null), calibration);
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Id = "same", Count = 3, RotationAngle = 60 };
                var other = new ScrewViewModel { Id = "same", Count = 3, RotationAngle = 60 };
                settings.Items.Add(screw);
                settings.Items.Add(other);
                SetField(calibration, "screwResponse", new List<(double X, double Y)> { (1, 0), (0, 1), (-1, -1) });
                SetField(calibration, "calibratedScrew", screw);
                SetField(calibration, "calibratedRotation", screw.RotationAngle);
                calibration.HasCalibration = true;

                screw.ItemColor = Colors.Gold;
                Assert.True(calibration.HasCalibration);
                var copy = Assert.IsType<List<(double X, double Y)>>(calibration.GetResponse(3, false));
                copy.Clear();
                Assert.Equal(3, calibration.GetResponse(3, false)!.Count);

                switch (change)
                {
                    case "replace": settings.Items[0] = other; break;
                    case "remove": settings.Items.Remove(screw); break;
                    case "reorder": settings.Items.Move(1, 0); break;
                    case "count": screw.Count = 4; break;
                    case "rotation": screw.RotationAngle = 90; break;
                }

                Assert.False(calibration.HasCalibration);
                Assert.Null(calibration.GetResponse(3, false));
                Assert.Equal("CalibrationScrewSettingsChanged", calibration.CalibrationMessage);
            }
            finally
            {
                calibration.CancelCalibrationCommand.Execute(null);
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("replace")]
    [InlineData("rotation")]
    [InlineData("mode")]
    [InlineData("focus")]
    public async Task InterruptedMeasurement_CannotPublishIntoNewSession(string interruption)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(async () =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var previousFocus = settings.IsInsideFocus;
            var calibration = new ScrewCalibrationViewModel();
            var analysis = new CollimationAnalysisViewModel(settings, new CameraFrameSource(DispatchProxy.Create<ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>(), () => null), calibration);
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Id = "same" };
                settings.Items.Add(screw);
                if (interruption == "focus")
                {
                    analysis.IsStreaming = true;
                    analysis.IsLiveAnalysisActive = true;
                }
                else
                {
                    analysis.IsAnyLiveAnalysisActive = true;
                }
                calibration.StartCalibrationCommand.Execute(null);
                Assert.True(calibration.IsCalibrating);
                var pending = calibration.CaptureCalibrationCommand.ExecuteAsync(null);
                Assert.False(pending.IsCompleted);

                switch (interruption)
                {
                    case "cancel": calibration.CancelCalibrationCommand.Execute(null); break;
                    case "replace": settings.Items[0] = new ScrewViewModel { Id = "same" }; break;
                    case "rotation": screw.RotationAngle += 10; break;
                    case "mode": analysis.IsLiveAnalysisActive = true; break;
                    case "focus": analysis.IsInsideFocus = !analysis.IsInsideFocus; break;
                }
                Assert.False(calibration.IsCalibrating);
                if (interruption is "replace" or "rotation")
                    Assert.Equal("CalibrationScrewSettingsChanged", calibration.CalibrationMessage);
                if (interruption is "mode" or "focus")
                    Assert.Equal("CalibrationAnalysisChanged", calibration.CalibrationMessage);

                analysis.IsAnyLiveAnalysisActive = true;
                calibration.StartCalibrationCommand.Execute(null);
                Assert.True(calibration.IsCalibrating);
                var message = calibration.CalibrationMessage;
                await pending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(calibration.IsCalibrating);
                Assert.False(calibration.HasCalibration);
                Assert.Equal(message, calibration.CalibrationMessage);
                Assert.Null(calibration.GetResponse(3, false));
            }
            finally
            {
                calibration.CancelCalibrationCommand.Execute(null);
                analysis.IsLiveAnalysisActive = false;
                analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
                settings.IsInsideFocus = previousFocus;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RecordOffset_UsesMeasurementAndRetainsLastThreeSamples()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var calibration = new ScrewCalibrationViewModel();
            calibration.RecordOffset(new CollimationCircles.Models.ScrewOffsetMeasurement(9, 0, null));
            calibration.RecordOffset(new CollimationCircles.Models.ScrewOffsetMeasurement(1, 0, null));
            calibration.RecordOffset(null);
            calibration.RecordOffset(new CollimationCircles.Models.ScrewOffsetMeasurement(2, 90, 4));
            calibration.RecordOffset(new CollimationCircles.Models.ScrewOffsetMeasurement(3, 180, null));
            var field = typeof(ScrewCalibrationViewModel).GetField("recentOffsets", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var samples = Assert.IsType<Queue<(double X, double Y)>>(field.GetValue(calibration)).ToArray();
            Assert.Equal(3, samples.Length);
            Assert.Equal(1, samples[0].X, 12);
            Assert.Equal(0, samples[0].Y, 12);
            Assert.Equal(0, samples[1].X, 12);
            Assert.Equal(2, samples[1].Y, 12);
            Assert.Equal(-3, samples[2].X, 12);
            Assert.Equal(0, samples[2].Y, 12);
        }, CancellationToken.None);
    }

    private static void SetField(object target, string name, object value) =>
        typeof(ScrewCalibrationViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
}
