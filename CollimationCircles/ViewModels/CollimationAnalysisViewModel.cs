using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CollimationCircles.Devices;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.FrameworkDialogs;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static CollimationCircles.Services.ImageAnalysisService;
using static CollimationCircles.Services.OpticalAxisService;
using static CollimationCircles.Services.ClassicCircleDetector;

namespace CollimationCircles.ViewModels
{
    public partial class CollimationAnalysisViewModel : BaseViewModel
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private const int AnalysisIntervalMs = 200;
        private const double MinArrowLength = 40;

        private readonly SettingsViewModel settingsViewModel;
        private readonly IAnalysisFrameSource frameSource;
        private readonly ScrewCalibrationViewModel calibration;

        [ObservableProperty]
        private ObservableCollection<ScrewInstruction> screwInstructions = [];

        [ObservableProperty]
        bool isStreaming = false;

        [ObservableProperty]
        bool isCalibrating = false;

        [ObservableProperty]
        bool isLiveAnalysisActive = false;

        [ObservableProperty]
        bool isLiveRmseActive = false;

        [ObservableProperty]
        bool isInsideFocus;

        private long focusRevision;

        // The disc radius must change by this fraction after a focuser move before the focus side is inferred from it.
        private const double FocusSideMinRadiusChange = 0.05;
        private static readonly TimeSpan FocusSideProbeLifetime = TimeSpan.FromSeconds(30);

        private sealed class FocusSideProbe(FocuserDirection direction, double radius, int binning)
        {
            public FocuserDirection Direction { get; } = direction;
            public double Radius { get; } = radius;
            public int Binning { get; } = binning;
            public DateTime Deadline { get; set; } = DateTime.MaxValue;
        }

        // Star radius of the latest frame captured while the focuser was at rest.
        private (double Radius, int Binning)? lastStar;
        private FocusSideProbe? focusProbe;
        // Frames up to this sequence may have been exposed while the focuser was still moving.
        private long settleSequence;

        partial void OnIsInsideFocusChanged(bool value)
        {
            focusProbe = null;
            focusRevision++;
            settingsViewModel.IsInsideFocus = value;
            logger.Info("Focus side changed: {0}", value ? "inside focus" : "outside focus");
            if (IsLiveAnalysisActive)
            {
                calibration.CancelForAnalysisChange();
                LiveResultText = string.Empty;
                SetAnalysisPreview(null);
                GuidanceText = string.Empty;
                ScrewInstructions.Clear();
                lastScrewInput = null;
            }
        }

        [ObservableProperty]
        bool isAnyLiveAnalysisActive = false;

        [ObservableProperty]
        string liveResultText = string.Empty;

        [ObservableProperty]
        Bitmap? analysisPreview;

        private CancellationTokenSource? liveAnalysisCts;

        public CollimationAnalysisViewModel() : this(
            Ioc.Default.GetRequiredService<SettingsViewModel>(),
            Ioc.Default.GetRequiredService<IAnalysisFrameSource>(),
            Ioc.Default.GetRequiredService<ScrewCalibrationViewModel>(),
            Ioc.Default.GetService<IFocuserMoveSource>())
        {
        }

        internal CollimationAnalysisViewModel(SettingsViewModel settingsViewModel, IAnalysisFrameSource frameSource, ScrewCalibrationViewModel calibration, IFocuserMoveSource? focuserMoves = null)
        {
            this.settingsViewModel = settingsViewModel;
            this.frameSource = frameSource;
            this.calibration = calibration;
            if (focuserMoves is not null)
            {
                focuserMoves.MoveStarting += OnFocuserMoveStarting;
                focuserMoves.MoveFinished += OnFocuserMoveFinished;
            }
            isInsideFocus = settingsViewModel.IsInsideFocus;
            calibration.IsAnyLiveAnalysisActive = () => IsAnyLiveAnalysisActive;
            calibration.IsAdvancedAnalysisActive = () => IsLiveAnalysisActive;
            calibration.CalibrationChanged += RefreshScrewInstructions;
            calibration.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ScrewCalibrationViewModel.IsCalibrating))
                {
                    IsCalibrating = calibration.IsCalibrating;
                }
            };

            settingsViewModel.Items.CollectionChanged += OnItemsChanged;
            BindSelectedScrew();

            frameSource.StreamingChanged += streaming =>
            {
                IsStreaming = streaming;
                if (!streaming)
                {
                    IsLiveAnalysisActive = false;
                    IsLiveRmseActive = false;
                }
            };
        }

        const bool IsGuidedMode = true;

        [ObservableProperty]
        string guidanceText = string.Empty;
        private ScrewOffsetMeasurement? lastScrewInput;
        private ScrewViewModel? selectedScrew;

        private static bool IsScrewSetting(string? name) =>
            name is nameof(CollimationHelper.Count) or nameof(CollimationHelper.RotationAngle) or nameof(CollimationHelper.ItemColor);

        private void BindSelectedScrew()
        {
            var current = settingsViewModel.Items.OfType<ScrewViewModel>().FirstOrDefault();
            if (ReferenceEquals(selectedScrew, current)) return;
            if (selectedScrew is not null) selectedScrew.PropertyChanged -= OnScrewPropertyChanged;
            selectedScrew = current;
            if (selectedScrew is not null) selectedScrew.PropertyChanged += OnScrewPropertyChanged;
        }

        private void OnScrewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (ReferenceEquals(sender, selectedScrew) && IsScrewSetting(e.PropertyName))
            {
                calibration.InvalidateIfScrewChanged();
                RefreshScrewInstructions();
            }
        }

        private void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            BindSelectedScrew();
            calibration.InvalidateIfScrewChanged();
            RefreshScrewInstructions();
        }

        private void RefreshScrewInstructions()
        {
            if (IsAnyLiveAnalysisActive)
            {
                PostScrewInstructions(lastScrewInput, record: false);
            }
        }

        partial void OnIsLiveAnalysisActiveChanged(bool value)
        {
            if (value && IsLiveRmseActive)
            {
                IsLiveRmseActive = false;
            }

            HandleModeSwitch(value || IsLiveRmseActive);
        }

        partial void OnIsLiveRmseActiveChanged(bool value)
        {
            if (value && IsLiveAnalysisActive)
            {
                IsLiveAnalysisActive = false;
            }

            HandleModeSwitch(value || IsLiveAnalysisActive);
        }

        private bool overlaysAligned;

        private void AutoAlignOverlays(OverlayAlignment? data)
        {
            if (overlaysAligned || data is null || data.ImageWidth <= 0 || data.ImageHeight <= 0)
            {
                return;
            }

            double cx = data.CenterX, cy = data.CenterY;
            double imgW = data.ImageWidth, imgH = data.ImageHeight;
            overlaysAligned = true;
            double viewW = settingsViewModel.DockInMainWindow
                ? settingsViewModel.MainWindowWidth - settingsViewModel.SettingsWindowWidth / 2 + 9
                : settingsViewModel.MainWindowWidth;
            double viewH = settingsViewModel.MainWindowHeight;
            double uniform = Math.Min(viewW / imgW, viewH / imgH);
            int offX = (int)Math.Round((cx - imgW / 2) * uniform);
            int offY = (int)Math.Round((cy - imgH / 2) * uniform);
            logger.Info($"Auto-align overlays: center=({cx:F1},{cy:F1}) image={imgW}x{imgH} view={viewW:F0}x{viewH:F0} offset=({offX},{offY})");

            // Called on the UI thread inside the source-generation guard; do not defer these writes.
            settingsViewModel.GlobalOffsetX = Math.Clamp(offX, settingsViewModel.OffsetMin, settingsViewModel.OffsetMax);
            settingsViewModel.GlobalOffsetY = Math.Clamp(offY, settingsViewModel.OffsetMin, settingsViewModel.OffsetMax);
        }

        private void HandleModeSwitch(bool anyActive)
        {
            focusProbe = null;
            lastStar = null;
            calibration.CancelForAnalysisChange();
            liveAnalysisCts?.Cancel();
            liveAnalysisCts = null;
            overlaysAligned = false;
            IsAnyLiveAnalysisActive = anyActive;
            if (anyActive && !IsStreaming)
            {
                IsLiveAnalysisActive = false;
                IsLiveRmseActive = false;
                return;
            }

            LiveResultText = string.Empty;
            SetAnalysisPreview(null);
            GuidanceText = string.Empty;
            ScrewInstructions.Clear();
            lastScrewInput = null;
            if (anyActive)
            {
                var cts = liveAnalysisCts = new CancellationTokenSource();
                _ = Task.Run(() => LiveAnalysisLoop(cts));
            }
        }

        private void OnFocuserMoveStarting(FocuserDirection direction)
        {
            focusProbe = IsLiveAnalysisActive && !IsCalibrating && lastStar is { } star
                ? new FocusSideProbe(direction, star.Radius, star.Binning)
                : null;
            lastStar = null;
            settleSequence = long.MaxValue;
        }

        private void OnFocuserMoveFinished(FocuserDirection direction, bool completed)
        {
            long sequence = 0;
            try
            {
                using var frame = frameSource.Capture();
                sequence = frame?.Sequence ?? 0;
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Could not read the latest frame sequence after a focuser move.");
            }

            // The frame after the latest one may have been exposed before the move ended, so only later frames count.
            settleSequence = sequence > 0 ? sequence + 2 : 0;
            if (!completed || sequence <= 0)
            {
                focusProbe = null;
            }
            else if (focusProbe is not null)
            {
                focusProbe.Deadline = DateTime.UtcNow + FocusSideProbeLifetime;
            }
        }

        // Moving the focuser out shrinks the disc when it is inside focus and grows it when outside focus; moving in does the opposite.
        // Returns true when the focus side was changed.
        private bool TrackFocusSide(CollimationAnalysisResult result)
        {
            if (result.Mode != CollimationAnalysisMode.Star || result.FrameSequence < settleSequence) return false;
            if (result.StarRadiusPx is not { } radius)
            {
                lastStar = null;
                return false;
            }

            lastStar = (radius, result.Binning);
            var probe = focusProbe;
            if (probe is null) return false;
            if (DateTime.UtcNow > probe.Deadline || IsCalibrating)
            {
                focusProbe = null;
                return false;
            }

            if (probe.Binning != result.Binning)
            {
                focusProbe = null;
                return false;
            }

            double ratio = radius / probe.Radius;
            if (ratio > 1 - FocusSideMinRadiusChange && ratio < 1 + FocusSideMinRadiusChange)
            {
                focusProbe = null;
                logger.Info("Focus side not inferred: star radius changed by only {0:P1} after moving the focuser {1}.", ratio - 1, probe.Direction);
                return false;
            }

            focusProbe = null;
            bool shrank = ratio < 1;
            bool inside = (probe.Direction == FocuserDirection.Outward) == shrank;
            logger.Info("Focus side inferred: star radius {0:F1} -> {1:F1} px after moving the focuser {2}, so {3}.",
                probe.Radius, radius, probe.Direction, inside ? "inside focus" : "outside focus");
            if (inside == IsInsideFocus) return false;
            IsInsideFocus = inside;
            return true;
        }

        private void SetAnalysisPreview(Bitmap? preview)
        {
            var previous = AnalysisPreview;
            AnalysisPreview = preview;
            previous?.Dispose();
        }

        private async Task LiveAnalysisLoop(CancellationTokenSource cts)
        {
            var token = cts.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var parameters = await Dispatcher.UIThread.InvokeAsync(() =>
                            (Advanced: IsLiveAnalysisActive, InsideFocus: IsInsideFocus, FocusRevision: focusRevision));
                        using var frame = frameSource.Capture();
                        if (frame is not null)
                        {
                            var input = new CollimationAnalysisInput(frame,
                                parameters.Advanced ? CollimationAnalysisMode.Star : CollimationAnalysisMode.OpticalTube,
                                parameters.InsideFocus, parameters.FocusRevision);
                            AnalyzeSnapshot(input, cts);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Error(ex, "Error in Live Analysis Loop");
                    }

                    try { await Task.Delay(AnalysisIntervalMs, token); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                cts.Dispose();
            }
        }

        private void AnalyzeSnapshot(CollimationAnalysisInput input, CancellationTokenSource cts)
        {
            var frame = input.Frame;
            using var image = new Mat();
            switch (frame.Channels())
            {
                case 1:
                    Cv2.CvtColor(frame, image, ColorConversionCodes.GRAY2BGR);
                    break;
                case 3:
                    frame.CopyTo(image);
                    break;
                case 4:
                    Cv2.CvtColor(frame, image, ColorConversionCodes.BGRA2BGR);
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported analysis frame channel count: {frame.Channels()}");
            }

            Mat? overlay = null;
            Bitmap? bitmap = null;
            try
            {
                CollimationAnalysisResult result;
                if (input.Mode == CollimationAnalysisMode.Star)
                {
                    var advanced = RunAdvancedAnalysis(image, input);
                    result = advanced.Result;
                    overlay = advanced.Image;
                }
                else
                {
                    var rmse = RunRmseAnalysis(image, input);
                    result = rmse.Result;
                    overlay = rmse.Image;
                }

                if (overlay != null)
                {
                    var preview = new WriteableBitmap(
                        new Avalonia.PixelSize(overlay.Width, overlay.Height),
                        new Avalonia.Vector(96, 96),
                        Avalonia.Platform.PixelFormat.Bgra8888,
                        Avalonia.Platform.AlphaFormat.Unpremul);
                    bitmap = preview;
                    using (var buffer = preview.Lock())
                    using (var target = Mat.FromPixelData(overlay.Height, overlay.Width, MatType.CV_8UC4, buffer.Address, buffer.RowBytes))
                    {
                        overlay.CopyTo(target);
                    }
                }

                var postedBitmap = bitmap;
                Dispatcher.UIThread.Post(() =>
                {
                    var applied = false;
                    try
                    {
                        frameSource.TryUseGeneration(result.SourceGeneration, () =>
                        {
                            if (!ReferenceEquals(liveAnalysisCts, cts) || cts.IsCancellationRequested
                                || (result.Mode == CollimationAnalysisMode.Star && result.FocusRevision != focusRevision)) return;
                            // A changed focus side invalidates this frame's guidance; the next frame is analyzed with the new side.
                            if (TrackFocusSide(result)) return;
                            AutoAlignOverlays(result.Alignment);
                            appliedFrameBinning = result.Binning;
                            PostScrewInstructions(result.Measurement);
                            LiveResultText = result.Description;
                            SetAnalysisPreview(postedBitmap);
                            applied = true;
                        });
                    }
                    finally
                    {
                        if (!applied) postedBitmap?.Dispose();
                    }
                });
                bitmap = null;
            }
            finally
            {
                bitmap?.Dispose();
                overlay?.Dispose();
            }
        }

        private string lastGuidanceLog = string.Empty;

        private void LogGuidance(ScrewOffsetMeasurement measurement, ScrewGuidanceGeometry screw, bool calibrated, List<ScrewAdjustment> adjustments, string guidance)
        {
            double mag = measurement.Magnitude;
            double ang = measurement.AngleDegrees;
            double rad = ang * Math.PI / 180.0;
            string adj = string.Join(", ", adjustments.Select(a => $"S{a.Id}={a.Direction} {a.Turns:F3}"));
            string signature = $"{calibrated}|{adj}|{guidance}";
            if (signature == lastGuidanceLog)
            {
                return;
            }

            lastGuidanceLog = signature;
            logger.Info("Guidance: mode={0}, source={1}, offset magnitude={2:F4}, angle={3:F1} deg, offset=({4:F4},{5:F4}), screws={6}, rotation={7:F1}, adjustments=[{8}], text=\"{9}\"",
                IsLiveAnalysisActive ? (IsInsideFocus ? "advanced/inside" : "advanced/outside") : "rmse",
                calibrated ? "calibrated" : "geometric-estimate",
                mag, ang, mag * Math.Cos(rad), mag * Math.Sin(rad),
                screw.Count, screw.RotationAngle, adj, guidance);
        }

        // Binning of the frame whose measurement is being shown, so a later setting change does not rescale it.
        private int appliedFrameBinning;

        private void PostScrewInstructions(ScrewOffsetMeasurement? measurement, bool record = true)
        {
            lastScrewInput = measurement;
            if (record)
            {
                calibration.RecordOffset(measurement);
            }
            var screwVM = settingsViewModel.Items.OfType<ScrewViewModel>().FirstOrDefault();
            if (screwVM is null || measurement is null)
            {
                GuidanceText = string.Empty;
                ScrewInstructions.Clear();
                return;
            }

            var screw = new ScrewGuidanceGeometry(screwVM.Count, screwVM.RotationAngle, screwVM.ItemColor);
            var response = calibration.GetResponse(screw.Count, IsLiveAnalysisActive);
            var context = new ScrewGuidanceContext(IsGuidedMode && measurement.OffsetPx.HasValue ? GetDeadZonePx(appliedFrameBinning) : 0,
                screw.Count, screw.RotationAngle, response, IsGuidedMode);
            var input = new ScrewGuidanceInput(measurement.Magnitude, measurement.AngleDegrees,
                measurement.OffsetPx, context);
            var adjustments = ScrewGuidanceCalculator.Calculate(input);

            string guidance = string.Empty;
            if (IsGuidedMode)
            {
                var activeIds = adjustments.Where(a => a.Direction != "Fixed").Select(a => a.Id).ToList();
                guidance = activeIds.Count switch
                {
                    0 => ResSvc.TryGetString("GuidanceMinimal"),
                    1 => ResSvc.TryGetString("GuidanceTurnOneScrew").F(activeIds[0]),
                    _ => ResSvc.TryGetString("GuidanceTurnMultipleScrews").F(string.Join($" {ResSvc.TryGetString("And")} ", activeIds))
                };
            }

            var finalAdjustments = adjustments;
            LogGuidance(measurement, screw, response is not null, finalAdjustments, guidance);
            GuidanceText = guidance;
            UpdateScrewInstructions(finalAdjustments, screw.Color);
        }

        private static Options CreateCircleOptions() => new() { DoNormalize = true, DoGaussianBlur = true, DoThreshold = true, DoEdge = true };

        private (CollimationAnalysisResult Result, Mat Image) RunAdvancedAnalysis(Mat image, CollimationAnalysisInput input)
        {
            var (wavefront, classicCircles) = StarFrameAnalyzer.Analyze(image, input.IsInsideFocus);

            Mat drawImage = new(image.Height, image.Width, MatType.CV_8UC4, Scalar.All(0));

            foreach (var c in classicCircles)
            {
                Cv2.Circle(drawImage, new Point(c.X, c.Y), c.Radius, new Scalar(0, 255, 255, 255), 1, LineTypes.AntiAlias);
            }

            if (wavefront != null)
            {
                double x = wavefront.GeometricX;
                double y = wavefront.GeometricY;
                double radius = wavefront.Radius;
                var cyan = new Scalar(255, 255, 0, 255);
                Cv2.Circle(drawImage, new Point((int)x, (int)y), (int)Math.Round(radius), cyan, 2, LineTypes.AntiAlias);
                DrawAlignmentMarkers(drawImage, new Point((int)x, (int)y), new Point((int)wavefront.CentroidX, (int)wavefront.CentroidY),
                    wavefront.ComaMagnitude, ResSvc.TryGetString(input.IsInsideFocus ? "OverlayInsideFocus" : "OverlayOutsideFocus").F(wavefront.ComaMagnitude * 100, wavefront.ComaAngle), ScaleOf(image));
            }

            var alignment = wavefront is null ? null : new OverlayAlignment(
                wavefront.GeometricX, wavefront.GeometricY, image.Width, image.Height);
            var result = new CollimationAnalysisResult(input, DescribeAdvancedResult(wavefront), wavefront?.Offset, alignment, wavefront?.Radius);
            return (result, drawImage);
        }

        // The binning the frame was captured with wins; the source's current setting is only the fallback for sources that do not report it.
        private int EffectiveBinning(int frameBinning) => frameBinning > 0 ? frameBinning : frameSource.Binning;

        private double GetBinnedPixelUm(int frameBinning) => settingsViewModel.CameraPixelSizeUm * EffectiveBinning(frameBinning);

        private double GetDeadZonePx(int frameBinning)
        {
            double deadZone = 1.0;
            double pixelUm = GetBinnedPixelUm(frameBinning);
            if (pixelUm > 0 && settingsViewModel.TelescopeApertureMm > 0 && settingsViewModel.TelescopeFocalLengthMm > 0)
            {
                double fRatio = settingsViewModel.TelescopeFocalLengthMm / settingsViewModel.TelescopeApertureMm;
                double toleranceUm = 4.88 * 0.55 * fRatio * fRatio;
                deadZone = Math.Max(deadZone, toleranceUm / pixelUm);
            }

            return deadZone;
        }

        private string DescribeOffsetScale(double offsetPx, int frameBinning)
        {
            string text = "\n" + ResSvc.TryGetString("AnalysisOffsetPx").F(offsetPx);
            double pixelUm = GetBinnedPixelUm(frameBinning);
            if (pixelUm > 0)
            {
                text += " " + ResSvc.TryGetString("AnalysisOffsetMm").F(offsetPx * pixelUm / 1000.0);
                if (settingsViewModel.TelescopeFocalLengthMm > 0)
                {
                    text += $", {offsetPx * 206.265 * pixelUm / settingsViewModel.TelescopeFocalLengthMm:F1} {ResSvc.TryGetString("AnalysisArcsecUnit")}";
                }
            }

            text += "\n" + ResSvc.TryGetString("AnalysisDeadZone").F(GetDeadZonePx(frameBinning));
            return text;
        }

        private (CollimationAnalysisResult Result, Mat Image) RunRmseAnalysis(Mat image, CollimationAnalysisInput input)
        {
            var options = CreateCircleOptions();
            var circles = Detect(image);

            Mat drawnImage = new(image.Height, image.Width, MatType.CV_8UC4, Scalar.All(0));
            var analysis = AnalyzeResult(drawnImage, circles, options);

            string desc = $"--- {ResSvc.TryGetString("AnalysisRmseHeader")} ---\n" +
                         ResSvc.TryGetString("AnalysisCircles").F(analysis.CircleCount) + "\n" +
                         ResSvc.TryGetString("AnalysisRmsePx").F(analysis.CenterRMSE) + "\n" +
                         ResSvc.TryGetString("AnalysisRmsePercent").F(analysis.CenterRMSEPercent) + "\n" +
                         "------------------------";

            var geometry = OpticalTubeGeometry.Calculate(circles, image.Width, image.Height);
            if (geometry is null)
            {
                desc += "\n" + ResSvc.TryGetString("AnalysisNotEnoughCircles").F(circles.Count);
            }
            else
            {
                double magnitude = geometry.Magnitude;
                double angle = geometry.AngleDegrees;
                double offsetPx = geometry.OffsetPx;
                desc += "\n" + ResSvc.TryGetString("AnalysisInnerOuterOffset").F(magnitude * 100) + "\n" + ResSvc.TryGetString("AnalysisOffsetAngle").F(angle);
                desc += DescribeOffsetScale(offsetPx, input.Binning);
                var outer = new Point(geometry.OuterX, geometry.OuterY);
                var inner = new Point(geometry.InnerX, geometry.InnerY);
                Cv2.Line(drawnImage, outer, inner, new Scalar(0, 255, 0, 255), 2, LineTypes.AntiAlias);

                DrawAlignmentMarkers(drawnImage, outer, inner, magnitude,
                    ResSvc.TryGetString("OverlayRmse").F(analysis.CenterRMSEPercent, angle), ScaleOf(image));
            }

            return (new CollimationAnalysisResult(input, desc, geometry?.Measurement, geometry?.Alignment), drawnImage);
        }

        private static void DrawAlignmentMarkers(Mat img, Point target, Point marker, double magnitude, string label, double s)
        {
            bool nearlyAligned = magnitude * 100 < 1.0;
            var markColor = nearlyAligned ? new Scalar(0, 255, 0, 255) : new Scalar(0, 165, 255, 255);
            var targetColor = new Scalar(255, 255, 0, 255);

            int arm = (int)Math.Round(14 * s);
            Cv2.Line(img, new Point(target.X - arm, target.Y), new Point(target.X + arm, target.Y), targetColor, 2, LineTypes.AntiAlias);
            Cv2.Line(img, new Point(target.X, target.Y - arm), new Point(target.X, target.Y + arm), targetColor, 2, LineTypes.AntiAlias);
            Cv2.Circle(img, target, (int)Math.Round(8 * s), targetColor, 2, LineTypes.AntiAlias);

            Cv2.Circle(img, marker, (int)Math.Round(10 * s), markColor, 2, LineTypes.AntiAlias);
            Cv2.Circle(img, marker, Math.Max(2, (int)Math.Round(2 * s)), markColor, -1, LineTypes.AntiAlias);

            double fontScale = 0.5 * s;
            int thickness = Math.Max(1, (int)Math.Round(s));
            var textSize = Cv2.GetTextSize(label, HersheyFonts.HersheySimplex, fontScale, thickness, out int baseline);
            int tx = Math.Clamp(marker.X + (int)Math.Round(14 * s), 4, Math.Max(4, img.Width - textSize.Width - 4));
            int ty = Math.Clamp(marker.Y - (int)Math.Round(14 * s), textSize.Height + 4, img.Height - 4);
            Cv2.Rectangle(img, new Point(tx - 3, ty - textSize.Height - 3), new Point(tx + textSize.Width + 3, ty + baseline + 1), new Scalar(0, 0, 0, 200), -1);
            Cv2.PutText(img, label, new Point(tx, ty), HersheyFonts.HersheySimplex, fontScale, markColor, thickness, LineTypes.AntiAlias);
        }        

        private string DescribeAdvancedResult(StarWavefront? wavefront)
        {
            if (wavefront is null)
            {
                return ResSvc.TryGetString("AnalysisStarNotDetected") + "\n";
            }

            return ResSvc.TryGetString(wavefront.InsideFocus ? "AnalysisFocusInside" : "AnalysisFocusOutside") + "\n" +
                   ResSvc.TryGetString("AnalysisDiscRadius").F(wavefront.Radius) + "\n" +
                   ResSvc.TryGetString("AnalysisShadowOffset").F(wavefront.ComaMagnitude * 100) + "\n" +
                   ResSvc.TryGetString("AnalysisOffsetAngle").F(wavefront.ComaAngle) + "\n";
        }

        private void UpdateScrewInstructions(List<ScrewAdjustment> adjustments, Color color)
        {
            if (ScrewInstructions.Count != adjustments.Count)
            {
                ScrewInstructions.Clear();
                foreach (var adj in adjustments)
                {
                    ScrewInstructions.Add(new ScrewInstruction { Id = adj.Id });
                }
            }

            for (int i = 0; i < adjustments.Count; i++)
            {
                ScrewInstructions[i].Color = color;
                ScrewInstructions[i].Direction = adjustments[i].Direction;
                ScrewInstructions[i].Turns = adjustments[i].Turns;
            }
        }        
    }

    public partial class ScrewInstruction : ObservableObject
    {
        [ObservableProperty]
        private int id;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayText))]
        [NotifyPropertyChangedFor(nameof(IsActive))]
        private string direction = string.Empty;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayText))]
        [NotifyPropertyChangedFor(nameof(IsActive))]
        private double turns;
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(Brush))]
        private Color color;

        public IBrush Brush => new SolidColorBrush(Color);

        public bool IsActive => Direction != "Fixed" && Turns * 360.0 >= 2;

        public string DisplayText => FormatTurns(Direction, Turns);

        private static string FormatTurns(string direction, double turns)
        {
            var res = Ioc.Default.GetRequiredService<IResourceService>();
            const int steps = 16;
            double exactDegrees = turns * 360.0;
            if (direction == "Fixed" || exactDegrees < 2)
            {
                return res.TryGetString("ScrewLocked");
            }

            string way = res.TryGetString(direction == "CW" ? "ScrewClockwise" : "ScrewCounterclockwise");
            int sixteenths = (int)Math.Round(turns * steps);
            if (sixteenths == 0)
            {
                return $"{way} {res.TryGetString("ScrewSmallNudge").F(exactDegrees)}";
            }
            int whole = sixteenths / steps;
            int rest = sixteenths % steps;

            string amount;
            if (rest == 0)
            {
                amount = whole.ToString();
            }
            else
            {
                int gcd = Gcd(rest, steps);
                string frac = $"{rest / gcd}/{steps / gcd}";
                amount = whole > 0 ? $"{whole} {frac}" : frac;
            }

            double degrees = sixteenths * 360.0 / steps;
            string unit = res.TryGetString(sixteenths <= steps ? "TurnSingular" : "TurnPlural");
            return $"{way} {amount} {unit} {res.TryGetString("ScrewApproxDegrees").F(degrees)}";
        }

        private static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
    }
}
