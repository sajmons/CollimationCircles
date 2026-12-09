using CollimationCircles.Services;

namespace CollimationCircles.Tests;

public class CelestialCoordinateFormatterTests
{
    [Theory]
    [InlineData(1.105, "01h 06m 18.0s")]
    [InlineData(0d, "00h 00m 00.0s")]
    [InlineData(23.9999999, "00h 00m 00.0s")]
    [InlineData(24d, "00h 00m 00.0s")]
    [InlineData(-1d, "23h 00m 00.0s")]
    [InlineData(12.5, "12h 30m 00.0s")]
    public void FormatRightAscension_FormatsHoursMinutesSeconds(double hours, string expected)
    {
        Assert.Equal(expected, CelestialCoordinateFormatter.FormatRightAscension(hours));
    }

    [Theory]
    [InlineData(74.96, "+74\u00B0 57\u2032 36.0\u2033")]
    [InlineData(-12.25, "-12\u00B0 15\u2032 00.0\u2033")]
    [InlineData(0d, "+00\u00B0 00\u2032 00.0\u2033")]
    [InlineData(-0.00001, "+00\u00B0 00\u2032 00.0\u2033")]
    [InlineData(95d, "+90\u00B0 00\u2032 00.0\u2033")]
    public void FormatDeclination_FormatsSignedDegrees(double degrees, string expected)
    {
        Assert.Equal(expected, CelestialCoordinateFormatter.FormatDeclination(degrees));
    }

    [Fact]
    public void Format_UnknownValues_ReturnPlaceholder()
    {
        Assert.Equal(CelestialCoordinateFormatter.Unknown, CelestialCoordinateFormatter.FormatRightAscension(null));
        Assert.Equal(CelestialCoordinateFormatter.Unknown, CelestialCoordinateFormatter.FormatRightAscension(double.NaN));
        Assert.Equal(CelestialCoordinateFormatter.Unknown, CelestialCoordinateFormatter.FormatDeclination(null));
        Assert.Equal(CelestialCoordinateFormatter.Unknown, CelestialCoordinateFormatter.FormatDeclination(double.PositiveInfinity));
    }
}
