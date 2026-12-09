using Avalonia;
using Avalonia.Media;
using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using CollimationCircles.Views;
using CommunityToolkit.Mvvm.DependencyInjection;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public class HelperRenderingRegressionTests
{
    [Theory]
    [InlineData("circle", 1)]
    [InlineData("screw", 3)]
    [InlineData("clip", 3)]
    [InlineData("spider", 3)]
    [InlineData("mask", 9)]
    public async Task EachVisibleHelperEmitsExpectedGeometry(string kind, int expectedCount)
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            CollimationHelper helper = kind switch
            {
                "circle" => new CircleViewModel(),
                "screw" => new ScrewViewModel(),
                "clip" => new PrimaryClipViewModel(),
                "spider" => new SpiderViewModel(),
                "mask" => new BahtinovMaskViewModel(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            helper.Radius = 40;
            helper.Size = 12;
            helper.Thickness = 2;
            helper.Count = 3;
            helper.RotationAngle = 0;
            helper.ItemColor = Colors.Red;
            helper.IsLabelVisible = false;
            var visible = Draw(settings, helper);
            var geometries = Flatten(visible).ToArray();
            Assert.Equal(expectedCount, geometries.Length);
            Assert.All(geometries, shape => Assert.Equal(Colors.Red, Assert.IsAssignableFrom<ISolidColorBrush>(shape.Pen!.Brush).Color));
            helper.IsVisible = false;
            Assert.Empty(Flatten(Draw(settings, helper)));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ScrewGeometryIncludesLocalAndGlobalTransforms()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = Ioc.Default.GetRequiredService<SettingsViewModel>();
            var screw = new ScrewViewModel { Count = 3, Radius = 40, Size = 5, RotationAngle = 90, IsLabelVisible = false };
            var centers = Centers(Draw(settings, screw), Matrix.Identity).ToArray();
            Assert.Equal(3, centers.Length);
            AssertPoint(centers[0], 110, 30);
            AssertPoint(centers[1], 58.0384757729, 120);
            AssertPoint(centers[2], 161.9615242271, 120);
        }, CancellationToken.None);
    }

    private static void AssertPoint(Point actual, double x, double y)
    {
        Assert.Equal(x, actual.X, 6);
        Assert.Equal(y, actual.Y, 6);
    }

    private static IEnumerable<Point> Centers(Drawing drawing, Matrix parent)
    {
        if (drawing is GeometryDrawing geometry)
            yield return geometry.Geometry!.Bounds.Center.Transform(parent);
        if (drawing is DrawingGroup group)
        {
            var transform = (group.Transform?.Value ?? Matrix.Identity) * parent;
            foreach (var child in group.Children)
                foreach (var center in Centers(child, transform)) yield return center;
        }
    }

    private static DrawingGroup Draw(SettingsViewModel settings, CollimationHelper helper)
    {
        var group = new DrawingGroup();
        using (var context = group.Open())
        {
            var (translation, global) = OverlayTransform.Create(200, 200, 0, 1.5, 90, 10, -10);
            using (context.PushTransform(global))
                new DrawHelperService().DrawMask(context, settings, helper, translation);
        }
        return group;
    }

    private static IEnumerable<GeometryDrawing> Flatten(Drawing drawing)
    {
        if (drawing is GeometryDrawing geometry) yield return geometry;
        if (drawing is DrawingGroup group)
            foreach (var child in group.Children)
                foreach (var shape in Flatten(child)) yield return shape;
    }
}
