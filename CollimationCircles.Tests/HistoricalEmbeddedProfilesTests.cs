using Avalonia.Media;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class HistoricalEmbeddedProfilesTests
{
    [Fact]
    public async Task LegacyState_WithDuplicatedProfileProperties_PreservesLayersAndEmbeddedProfiles()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            // Anonymized example of the older state format, including both casing variants.
            const string json = """
                {
                  "items": [
                    {"$type":"CollimationCircles.ViewModels.CircleViewModel, CollimationCircles","id":"layer","radius":125.0,"isVisible":false}
                  ],
                  "profiles": [
                    {
                      "name":"Profile A",
                      "shapes":[
                        {"$type":"CollimationCircles.ViewModels.ScrewViewModel, CollimationCircles","id":"screw","count":3,"radius":210.0,"rotationAngle":45.0,"itemColor":{"A":255,"R":255,"G":215,"B":0}},
                        {"$type":"CollimationCircles.ViewModels.PrimaryClipViewModel, CollimationCircles","id":"clip","count":4,"radius":220.0}
                      ],
                      "Name":"Profile A",
                      "Shapes":[
                        {"$type":"CollimationCircles.ViewModels.ScrewViewModel, CollimationCircles","id":"screw","count":3,"radius":210.0,"rotationAngle":45.0,"itemColor":{"A":255,"R":255,"G":215,"B":0}},
                        {"$type":"CollimationCircles.ViewModels.PrimaryClipViewModel, CollimationCircles","id":"clip","count":4,"radius":220.0}
                      ],
                      "HasErrors":false
                    },
                    {
                      "name":"Profile B",
                      "shapes":[{"$type":"CollimationCircles.ViewModels.SpiderViewModel, CollimationCircles","id":"spider","count":4,"rotationAngle":30.0}],
                      "Name":"Profile B",
                      "Shapes":[{"$type":"CollimationCircles.ViewModels.SpiderViewModel, CollimationCircles","id":"spider","count":4,"rotationAngle":30.0}],
                      "HasErrors":false
                    }
                  ]
                }
                """;
            var state = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>(json));
            AssertState(state);
            var restored = Assert.IsType<SettingsViewModel>(AppService.Deserialize<SettingsViewModel>(AppService.Serialize(state)));
            AssertState(restored);
        }, CancellationToken.None);
    }

    private static void AssertState(SettingsViewModel state)
    {
        var circle = Assert.IsType<CircleViewModel>(Assert.Single(state.Items));
        Assert.Equal("layer", circle.Id);
        Assert.Equal(125, circle.Radius);
        Assert.False(circle.IsVisible);
        Assert.Equal(2, state.Profiles.Count);
        Assert.Equal("Profile A", state.Profiles[0].Name);
        Assert.Collection(state.Profiles[0].Shapes,
            shape =>
            {
                var screw = Assert.IsType<ScrewViewModel>(shape);
                Assert.Equal("screw", screw.Id);
                Assert.Equal(3, screw.Count);
                Assert.Equal(210, screw.Radius);
                Assert.Equal(45, screw.RotationAngle);
                Assert.Equal(Colors.Gold, screw.ItemColor);
            },
            shape =>
            {
                var clip = Assert.IsType<PrimaryClipViewModel>(shape);
                Assert.Equal("clip", clip.Id);
                Assert.Equal(4, clip.Count);
                Assert.Equal(220, clip.Radius);
            });
        Assert.Equal("Profile B", state.Profiles[1].Name);
        var spider = Assert.IsType<SpiderViewModel>(Assert.Single(state.Profiles[1].Shapes));
        Assert.Equal("spider", spider.Id);
        Assert.Equal(4, spider.Count);
        Assert.Equal(30, spider.RotationAngle);
    }
}
