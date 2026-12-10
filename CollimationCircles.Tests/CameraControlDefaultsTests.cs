using CollimationCircles.Devices;

namespace CollimationCircles.Tests;

public class CameraControlDefaultsTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(8, 2)]
    [InlineData(0, 1)]
    public void Binning_DefaultsToTwoClampedToMaximum(int maxBinning, int expected)
    {
        var defaults = CameraControlDefaults.From(new CameraControlCapabilities(maxBinning, null, new CameraExposureRange(0.001, 10)));
        Assert.Equal(expected, defaults.Binning);
    }

    [Theory]
    [InlineData(0.001, 10, 1)]
    [InlineData(2, 5, 2)]
    [InlineData(0.001, 0.5, 0.5)]
    public void Exposure_DefaultsToOneSecondClampedToRange(double min, double max, double expected)
    {
        var defaults = CameraControlDefaults.From(new CameraControlCapabilities(2, null, new CameraExposureRange(min, max)));
        Assert.Equal(expected, defaults.ExposureSeconds);
    }

    [Fact]
    public void Gain_DefaultsToCurrentValueOrZeroWhenUnreadable()
    {
        var exposure = new CameraExposureRange(0.001, 10);
        Assert.Equal(30, CameraControlDefaults.From(new CameraControlCapabilities(2, new CameraGainRange(0, 100, 30), exposure)).Gain);
        Assert.Equal(0, CameraControlDefaults.From(new CameraControlCapabilities(2, null, exposure)).Gain);
    }
}
