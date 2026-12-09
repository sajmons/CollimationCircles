using CollimationCircles.Models;

namespace CollimationCircles.Tests;

public class ScrewOffsetMeasurementTests
{
    [Fact]
    public void FromAnalysis_CopiesValuesAndPreservesOptionalPixelOffset()
    {
        var source = new Dictionary<string, double>
        {
            ["ComaMagnitude"] = 0.25,
            ["ComaAngle"] = 90,
            ["OffsetPx"] = 3
        };
        var measurement = Assert.IsType<ScrewOffsetMeasurement>(ScrewOffsetMeasurement.FromAnalysis(source));
        source["ComaMagnitude"] = 1;
        source["ComaAngle"] = 0;
        source.Remove("OffsetPx");
        Assert.Equal(0.25, measurement.Magnitude);
        Assert.Equal(90, measurement.AngleDegrees);
        Assert.Equal(3, measurement.OffsetPx);
        var (x, y) = measurement.ToCartesian();
        Assert.Equal(0, x, 12);
        Assert.Equal(0.25, y, 12);
        var withoutPixelOffset = Assert.IsType<ScrewOffsetMeasurement>(ScrewOffsetMeasurement.FromAnalysis(source));
        Assert.Null(withoutPixelOffset.OffsetPx);
        Assert.Equal(1, withoutPixelOffset.Magnitude);
        Assert.Equal(0, withoutPixelOffset.AngleDegrees);
    }

    [Fact]
    public void FromAnalysis_HandlesNoResultAndRejectsIncompleteResult()
    {
        Assert.Null(ScrewOffsetMeasurement.FromAnalysis(null));
        Assert.Throws<InvalidOperationException>(() => ScrewOffsetMeasurement.FromAnalysis(new Dictionary<string, double>()));
        Assert.Throws<InvalidOperationException>(() => ScrewOffsetMeasurement.FromAnalysis(new Dictionary<string, double> { ["ComaMagnitude"] = 1 }));
        Assert.Throws<InvalidOperationException>(() => ScrewOffsetMeasurement.FromAnalysis(new Dictionary<string, double> { ["ComaAngle"] = 0 }));
    }
}
