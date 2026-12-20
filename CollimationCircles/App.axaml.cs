using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CollimationCircles.Devices;
using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.Indi;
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

            bool stateLoaded = vm.LoadState();

            desktop.MainWindow = new MainView
            {
                Topmost = vm.AlwaysOnTop
            };

            // MainView initializes INotificationService, so the settings window must be created after it
            if (stateLoaded && !vm.DockInMainWindow)
            {
                vm.ShowSettingsCommand.Execute(null);
            }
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
            .AddSingleton<ICatalogService>(_ => new CatalogService(
                new System.Net.Http.HttpClient { Timeout = System.TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 5 * 1024 * 1024 },
                AppService.StateDirectory,
                CatalogService.OpenBundledAsset))
            .AddSingleton<IDeviceProvider, AlpacaDeviceProvider>()
            .AddSingleton<IDeviceProvider, IndiDeviceProvider>()
            .AddSingleton<IDeviceFeatureAdapter<IDeviceStatusFeature>, AlpacaDeviceStatusFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IDeviceStatusFeature>, IndiDeviceStatusFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserMotionCommands>, AlpacaFocuserMotionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserPositionFeature>, AlpacaFocuserPositionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserMotionCommands>, IndiFocuserMotionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserPositionFeature>, IndiFocuserPositionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountStateFeature>, AlpacaMountStateFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountInfoFeature>, AlpacaMountInfoFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountMotionCommands>, AlpacaMountMotionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountStateFeature>, IndiMountStateFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountInfoFeature>, IndiMountInfoFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountMotionCommands>, IndiMountMotionFeatureAdapter>()
            .AddSingleton<IDeviceProviderRegistry, DeviceProviderRegistry>()
            .AddSingleton<IIndiServerService, IndiServerService>()
            .AddImageSources()
            .AddAlpacaImageSource()
            .AddSingleton<IImageSourceProvider, IndiImageSourceProvider>()
            .AddSingleton(typeof(IDeviceFeatureRegistry<>), typeof(DeviceFeatureRegistry<>))
            .AddSingleton<SettingsViewModel>()
            .AddSingleton<StreamViewModel>()
            .AddSingleton<IFocuserMoveSource>(sp => sp.GetRequiredService<StreamViewModel>())
            .AddSingleton<AppLogViewModel>()
            .AddSingleton<CameraControlsViewModel>()
            .AddSingleton<ProfileManagerViewModel>()
            .AddTransient<AboutViewModel>()
            .AddSingleton<RequestLicenseViewModel>()
            .AddSingleton<ScrewCalibrationViewModel>()
            .AddSingleton<CollimationAnalysisViewModel>()
            .AddTransient<IDrawHelperService, DrawHelperService>()
            .AddSingleton<IKeyHandlingService, KeyHandlingService>()
            .AddSingleton<ProviderFocuserControlService>()
            .AddSingleton<IndiFocuserControlService>()
            .AddSingleton<IFocuserControlService>(sp => new RoutedFocuserControlService(
                sp.GetRequiredService<ProviderFocuserControlService>(), sp.GetRequiredService<IndiFocuserControlService>()))
            .AddSingleton<ProviderTelescopeControlService>()
            .AddSingleton<IndiTelescopeControlService>()
            .AddSingleton<ITelescopeControlService>(sp => new RoutedTelescopeControlService(
                sp.GetRequiredService<ProviderTelescopeControlService>(), sp.GetRequiredService<IndiTelescopeControlService>()))
            .AddSingleton(_ => new AlpacaDeviceStatusService(AlpacaHttpClientFactory.Create(System.TimeSpan.FromSeconds(5))))
            .AddSingleton<IDeviceStatusService, ProviderRoutedDeviceStatusService>()
            .AddSingleton<IAnalysisFrameSource>(provider => new CameraFrameSource(
                provider.GetRequiredService<ICameraService>(), () => provider.GetRequiredService<StreamViewModel>().SelectedCamera));
        Ioc.Default.ConfigureServices(services.BuildServiceProvider());
    }
}