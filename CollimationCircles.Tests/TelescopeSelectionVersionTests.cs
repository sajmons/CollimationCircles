using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.Messaging;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class TelescopeSelectionVersionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selection_RejectsLateResultsAndDoesNotClearNewerBusy(bool endpointAba)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch<bool>(async () =>
        {
            var telescope = new PausedSelection();
            var viewModel = new StreamViewModel(new CameraCommandLifecycleTests.Notifications(), telescope,
                new AlpacaDeviceStatusService(new HttpClient()), new CameraService(new FrameLifecycleTests.FakeControl()));
            var first = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "first", DeviceNumber = 1 };
            var second = new TelescopeMount { ServerAddress = AlpacaServerTestExtensions.TestServerAddress, ServerPort = AlpacaServerTestExtensions.TestServerPort, Name = "second", DeviceNumber = 2 };
            double oldFocal = viewModel.SettingsViewModel.TelescopeFocalLengthMm;
            double oldAperture = viewModel.SettingsViewModel.TelescopeApertureMm;
            try
            {
                viewModel.SelectedTelescopeMount = first;
                await telescope.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var selectionField = typeof(StreamViewModel).GetField("telescopeSelectionTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var firstTask = (Task)selectionField.GetValue(viewModel)!;
                Task? secondTask = null;
                if (endpointAba)
                {
                    first.DeviceNumber = 8;
                    first.DeviceNumber = 1;
                }
                else
                {
                    viewModel.SelectedTelescopeMount = second;
                    await telescope.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    secondTask = (Task)selectionField.GetValue(viewModel)!;
                }
                telescope.First.TrySetResult((1000d, 200d));
                await firstTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(viewModel.IsTelescopeBusy);
                Assert.False(viewModel.TelescopeTracking);
                Assert.False(viewModel.TelescopeParked);
                Assert.Equal(oldFocal, viewModel.SettingsViewModel.TelescopeFocalLengthMm);
                Assert.Equal(oldAperture, viewModel.SettingsViewModel.TelescopeApertureMm);
                if (!endpointAba)
                {
                    telescope.Second.TrySetResult((1500d, 250d));
                    await secondTask!.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(viewModel.IsTelescopeBusy);
                    Assert.Equal(1500d, viewModel.SettingsViewModel.TelescopeFocalLengthMm);
                    Assert.Equal(250d, viewModel.SettingsViewModel.TelescopeApertureMm);
                }

            }
            finally
            {
                telescope.First.TrySetResult((1000d, 200d));
                telescope.Second.TrySetResult((1500d, 250d));
                viewModel.SelectedTelescopeMount = null;
                viewModel.SettingsViewModel.TelescopeFocalLengthMm = oldFocal;
                viewModel.SettingsViewModel.TelescopeApertureMm = oldAperture;
                WeakReferenceMessenger.Default.UnregisterAll(viewModel);
            }
            return true;
        }, CancellationToken.None);
    }

    private sealed class PausedSelection : ITelescopeControlService
    {
        private TelescopeMount? selected;
        public bool PauseMotion { get; set; }
        public bool FirstParked { get; set; } = true;
        public int StopCalls { get; private set; }
        public TaskCompletionSource MotionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseMotion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(double? FocalLengthMm, double? ApertureMm)> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(double? FocalLengthMm, double? ApertureMm)> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) => Task.FromResult(new List<TelescopeMount>());
        public void SelectMount(TelescopeMount mount) => selected = mount;
        public void ClearSelectedMount() => selected = null;
        public Task ReleaseServerAsync(string address, int port)
        {
            if (selected is { } mount && mount.IsOnServer(address, port)) selected = null;
            return Task.CompletedTask;
        }
        public async Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token)
        {
            if (!PauseMotion) return;
            MotionStarted.TrySetResult();
            await ReleaseMotion.Task;
            token.ThrowIfCancellationRequested();
        }
        public Task StopMotion() { StopCalls++; return Task.CompletedTask; }
        public Task<bool> GetTrackingAsync() => Task.FromResult(selected?.DeviceNumber == 1);
        public Task<bool> GetParkedAsync() => Task.FromResult(selected?.DeviceNumber == 1 && FirstParked);
        public async Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync()
        {
            bool first = selected?.DeviceNumber == 1;
            (first ? FirstStarted : SecondStarted).TrySetResult();
            var result = await (first ? First.Task : Second.Task);
            (first ? FirstReturned : SecondReturned).TrySetResult();
            return result;
        }
        public Task SetTrackingAsync(bool tracking) => Task.CompletedTask;
        public Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync() => Task.FromResult<(double?, double?)>((null, null));
        public Task ParkAsync() => Task.CompletedTask;
        public Task UnparkAsync() => Task.CompletedTask;
    }
}
