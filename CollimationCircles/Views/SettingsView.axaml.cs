using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using CollimationCircles.Messages;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Messaging;

namespace CollimationCircles.Views
{
    public partial class SettingsView : Window
    {
        private readonly IKeyHandlingService khs;
        private readonly SettingsViewModel vm;

        public SettingsView()
        {
            InitializeComponent();

            vm = Ioc.Default.GetRequiredService<SettingsViewModel>();

            DataContext = vm;

            Position = vm.SettingsWindowPosition;

            WeakReferenceMessenger.Default.Register<SettingsChangedMessage>(this, (r, m) =>
            {
                Topmost = m.Value.AlwaysOnTop;
            });

            khs = Ioc.Default.GetRequiredService<IKeyHandlingService>();

            // tunnel phase, so a focused control cannot swallow window movement keys
            AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        }

        protected override void OnClosing(WindowClosingEventArgs e)
        {
            base.OnClosing(e);

            vm.SettingsWindowPosition = Position;
            vm.SettingsWindowWidth = Width;
            vm.SettingsWindowHeight = Height;

            if (e.CloseReason == WindowCloseReason.WindowClosing)
            {
                vm.DockInMainWindow = true;
            }
        }

        private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
        {
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                if (desktop.MainWindow != null)
                {
                    khs.HandleMovement(desktop.MainWindow, vm, e);
                }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            khs.HandleGlobalScale(vm, e);
            khs.HandleHelperRadius(vm, e);
            khs.HandleGlobalRotation(vm, e);
            khs.HandleHelperRotation(vm, e);
            khs.HandleHelperCount(vm, e);
            khs.HandleHelperThickness(vm, e);
            khs.HandleHelperSpacing(vm, e);

            base.OnKeyDown(e);
        }
    }
}