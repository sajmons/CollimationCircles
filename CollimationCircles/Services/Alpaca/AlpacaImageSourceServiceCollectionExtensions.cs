using CollimationCircles.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Services.Alpaca;

internal static class AlpacaImageSourceServiceCollectionExtensions
{
    public static IServiceCollection AddAlpacaImageSource(this IServiceCollection services)
    {
        services.AddSingleton<IDeviceFeatureAdapter<ICameraControlsFeature>, AlpacaCameraControlsFeatureAdapter>();
        services.AddSingleton<IAlpacaCameraControlsSource, AlpacaCameraControlsSource>();
        services.AddSingleton<IAlpacaCameraDiscovery, ProviderCameraDiscovery>();
        services.AddSingleton<IAlpacaServerService, AlpacaServerService>();
        services.AddSingleton<IImageSourceProvider, AlpacaImageSourceProvider>();
        return services;
    }
}
