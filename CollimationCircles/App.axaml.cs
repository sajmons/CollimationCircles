using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.ScreenCapturing;
using CollimationCircles.ViewModels;
using CollimationCircles.Views;
using CommunityToolkit.Mvvm.DependencyInjection;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles;
public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppService.LogSystemInformation();

        ConfigureServices();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            SettingsViewModel vm = Ioc.Default.GetRequiredService<SettingsViewModel>();

            vm.LoadState();

            desktop.MainWindow = new MainView
            {
                Topmost = vm.AlwaysOnTop
            };            
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices()
    {
        IResourceService resourceService = new ResourceService(AppService.LangDir);

        var services = new ServiceCollection()
            .AddSingleton<IResourceService>(resourceService)
            .AddSingleton<ILicenseService>(new LicenseService(AppService.ProductName, resourceService))
            .AddSingleton<IDialogService>(new DialogService(
                new DialogManager(
                    viewLocator: new ViewLocator(),
                    dialogFactory: new DialogFactory()
                        .AddMessageBox()),
                viewModelFactory: x => Ioc.Default.GetService(x)))
            .AddSingleton<INotificationService, NotificationService>()
            .AddSingleton<IDeviceProvider, AlpacaDeviceProvider>()
            .AddSingleton<IDeviceFeatureAdapter<IDeviceStatusFeature>, AlpacaDeviceStatusFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserMotionCommands>, AlpacaFocuserMotionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserPositionFeature>, AlpacaFocuserPositionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountStateFeature>, AlpacaMountStateFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountInfoFeature>, AlpacaMountInfoFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountMotionCommands>, AlpacaMountMotionFeatureAdapter>()
            .AddSingleton<IDeviceProviderRegistry, DeviceProviderRegistry>()
            .AddImageSources()
            .AddAlpacaImageSource()
            .AddSingleton(typeof(IDeviceFeatureRegistry<>), typeof(DeviceFeatureRegistry<>))
            .AddSingleton<SettingsViewModel>()
            .AddSingleton<StreamViewModel>()
            .AddSingleton<AppLogViewModel>()
            .AddSingleton<CameraControlsViewModel>()
            .AddSingleton<ProfileManagerViewModel>()
            .AddTransient<AboutViewModel>()
            .AddSingleton<RequestLicenseViewModel>()
            .AddSingleton<ScrewCalibrationViewModel>()
            .AddSingleton<CollimationAnalysisViewModel>()
            .AddTransient<IDrawHelperService, DrawHelperService>()
            .AddSingleton<IKeyHandlingService, KeyHandlingService>()
            .AddSingleton<ICameraControlService, CameraControlService>()
            .AddSingleton<ICameraService, CameraService>()
            .AddSingleton<IFocuserControlService, ProviderFocuserControlService>()
            .AddSingleton<ITelescopeControlService, ProviderTelescopeControlService>()
            .AddSingleton(_ => new AlpacaDeviceStatusService(AlpacaHttpClientFactory.Create(System.TimeSpan.FromSeconds(5))))
            .AddSingleton<IDeviceStatusService, ProviderRoutedDeviceStatusService>()
            .AddSingleton<IAnalysisFrameSource>(provider => new CameraFrameSource(
                provider.GetRequiredService<ICameraService>(), () => provider.GetRequiredService<StreamViewModel>().SelectedCamera));
        Ioc.Default.ConfigureServices(services.BuildServiceProvider());
    }
}