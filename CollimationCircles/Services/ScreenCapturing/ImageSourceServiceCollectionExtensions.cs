using CollimationCircles.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Services.ScreenCapturing;

internal static class ImageSourceServiceCollectionExtensions
{
    public static IServiceCollection AddImageSources(this IServiceCollection services)
    {
        services.AddSingleton<IImageSourceProviderRegistry, ImageSourceProviderRegistry>();
        services.AddSingleton(provider => new CameraService(() => provider.GetRequiredService<IImageSourceProviderRegistry>()));
        services.AddSingleton<ICameraService>(provider => provider.GetRequiredService<CameraService>());
        services.AddSingleton<IImageFrameSink>(provider => provider.GetRequiredService<CameraService>());
        if (ScreenCaptureBackendFactory.IsSupported)
            services.AddSingleton<IImageSourceProvider, ScreenCaptureImageSourceProvider>();
        return services;
    }
}