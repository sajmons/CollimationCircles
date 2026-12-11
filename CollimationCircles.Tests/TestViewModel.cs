using CollimationCircles.Services;
using CollimationCircles.Services.Alpaca;
using CollimationCircles.Services.Indi;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace CollimationCircles.Tests;

// The only place in the tests that knows how StreamViewModel is composed; tests override just the services they exercise.
internal static class TestViewModel
{
    public static StreamViewModel Create(
        INotificationService notifications,
        ITelescopeControlService? telescope = null,
        IDeviceStatusService? status = null,
        ICameraService? camera = null,
        IFocuserControlService? focuser = null,
        IAlpacaServerService? alpacaServers = null,
        IIndiServerService? indiServers = null)
    {
        return new StreamViewModel(
            notifications,
            telescope ?? new UnselectedTelescopeControl(),
            status ?? new AlpacaDeviceStatusService(new HttpClient()),
            camera ?? new CameraService(new FrameLifecycleTests.FakeControl()),
            focuser ?? Ioc.Default.GetRequiredService<IFocuserControlService>(),
            alpacaServers,
            indiServers);
    }
}
