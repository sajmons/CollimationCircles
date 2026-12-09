using Avalonia.Media;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class ScrewSelectionSubscriptionTests
{
    [Theory]
    [InlineData("remove")]
    [InlineData("replace")]
    [InlineData("reset")]
    [InlineData("move")]
    public async Task SelectionChange_IgnoresPreviousScrewAndTracksCurrentOne(string change)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var calibration = new ScrewCalibrationViewModel();
            var analysis = new CollimationAnalysisViewModel(settings,
                new CameraFrameSource(DispatchProxy.Create<ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>(), () => null), calibration);
            try
            {
                settings.Items.Clear();
                var old = new ScrewViewModel { Count = 3, ItemColor = Colors.Gold };
                var current = new ScrewViewModel { Count = 4, ItemColor = Colors.Blue };
                settings.Items.Add(old);
                settings.Items.Add(current);
                analysis.IsAnyLiveAnalysisActive = true;
                typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(analysis, [new ScrewOffsetMeasurement(0.1, 0, null), false]);

                switch (change)
                {
                    case "remove": settings.Items.Remove(old); break;
                    case "replace": settings.Items[0] = new CircleViewModel(); break;
                    case "reset": settings.Items.Clear(); settings.Items.Add(current); break;
                    case "move": settings.Items.Move(1, 0); break;
                }
                Assert.Equal(4, analysis.ScrewInstructions.Count);
                Assert.All(analysis.ScrewInstructions, instruction => Assert.Equal(Colors.Blue, instruction.Color));
                analysis.ScrewInstructions[0].Color = Colors.Red;
                old.RotationAngle += 10;
                old.ItemColor = Colors.Red;
                Assert.Equal(Colors.Red, analysis.ScrewInstructions[0].Color);

                current.ItemColor = Colors.CornflowerBlue;
                Assert.All(analysis.ScrewInstructions, instruction => Assert.Equal(Colors.CornflowerBlue, instruction.Color));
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
    public async Task InitialSelection_TracksExistingScrewAndIgnoresOtherScrews()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            CollimationAnalysisViewModel? analysis = null;
            try
            {
                settings.Items.Clear();
                var selected = new ScrewViewModel { Count = 3, ItemColor = Colors.Gold };
                var other = new ScrewViewModel { Count = 4 };
                settings.Items.Add(selected);
                settings.Items.Add(other);
                analysis = new CollimationAnalysisViewModel(settings,
                    new CameraFrameSource(DispatchProxy.Create<ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>(), () => null), new ScrewCalibrationViewModel());
                analysis.IsAnyLiveAnalysisActive = true;
                typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(analysis, [new ScrewOffsetMeasurement(0.1, 0, null), false]);
                analysis.ScrewInstructions[0].Color = Colors.Red;
                other.RotationAngle += 10;
                Assert.Equal(Colors.Red, analysis.ScrewInstructions[0].Color);
                selected.Count = 4;
                Assert.Equal(4, analysis.ScrewInstructions.Count);
                Assert.All(analysis.ScrewInstructions, instruction => Assert.Equal(Colors.Gold, instruction.Color));
            }
            finally
            {
                if (analysis is not null) analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DuplicateReference_RemainsObservedUntilLastOccurrenceIsRemoved()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var previousItems = settings.Items.ToArray();
            var analysis = new CollimationAnalysisViewModel(settings,
                new CameraFrameSource(DispatchProxy.Create<ICameraService, AnalysisUiRegressionTests.FrameCameraProxy>(), () => null), new ScrewCalibrationViewModel());
            try
            {
                settings.Items.Clear();
                var screw = new ScrewViewModel { Count = 3, ItemColor = Colors.Gold };
                settings.Items.Add(screw);
                settings.Items.Add(screw);
                analysis.IsAnyLiveAnalysisActive = true;
                typeof(CollimationAnalysisViewModel).GetMethod("PostScrewInstructions", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(analysis, [new ScrewOffsetMeasurement(0.1, 0, null), false]);
                settings.Items.RemoveAt(0);
                screw.Count = 4;
                Assert.Equal(4, analysis.ScrewInstructions.Count);
                settings.Items.Clear();
                Assert.Empty(analysis.ScrewInstructions);
                var changes = 0;
                analysis.ScrewInstructions.CollectionChanged += (_, _) => changes++;
                screw.Count = 3;
                Assert.Equal(0, changes);

                settings.Items.Add(screw);
                screw.Count = 4;
                Assert.Equal(4, analysis.ScrewInstructions.Count);
            }
            finally
            {
                analysis.IsAnyLiveAnalysisActive = false;
                settings.Items.Clear();
                foreach (var item in previousItems) settings.Items.Add(item);
            }
        }, CancellationToken.None);
    }
}
