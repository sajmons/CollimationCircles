using CollimationCircles.Devices;
using Microsoft.Extensions.DependencyInjection;

namespace CollimationCircles.Services.ScreenCapturing;

internal static class ImageSourceServiceCollectionExtensions
{
    public static IServiceCollection AddImageSources(this IServiceCollection services)
    {
        services.AddSingleton<IImageSourceProviderRegistry, ImageSourceProviderRegistry>();
        if (ScreenCaptureBackendFactory.IsSupported)
            services.AddSingleton<IImageSourceProvider, ScreenCaptureImageSourceProvider>();
        return services;
    }
}