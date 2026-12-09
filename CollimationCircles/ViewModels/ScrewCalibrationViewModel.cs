using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static CollimationCircles.Services.OpticalAxisService;

namespace CollimationCircles.ViewModels
{
    public partial class ScrewCalibrationViewModel : BaseViewModel
    {
        private const int OffsetSamples = 3;
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private const double CalibrationTurn = 0.125;
        private const double MinCalibrationDelta = 0.003;

        private readonly SettingsViewModel settingsViewModel;

        private readonly object offsetLock = new();
        private readonly Queue<(double X, double Y)> recentOffsets = new();
        private List<(double X, double Y)>? screwResponse;
        private List<(double X, double Y)> pendingResponse = [];
        private (double X, double Y)? calibrationBaseline;
        private bool calibratedWithAdvanced;
        private double calibratedRotation;
        private ScrewViewModel? calibratedScrew;
        private CancellationTokenSource? calibrationCancellation;
        private ScrewViewModel? pendingScrew;
        private int pendingScrewCount;
        private double pendingScrewRotation;

        public Func<bool> IsAnyLiveAnalysisActive { get; set; } = () => false;

        public Func<bool> IsAdvancedAnalysisActive { get; set; } = () => false;

        public event Action? CalibrationChanged;

        [ObservableProperty]
        bool isCalibrating;

        [ObservableProperty]
        bool hasCalibration;

        [ObservableProperty]
        string sourceText = string.Empty;

        partial void OnHasCalibrationChanged(bool value) =>
            SourceText = ResSvc.TryGetString(value ? "GuidanceCalibrated" : "GuidanceEstimated");

        [ObservableProperty]
        string calibrationMessage = string.Empty;

        public ScrewCalibrationViewModel()
        {
            settingsViewModel = Ioc.Default.GetRequiredService<SettingsViewModel>();
            SourceText = ResSvc.TryGetString("GuidanceEstimated");
        }

        private string ScrewLabel(int number) => $"{ResSvc.TryGetString("PrimaryScrew")} {number}";

        public void InvalidateIfScrewChanged()
        {
            var screwVM = settingsViewModel.Items.OfType<ScrewViewModel>().FirstOrDefault();
            bool Matches(ScrewViewModel? screw, int count, double rotation) => screwVM is not null
                && ReferenceEquals(screwVM, screw) && screwVM.Count == count && Math.Abs(screwVM.RotationAngle - rotation) < 0.001;
            var response = screwResponse;
            bool completedChanged = response is not null && !Matches(calibratedScrew, response.Count, calibratedRotation);
            bool pendingChanged = IsCalibrating && !Matches(pendingScrew, pendingScrewCount, pendingScrewRotation);
            if (!completedChanged && !pendingChanged) return;

            logger.Info("Calibration invalidated: screw settings changed (count={0}, rotation={1:F1})",
                screwVM?.Count, screwVM?.RotationAngle);
            if (pendingChanged) CancelCalibration();
            if (completedChanged)
            {
                screwResponse = null;
                calibratedScrew = null;
                HasCalibration = false;
                CalibrationChanged?.Invoke();
            }
            CalibrationMessage = ResSvc.TryGetString("CalibrationScrewSettingsChanged");
        }

        internal void CancelForAnalysisChange()
        {
            if (!IsCalibrating) return;
            CancelCalibration();
            logger.Info("Calibration cancelled: live analysis or focus changed, or analysis stopped");
            CalibrationMessage = ResSvc.TryGetString("CalibrationAnalysisChanged");
        }

        public List<(double X, double Y)>? GetResponse(int screwCount, bool advancedActive)
        {
            var response = screwResponse;
            return response is not null && response.Count == screwCount && calibratedWithAdvanced == advancedActive
                ? new List<(double X, double Y)>(response)
                : null;
        }

        internal void RecordOffset(ScrewOffsetMeasurement? measurement)
        {
            lock (offsetLock)
            {
                if (measurement is null)
                {
                    return;
                }

                recentOffsets.Enqueue(measurement.ToCartesian());
                while (recentOffsets.Count > OffsetSamples)
                {
                    recentOffsets.Dequeue();
                }
            }
        }

        private async Task<(double X, double Y)?> MeasureOffsetAsync(CancellationToken cancellationToken)
        {
            lock (offsetLock)
            {
                recentOffsets.Clear();
            }

            for (int i = 0; i < 600; i++)
            {
                await Task.Delay(100, cancellationToken);
                lock (offsetLock)
                {
                    if (recentOffsets.Count >= OffsetSamples)
                    {
                        return (recentOffsets.Average(o => o.X), recentOffsets.Average(o => o.Y));
                    }
                }
            }

            return null;
        }

        [RelayCommand]
        private void StartCalibration()
        {
            var screwVM = settingsViewModel.Items.OfType<ScrewViewModel>().FirstOrDefault();
            if (screwVM is null || !IsAnyLiveAnalysisActive())
            {
                CalibrationMessage = screwVM is null
                    ? ResSvc.TryGetString("CalibrationAddScrewFirst")
                    : ResSvc.TryGetString("CalibrationStartLiveAnalysisFirst");
                return;
            }

            CancelCalibration();
            calibrationCancellation = new CancellationTokenSource();
            pendingScrew = screwVM;
            pendingScrewCount = screwVM.Count;
            pendingScrewRotation = screwVM.RotationAngle;
            pendingResponse = [];
            calibrationBaseline = null;
            logger.Info("Calibration started: screws={0}", screwVM.Count);
            IsCalibrating = true;
            CalibrationMessage = ResSvc.TryGetString("CalibrationDoNotTouch");
        }

        [RelayCommand]
        private async Task CaptureCalibrationAsync()
        {
            var screwVM = settingsViewModel.Items.OfType<ScrewViewModel>().FirstOrDefault();
            if (!IsCalibrating || calibrationCancellation is not { } cancellation || screwVM is null)
            {
                return;
            }

            var token = cancellation.Token;
            CalibrationMessage = ResSvc.TryGetString("CalibrationMeasuring");
            (double X, double Y)? current;
            try
            {
                current = await MeasureOffsetAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            if (token.IsCancellationRequested || !ReferenceEquals(calibrationCancellation, cancellation)) return;
            if (current is null)
            {
                CalibrationMessage = ResSvc.TryGetString("CalibrationNoMeasurement");
                return;
            }

            if (calibrationBaseline is null)
            {
                calibrationBaseline = current;
                logger.Info("Calibration baseline offset=({0:F4},{1:F4})", current.Value.X, current.Value.Y);
                CalibrationMessage = ResSvc.TryGetString("CalibrationTurnFirstScrew").F(ScrewLabel(1));
                return;
            }

            var start = calibrationBaseline.Value;
            double dx = current.Value.X - start.X;
            double dy = current.Value.Y - start.Y;
            if (Math.Sqrt(dx * dx + dy * dy) < MinCalibrationDelta)
            {
                CalibrationMessage = ResSvc.TryGetString("CalibrationNoChange").F(ScrewLabel(pendingResponse.Count + 1));
                return;
            }

            pendingResponse.Add((dx / CalibrationTurn, dy / CalibrationTurn));
            logger.Info("Calibration screw {0}: offset=({1:F4},{2:F4}), delta=({3:F4},{4:F4}), response per turn=({5:F4},{6:F4})",
                pendingResponse.Count, current.Value.X, current.Value.Y, dx, dy, dx / CalibrationTurn, dy / CalibrationTurn);
            calibrationBaseline = current;

            if (pendingResponse.Count < screwVM.Count)
            {
                CalibrationMessage = ResSvc.TryGetString("CalibrationScrewRecorded").F(pendingResponse.Count, ScrewLabel(pendingResponse.Count + 1));
                return;
            }

            if (CalculateCalibratedAdjustments(0.1, 0, pendingResponse) is null)
            {
                CancelCalibration();
                CalibrationMessage = ResSvc.TryGetString("CalibrationScrewsTooSimilar");
                return;
            }

            screwResponse = pendingResponse;
            logger.Info("Calibration complete: advanced={0}, response=[{1}]", IsAdvancedAnalysisActive(),
                string.Join("; ", pendingResponse.Select((r, i) => $"S{i + 1}=({r.X:F4},{r.Y:F4})")));
            calibratedWithAdvanced = IsAdvancedAnalysisActive();
            calibratedRotation = screwVM.RotationAngle;
            calibratedScrew = screwVM;
            CancelCalibration();
            HasCalibration = true;
            CalibrationMessage = ResSvc.TryGetString("CalibrationDone").F(ResSvc.TryGetString("PrimaryScrew"));
            CalibrationChanged?.Invoke();
        }

        [RelayCommand]
        private void CancelCalibration()
        {
            calibrationCancellation?.Cancel();
            calibrationCancellation?.Dispose();
            calibrationCancellation = null;
            pendingScrew = null;
            IsCalibrating = false;
            calibrationBaseline = null;
            pendingResponse = [];
            CalibrationMessage = string.Empty;
        }

        [RelayCommand]
        private void ClearCalibration()
        {
            screwResponse = null;
            calibratedScrew = null;
            logger.Info("Calibration cleared");
            HasCalibration = false;
            CalibrationMessage = string.Empty;
            CalibrationChanged?.Invoke();
        }
    }
}
