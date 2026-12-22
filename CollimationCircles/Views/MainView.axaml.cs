using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using CollimationCircles.Messages;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.Services.ScreenCapturing;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;
using System;

namespace CollimationCircles.Views
{
    public partial class MainView : Window, IScreenCaptureTarget
    {
        private readonly IDrawHelperService dhs;
        private readonly SettingsViewModel vm;
        private readonly IKeyHandlingService khs;

        private readonly WindowNotificationManager _notificationManager;

        public MainView()
        {
            _notificationManager = new WindowNotificationManager(this)
            {
                Position = NotificationPosition.BottomRight,
                MaxItems = 3
            };

            Ioc.Default.GetRequiredService<INotificationService>().Initialize(_notificationManager);

            InitializeComponent();

            vm = Ioc.Default.GetRequiredService<SettingsViewModel>();

            DataContext = vm;

            Position = vm.MainWindowPosition;

            CheckForUpdate(vm);

            _ = vm.LoadCatalogsCommand.ExecuteAsync(null);
            WeakReferenceMessenger.Default.Register<SettingsChangedMessage>(this, (r, m) =>
            {
                Topmost = m.Value.AlwaysOnTop;
                InvalidateVisual();
            });

            dhs = Ioc.Default.GetRequiredService<IDrawHelperService>();
            khs = Ioc.Default.GetRequiredService<IKeyHandlingService>();

            PositionChanged += MainView_PositionChanged;

            // tunnel phase, so a focused control cannot swallow window movement keys
            AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

            // react to system theme changes
            var platformSettings = Application.Current?.PlatformSettings;
            platformSettings?.ColorValuesChanged += (sender, args) =>
                {
                    bool isDark = args.ThemeVariant == Avalonia.Platform.PlatformThemeVariant.Dark;
                    vm.SelectedTheme = (isDark ? ThemeVariant.Dark : ThemeVariant.Light);
                };
        }

        public PixelRect GetCaptureRect()
        {
            // The docked settings panel occupies the second column and is not part of the transparent drawing area.
            var origin = TopGrid.PointToScreen(new Point(0, 0));
            var scale = RenderScaling;
            var width = TopGrid.ColumnDefinitions[0].ActualWidth;

            return new PixelRect(
                origin,
                new PixelSize((int)Math.Round(width * scale), (int)Math.Round(TopGrid.Bounds.Height * scale)));
        }

        private void MainView_PositionChanged(object? sender, PixelPointEventArgs e)
        {
            vm.MainWindowPosition = Position;
        }

        static void CheckForUpdate(SettingsViewModel? vm)
        {
            if (vm?.CheckForNewVersionOnStartup is true)
            {
                vm.CheckForUpdateCommand.ExecuteAsync(true);
            }
        }

        public override void Render(DrawingContext context)
        {
            try
            {
                int dockedWidth = vm.DockInMainWindow ? vm.SettingsMinWidth / 2 : 0;
                var items = vm.Items;

                if (vm.ShowKeyboardShortcuts == true)
                {
                    string shortcutsString = string.Empty;

                    foreach (var sk in vm.GlobalShortcuts)
                    {
                        shortcutsString += $"{sk.Key}: {sk.Value}{Environment.NewLine}";
                    }

                    foreach (var sk in vm.ShapeShortcuts)
                    {
                        shortcutsString += $"{sk.Key}: {sk.Value}{Environment.NewLine}";
                    }

                    dhs.DrawText(context, shortcutsString, new Point(8, 2), Brushes.Yellow, vm.LabelSize);
                }

                if (vm.LicenseService.IsValid)
                {
                    dhs.DrawText(context, vm.ResSvc.TryGetString("SupporterEdition"), new Point(8, vm.MainWindowHeight - 30), Brushes.Gray, vm.LabelSize);
                }
                else
                {
                    dhs.DrawText(context, vm.ResSvc.TryGetString("UnlicensedVersion"), new Point(8, vm.MainWindowHeight - 30), Brushes.Gray, vm.LabelSize);
                }

                if (items is not null)
                {
                    var (translateMat, globalTransform) = OverlayTransform.Create(
                        Width, Height, dockedWidth, vm.Scale, vm.RotationAngle, vm.GlobalOffsetX, vm.GlobalOffsetY);

                    foreach (ICollimationHelper item in items)
                    {
                        using (context.PushTransform(globalTransform))
                        {
                            switch (item)
                            {
                                case CircleViewModel civm:
                                    dhs.DrawMask(context, vm, civm, translateMat);
                                    break;
                                case ScrewViewModel scvm:
                                    dhs.DrawMask(context, vm, scvm, translateMat);
                                    break;
                                case PrimaryClipViewModel pcvm:
                                    dhs.DrawMask(context, vm, pcvm, translateMat);
                                    break;
                                case SpiderViewModel spvm:
                                    dhs.DrawMask(context, vm, spvm, translateMat);
                                    break;
                                case BahtinovMaskViewModel bmvm:
                                    dhs.DrawMask(context, vm, bmvm, translateMat);
                                    break;
                            };
                        }
                    }
                }

            }
            catch
            {
                throw;
            }
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            // Remember window position and Size
            vm.MainWindowPosition = Position;
            vm.MainWindowWidth = Width;
            vm.MainWindowHeight = Height;

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            vm.SaveState();

            base.OnClosed(e);
        }

        private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
        {
            khs.HandleMovement(this, vm, e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (FocusManager?.GetFocusedElement() is TextBox)
            {
                TopGrid.Focus();
            }

            khs.HandleGlobalScale(vm, e);
            khs.HandleHelperRadius(vm, e);
            khs.HandleGlobalRotation(vm, e);
            khs.HandleHelperRotation(vm, e);
            khs.HandleHelperCount(vm, e);
            khs.HandleHelperThickness(vm, e);
            khs.HandleHelperSpacing(vm, e);
            khs.HandleHelperInclination(vm, e);

            base.OnKeyDown(e);
        }
    }
}