using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using CollimationCircles.Controls;
using CollimationCircles.Devices;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CommunityToolkit.Mvvm.DependencyInjection;
using CommunityToolkit.Mvvm.Input;
using HanumanInstitute.MvvmDialogs;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class ProfileCompatibilityTests
{
    internal static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(TestApplication), AvaloniaTestIsolationLevel.PerAssembly);
    internal static readonly Lazy<bool> ServicesConfigured = new(() =>
    {
        Session.Dispatch(() => { }, CancellationToken.None).GetAwaiter().GetResult();
        var services = new ServiceCollection()
            .AddSingleton<IResourceService, TestResources>()
            .AddSingleton<ILicenseService, TestLicense>()
            .AddSingleton(_ => new CollimationCircles.Services.Alpaca.AlpacaDeviceStatusService(new HttpClient()))
            .AddSingleton<IDeviceProvider, CollimationCircles.Services.Alpaca.AlpacaDeviceProvider>()
            .AddSingleton<IDeviceProviderRegistry, DeviceProviderRegistry>()
            .AddSingleton<IDeviceFeatureAdapter<IDeviceStatusFeature>, CollimationCircles.Services.Alpaca.AlpacaDeviceStatusFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserMotionCommands>, CollimationCircles.Services.Alpaca.AlpacaFocuserMotionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IFocuserPositionFeature>, CollimationCircles.Services.Alpaca.AlpacaFocuserPositionFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountStateFeature>, CollimationCircles.Services.Alpaca.AlpacaMountStateFeatureAdapter>()
            .AddSingleton<IDeviceFeatureAdapter<IMountInfoFeature>, CollimationCircles.Services.Alpaca.AlpacaMountInfoFeatureAdapter>()
            .AddSingleton(typeof(IDeviceFeatureRegistry<>), typeof(DeviceFeatureRegistry<>))
            .AddSingleton<IDeviceStatusService, CollimationCircles.Services.Alpaca.ProviderRoutedDeviceStatusService>()
            .AddSingleton<IFocuserControlService, CollimationCircles.Services.Alpaca.ProviderFocuserControlService>()
            .AddSingleton<IDeviceFeatureAdapter<IMountMotionCommands>, CollimationCircles.Services.Alpaca.AlpacaMountMotionFeatureAdapter>()
            .AddSingleton<ITelescopeControlService, CollimationCircles.Services.Alpaca.ProviderTelescopeControlService>()
            .AddSingleton(DispatchProxy.Create<IDialogService, TestDialogProxy>())
            .AddSingleton(DispatchProxy.Create<ICameraService, CameraServiceProxy>())
            .AddSingleton<IAnalysisFrameSource>(services => new CameraFrameSource(
                services.GetRequiredService<ICameraService>(), () => services.GetRequiredService<StreamViewModel>().SelectedCamera))
            .AddSingleton<CollimationCircles.Services.Alpaca.IAlpacaServerService>(new CollimationCircles.Services.Alpaca.AlpacaServerService(new FakeCameraDiscovery(null)))
            .AddSingleton<SettingsViewModel>()
            .AddSingleton<FrameLifecycleTests.FakeControl>()
            .AddSingleton<CameraService>(provider => new CameraService(provider.GetRequiredService<FrameLifecycleTests.FakeControl>()))
            .AddSingleton<CameraCommandLifecycleTests.Notifications>()
            .AddSingleton<StreamViewModel>(provider => TestViewModel.Create(provider.GetRequiredService<CameraCommandLifecycleTests.Notifications>(), camera: provider.GetRequiredService<CameraService>()))
            .AddSingleton<CameraControlsViewModel>()
            .BuildServiceProvider();
        Ioc.Default.ConfigureServices(services);
        Session.Dispatch(() => { _ = services.GetRequiredService<SettingsViewModel>(); }, CancellationToken.None).GetAwaiter().GetResult();
        return true;
    });

    [Theory]
    [InlineData("Shapes")]
    [InlineData("items")]
    public void LegacyProfile_LoadsAllHelperTypesAndLayerOrder(string shapesProperty)
    {
        _ = ServicesConfigured.Value;
        var json = $$"""
            { "{{shapesProperty}}": [
              { "$type": "CollimationCircles.ViewModels.CircleViewModel, CollimationCircles", "id": "circle", "radius": 111.5, "isVisible": false },
              { "$type": "CollimationCircles.ViewModels.ScrewViewModel, CollimationCircles", "id": "screws", "count": 3, "rotationAngle": 42 },
              { "$type": "CollimationCircles.ViewModels.PrimaryClipViewModel, CollimationCircles", "id": "clips", "count": 3 },
              { "$type": "CollimationCircles.ViewModels.SpiderViewModel, CollimationCircles", "id": "spider", "count": 4 },
              { "$type": "CollimationCircles.ViewModels.BahtinovMaskViewModel, CollimationCircles", "id": "mask", "inclinationAngle": 12 }
            ] }
            """;

        var profile = ProfileManagerViewModel.DeserializeProfile(json, "legacy.json");

        Assert.Equal("legacy", profile.Name);
        Assert.Collection(profile.Shapes,
            shape => { var circle = Assert.IsType<CircleViewModel>(shape); Assert.Equal("circle", circle.Id); Assert.Equal(111.5, circle.Radius); Assert.False(circle.IsVisible); },
            shape => { var screw = Assert.IsType<ScrewViewModel>(shape); Assert.Equal("screws", screw.Id); Assert.Equal(3, screw.Count); Assert.Equal(42, screw.RotationAngle); },
            shape => { Assert.IsType<PrimaryClipViewModel>(shape); Assert.Equal("clips", shape.Id); Assert.Equal(3, shape.Count); },
            shape => { Assert.IsType<SpiderViewModel>(shape); Assert.Equal("spider", shape.Id); Assert.Equal(4, shape.Count); },
            shape => { Assert.IsType<BahtinovMaskViewModel>(shape); Assert.Equal("mask", shape.Id); Assert.Equal(12, shape.InclinationAngle); });
    }

    [Fact]
    public void HistoricalApplicationState_ItemsLoadWithoutChangingGeometry()
    {
        _ = ServicesConfigured.Value;
        // Items copied from appstate.json at repository commit 2c0cc8d.
        const string json = """
            {"version":"1.0.8","items":[
            {"$type":"CollimationCircles.ViewModels.CircleViewModel, CollimationCircles","id":"505145ce-9682-484a-b72a-375e19ab45e3","itemColor":{"A":255,"R":144,"G":238,"B":144},"label":"Inner","thickness":2,"radius":100.0,"isVisible":true,"isRotatable":false,"isInclinatable":false,"isSizeable":false,"isEditable":true,"isCountable":false,"rotationAngle":0.0,"inclinationAngle":0.0,"size":10.0,"count":4},
            {"$type":"CollimationCircles.ViewModels.CircleViewModel, CollimationCircles","id":"38d66a9f-66de-4db0-9c4e-77c5898ab86d","itemColor":{"A":255,"R":173,"G":216,"B":230},"label":"Primary Outer","thickness":3,"radius":250.0,"isVisible":true,"isRotatable":false,"isInclinatable":false,"isSizeable":false,"isEditable":true,"isCountable":false,"rotationAngle":0.0,"inclinationAngle":0.0,"size":10.0,"count":4},
            {"$type":"CollimationCircles.ViewModels.SpiderViewModel, CollimationCircles","id":"c15dde0d-6882-4c6a-921a-0efead1ab534","itemColor":{"A":255,"R":255,"G":0,"B":0},"label":"Spider","thickness":1,"radius":250.0,"isVisible":true,"isRotatable":true,"isInclinatable":false,"isSizeable":true,"isEditable":true,"isCountable":true,"rotationAngle":45.0,"inclinationAngle":0.0,"size":5.0,"count":4},
            {"$type":"CollimationCircles.ViewModels.ScrewViewModel, CollimationCircles","id":"1eee4907-76bd-4ea0-8317-c53ea7aa1db3","itemColor":{"A":255,"R":0,"G":255,"B":0},"label":"Screw","thickness":1,"radius":230.0,"isVisible":true,"isRotatable":true,"isInclinatable":false,"isSizeable":true,"isEditable":true,"isCountable":true,"rotationAngle":60.0,"inclinationAngle":0.0,"size":10.0,"count":3},
            {"$type":"CollimationCircles.ViewModels.PrimaryClipViewModel, CollimationCircles","id":"ea75882c-7e34-4dd6-a758-0a73e648a088","itemColor":{"A":255,"R":255,"G":255,"B":255},"label":"Clip","thickness":1,"radius":268.0,"isVisible":true,"isRotatable":true,"isInclinatable":false,"isSizeable":true,"isEditable":true,"isCountable":true,"rotationAngle":30.0,"inclinationAngle":0.0,"size":50.0,"count":3}]}
            """;

        var profile = ProfileManagerViewModel.DeserializeProfile(json, "appstate.json");
        Assert.Collection(profile.Shapes,
            shape => { var circle = Assert.IsType<CircleViewModel>(shape); Assert.Equal("Inner", circle.Label); Assert.Equal(100, circle.Radius); Assert.Equal(Colors.LightGreen, circle.ItemColor); },
            shape => { var circle = Assert.IsType<CircleViewModel>(shape); Assert.Equal("Primary Outer", circle.Label); Assert.Equal(250, circle.Radius); Assert.Equal(Colors.LightBlue, circle.ItemColor); },
            shape => { var spider = Assert.IsType<SpiderViewModel>(shape); Assert.Equal(45, spider.RotationAngle); Assert.Equal(4, spider.Count); },
            shape => { var screw = Assert.IsType<ScrewViewModel>(shape); Assert.Equal(230, screw.Radius); Assert.Equal(60, screw.RotationAngle); Assert.Equal(3, screw.Count); Assert.Equal(Colors.Lime, screw.ItemColor); },
            shape => { var clips = Assert.IsType<PrimaryClipViewModel>(shape); Assert.Equal(268, clips.Radius); Assert.Equal(30, clips.RotationAngle); Assert.Equal(3, clips.Count); });
    }

    [Fact]
    public void Profile_RoundTripPreservesScrewGeometryAndDisplaySettings()
    {
        _ = ServicesConfigured.Value;
        var screw = new ScrewViewModel
        {
            Id = "primary",
            Label = "Primary",
            Count = 4,
            RotationAngle = -37,
            Radius = 180,
            Size = 24,
            ItemColor = Colors.Gold,
            IsVisible = false,
            IsLabelVisible = false,
            Opacity = 0.6
        };
        var original = new Profile("test", [screw]);

        var restored = ProfileManagerViewModel.DeserializeProfile(AppService.Serialize(original), "test.json");

        var result = Assert.IsType<ScrewViewModel>(Assert.Single(restored.Shapes));
        Assert.Equal(screw.Id, result.Id);
        Assert.Equal(screw.Label, result.Label);
        Assert.Equal(screw.Count, result.Count);
        Assert.Equal(screw.RotationAngle, result.RotationAngle);
        Assert.Equal(screw.Radius, result.Radius);
        Assert.Equal(screw.Size, result.Size);
        Assert.Equal(screw.ItemColor, result.ItemColor);
        Assert.Equal(screw.IsVisible, result.IsVisible);
        Assert.Equal(screw.IsLabelVisible, result.IsLabelVisible);
        Assert.Equal(screw.Opacity, result.Opacity);
    }

    [Fact]
    public async Task DirectionButton_PressReleaseCaptureFocusLossAndDisable_SendExactlyOneStopPerHold()
    {
        _ = ServicesConfigured.Value;
        await Session.Dispatch(TestDirectionButton, CancellationToken.None);
    }

    private static void TestDirectionButton()
    {
        int starts = 0;
        int stops = 0;
        IPointer? pointer = null;
        var button = new Button { Width = 120, Height = 80, Content = "Up" };
        var other = new Button { Width = 120, Height = 40, Content = "Other" };
        button.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, handledEventsToo: true);
        PointerHoldCommand.SetPressedCommand(button, new RelayCommand(() => starts++));
        PointerHoldCommand.SetReleasedCommand(button, new RelayCommand(() => stops++));
        PointerHoldCommand.SetIsEnabled(button, true);
        var window = new Window { Width = 200, Height = 160, Content = new StackPanel { Children = { button, other } } };
        window.Show();
        try
        {
            var point = button.TranslatePoint(new Point(20, 20), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            Assert.Equal(1, starts);
            Assert.Equal(0, stops);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(1, stops);

            window.MouseDown(point, MouseButton.Left);
            Assert.Equal(2, starts);
            Assert.NotNull(pointer);
            Assert.Same(button, pointer!.Captured);
            pointer.Capture(null);
            Assert.Equal(2, stops);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(2, stops);

            window.MouseDown(point, MouseButton.Left);
            Assert.Equal(3, starts);
            button.IsEnabled = false;
            Assert.Equal(3, stops);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(3, stops);

            button.IsEnabled = true;
            Assert.True(button.Focus());
            window.MouseDown(point, MouseButton.Left);
            Assert.Equal(4, starts);
            Assert.True(other.Focus());
            Assert.Equal(4, stops);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal(4, stops);
        }
        finally
        {
            window.Close();
        }
    }

    public sealed class TestApplication : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());
    }

    private sealed class TestResources : IResourceService
    {
        public void Translate(string language = "en-US") { }
        public string TryGetString(string resourceKey) => resourceKey;
        public string TryGet(string resourceKey) => resourceKey;
    }

    private sealed class TestLicense : ILicenseService
    {
        public bool HasLicense => true;
        public bool IsFeatureLicensed(string feature) => true;
        public bool IsFeatureCount(string feature, int count) => true;
        public string ValidationError => string.Empty;
        public bool HasErrors => false;
        public bool IsExpired => false;
        public DateTime? Expiration => null;
        public bool IsValid => true;
        public bool IsTrial => false;
    }

    public class UnusedDialogProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"Unexpected test service call: {targetMethod?.Name}.");
    }

    public class TestDialogProxy : DispatchProxy
    {
        private readonly HashSet<object> open = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "Show" && targetMethod.IsGenericMethod &&
                targetMethod.GetGenericArguments()[0] == typeof(StreamViewModel) && args?[1] is StreamViewModel viewModel)
            {
                open.Add(viewModel);
                return null;
            }
            if (targetMethod?.Name == "Close" && args?[0] is StreamViewModel closed)
            {
                return open.Remove(closed);
            }
            throw new InvalidOperationException($"Unexpected test dialog call: {targetMethod?.Name}.");
        }
    }

    public class CameraServiceProxy : DispatchProxy
    {
        private string fullAddress = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_FullAddress" => fullAddress,
            "set_FullAddress" => fullAddress = (string)args![0]!,
            "get_IsPlaying" => false,
            "TryUseGeneration" => false,
            "add_StateChanged" or "remove_StateChanged" or "add_FrameReceived" or "remove_FrameReceived" or
                "add_CaptureProgressChanged" or "remove_CaptureProgressChanged" or
                "add_PixelSizeReported" or "remove_PixelSizeReported" => null,
            _ => throw new InvalidOperationException($"Unexpected camera service call: {targetMethod?.Name}.")
        };
    }
}
