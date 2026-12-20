using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CollimationCircles.Messages;
using CollimationCircles.Services.ScreenCapturing;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System;
using Mat = OpenCvSharp.Mat;

namespace CollimationCircles.Views
{
    public partial class StreamView : Window, IScreenCaptureTarget
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
                
        private readonly Grid? frameGrid;
        private readonly Image? frameImage;
        private readonly Control? analysisOverlay;
        private readonly SettingsViewModel svm;
        private readonly ICameraService cameraService;

        private WriteableBitmap? bitmap;
        private PixelSize? frameSize;
        private bool closed;
        private bool raising;
        private Window? mainWindow;
        private readonly PendingFrameRenderQueue renderQueue = new();

        public StreamView()
        {
            InitializeComponent();
            svm = Ioc.Default.GetRequiredService<SettingsViewModel>();
            cameraService = Ioc.Default.GetRequiredService<ICameraService>();
            DataContext = Ioc.Default.GetRequiredService<CollimationAnalysisViewModel>();
                        
            frameGrid = this.Get<Grid>("FrameGrid");
            frameImage = this.Get<Image>("FrameImage");
            analysisOverlay = this.Get<Control>("AnalysisOverlay");
            frameGrid.SizeChanged += OnFrameGridSizeChanged;

            Topmost = svm.AlwaysOnTop;

            WeakReferenceMessenger.Default.Register<SettingsChangedMessage>(this, (r, m) =>
            {
                Topmost = m.Value.AlwaysOnTop;
                UpdateWindowPosition();
            });

            cameraService.StateChanged += OnCameraStateChanged;
            cameraService.FrameReceived += OnFrameReceived;

            Opened += WebCamStreamWindow_Opened;
            Closed += StreamView_Closed;
            Activated += OnWindowActivated;
        }

        private Window? GetMainWindow() =>
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

        private void OnWindowActivated(object? sender, EventArgs e) => RaiseWithMainWindow();

        // Keeps both windows in the same z-order band with the main window (drawing overlay) above this one.
        private void RaiseWithMainWindow()
        {
            if (raising || closed) return;

            raising = true;
            try
            {
                var topmost = svm.AlwaysOnTop;
                foreach (var window in new Window?[] { this, GetMainWindow() })
                {
                    if (window is null) continue;
                    window.Topmost = !topmost;
                    window.Topmost = topmost;
                }
            }
            finally
            {
                raising = false;
            }
        }

        private void OnCameraStateChanged(CameraStateChange change)
        {
            if (change.State is CameraState.Opening or CameraState.Stopping or CameraState.StopFailed or CameraState.Stopped)
            {
                renderQueue.Clear();
                frameSize = null;
                if (frameImage is not null) frameImage.Source = null;
                if (frameGrid is not null) frameGrid.IsVisible = false;
                bitmap?.Dispose();
                bitmap = null;
            }
        }

        private void OnFrameReceived(CameraFrameNotice notice)
        {
            var size = new PixelSize(notice.Image.Width, notice.Image.Height);
            var frame = notice.Display ? notice.Image.Clone() : null;
            if (renderQueue.Enqueue(new PendingFrameRenderQueue.Item(frame, size, notice.Generation)))
            {
                Dispatcher.UIThread.Post(RenderPendingFrame, DispatcherPriority.Render);
            }
        }

        private void StreamView_Closed(object? sender, EventArgs e)
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            Activated -= OnWindowActivated;
            if (mainWindow is not null) mainWindow.Activated -= OnWindowActivated;
            mainWindow = null;
            cameraService.StateChanged -= OnCameraStateChanged;
            cameraService.FrameReceived -= OnFrameReceived;
            closed = true;
            renderQueue.Close();

            bitmap?.Dispose();
            bitmap = null;
            frameSize = null;
            if (frameImage is not null)
            {
                frameImage.Source = null;
            }

            if (frameGrid is not null)
                frameGrid.SizeChanged -= OnFrameGridSizeChanged;
        }

        private void WebCamStreamWindow_Opened(object? sender, System.EventArgs e)
        {
            {
                if (frameGrid is not null) frameGrid.IsVisible = false;

                Topmost = svm.AlwaysOnTop;
                mainWindow = GetMainWindow();
                if (mainWindow is not null) mainWindow.Activated += OnWindowActivated;

                UpdateWindowPosition();
                RaiseWithMainWindow();
            }
        }

        private void OnFrameGridSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            UpdateOverlaySize();
        }

        private void UpdateOverlaySize()
        {
            if (analysisOverlay is null || frameGrid is null || frameSize is not { } size)
            {
                return;
            }

            var bounds = frameGrid.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }

            var scale = Math.Min(bounds.Width / size.Width, bounds.Height / size.Height);
            analysisOverlay.Width = size.Width * scale;
            analysisOverlay.Height = size.Height * scale;
        }

        private void ShowOverlayOnly(PixelSize size)
        {
            // The window is transparent so the screen content behind it stays visible.
            Background = Brushes.Transparent;

            if (frameImage is not null)
            {
                frameImage.IsVisible = false;
                frameImage.Source = null;
            }

            if (frameGrid is not null)
            {
                frameGrid.Background = Brushes.Transparent;
                frameGrid.IsVisible = true;
            }

            bitmap?.Dispose();
            bitmap = null;

            if (frameSize != size)
            {
                frameSize = size;
                UpdateOverlaySize();
            }
        }

        private void RenderPendingFrame()
        {
            using var item = renderQueue.Take();
            if (item is null) return;

            cameraService.TryUseGeneration(item.Generation, () =>
            {
                if (closed) return;
                if (item.Frame is { } frame) RenderFrame(frame);
                else ShowOverlayOnly(item.Size);
            });
        }

        private void RenderFrame(Mat frame)
        {
            ClearValue(BackgroundProperty);

            if (frameImage is not null)
            {
                frameImage.IsVisible = true;
            }

            if (frameGrid is not null)
            {
                frameGrid.Background = Brushes.Black;
                frameGrid.IsVisible = true;
            }

            if (bitmap is null || bitmap.PixelSize.Width != frame.Width || bitmap.PixelSize.Height != frame.Height)
            {
                bitmap?.Dispose();
                bitmap = new WriteableBitmap(
                    new PixelSize(frame.Width, frame.Height),
                    new Vector(96, 96),
                    Avalonia.Platform.PixelFormat.Bgra8888,
                    Avalonia.Platform.AlphaFormat.Opaque);

                if (frameImage is not null)
                {
                    frameImage.Source = bitmap;
                }
            }

            if (frameSize != bitmap.PixelSize)
            {
                frameSize = bitmap.PixelSize;
                UpdateOverlaySize();
            }

            {
                var code = frame.Channels() switch
                {
                    1 => OpenCvSharp.ColorConversionCodes.GRAY2BGRA,
                    3 => OpenCvSharp.ColorConversionCodes.BGR2BGRA,
                    _ => (OpenCvSharp.ColorConversionCodes?)null
                };

                if (code is null && frame.Channels() != 4)
                {
                    logger.Warn($"Unsupported frame channel count: {frame.Channels()}");
                    return;
                }

                using var fb = bitmap.Lock();
                using var target = Mat.FromPixelData(frame.Height, frame.Width, OpenCvSharp.MatType.CV_8UC4, fb.Address, fb.RowBytes);

                if (code is { } c)
                {
                    OpenCvSharp.Cv2.CvtColor(frame, target, c);
                }
                else
                {
                    frame.CopyTo(target);
                }

                frameImage?.InvalidateVisual();
            }
        }

        public PixelRect GetCaptureRect()
        {
            var root = this.Get<Grid>("RootGrid");
            var origin = root.PointToScreen(new Point(0, 0));
            var scale = RenderScaling;

            return new PixelRect(
                origin,
                new PixelSize((int)Math.Round(root.Bounds.Width * scale), (int)Math.Round(root.Bounds.Height * scale)));
        }

        private void UpdateWindowPosition()
        {
            if (svm.PinVideoWindowToMainWindow == false) return;

            Position = new Avalonia.PixelPoint(
                svm.MainWindowPosition.X + 1,
                svm.MainWindowPosition.Y
            );

            Width = svm.VideoViewWidth;
            Height = svm.MainWindowHeight;
        }
    }
}