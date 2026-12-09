using CollimationCircles.Services;

namespace CollimationCircles.Tests;

public class ScrewGuidanceCalculatorTests
{
    [Fact]
    public void EstimatedGuidance_UsesGeometryAndCapsStep()
    {
        var input = new ScrewGuidanceInput(0.1, 0, null, new ScrewGuidanceContext(1, 4, -90, null, true));
        var result = ScrewGuidanceCalculator.Calculate(input);
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.Select(a => a.Id));
        Assert.Equal("CW", result[0].Direction);
        Assert.Equal(0.125, result[0].Turns, 10);
        Assert.All(result.Skip(1), a => Assert.Equal("Fixed", a.Direction));
        var rotated = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 0, null, new ScrewGuidanceContext(1, 4, 90, null, true)));
        Assert.Equal("CCW", rotated[0].Direction);
        Assert.Equal(0.125, rotated[0].Turns, 10);
    }

    [Theory]
    [InlineData(0.999, true)]
    [InlineData(1.0, false)]
    [InlineData(1.001, false)]
    public void GuidedDeadZone_UsesStrictThreshold(double offset, bool fixedScrews)
    {
        var result = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 0, offset, new ScrewGuidanceContext(1, 4, -90, null, true)));
        Assert.Equal(fixedScrews ? "Fixed" : "CW", result[0].Direction);
        Assert.Equal(fixedScrews ? 0 : 0.125, result[0].Turns, 10);
        Assert.All(result.Skip(1), a => Assert.Equal("Fixed", a.Direction));
    }

    [Fact]
    public void Calibration_IsCapturedAndDeterminesGuidedScrew()
    {
        var response = new List<(double X, double Y)> { (0, 1), (1, 0), (-1, 0) };
        var context = new ScrewGuidanceContext(1, 3, 0, response, true);
        response[1] = (0, 0);
        response.Clear();
        var input = new ScrewGuidanceInput(0.2, 0, null, context);
        var result = ScrewGuidanceCalculator.Calculate(input);
        Assert.Equal(new[] { 1, 2, 3 }, result.Select(a => a.Id));
        Assert.Equal("Fixed", result[0].Direction);
        Assert.Equal("CCW", result[1].Direction);
        Assert.Equal(0.125, result[1].Turns, 10);
        Assert.Equal("Fixed", result[2].Direction);
    }

    [Fact]
    public void CalibratedGuidance_SmallStepIsNotScaledUp()
    {
        var response = new[] { (1.0, 0.0), (0.0, 1.0) };
        var result = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.05, 0, null, new ScrewGuidanceContext(1, 2, 0, response, true)));
        Assert.Equal("CCW", result[0].Direction);
        Assert.Equal(0.05, result[0].Turns, 10);
        Assert.Equal(0.05, result[0].Magnitude, 10);
        Assert.Equal("Fixed", result[1].Direction);
    }

    [Fact]
    public void Unguided_CalibratedAndEstimatedPathsPreserveAlgorithms()
    {
        var response = new List<(double X, double Y)> { (1, 0), (0, 1) };
        var calibrated = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 0, 0, new ScrewGuidanceContext(10, 2, 0, response, false)));
        Assert.Equal("CCW", calibrated[0].Direction);
        Assert.Equal(0.1, calibrated[0].Turns, 10);
        Assert.Equal(0, calibrated[1].Turns, 10);
        var estimated = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 90, 0, new ScrewGuidanceContext(10, 4, 0, null, false)));
        var expected = OpticalAxisService.CalculateScrewAdjustments(0.1, 90, 0, 4);
        Assert.Equal(expected.Select(a => (a.Id, a.Direction, a.Turns)), estimated.Select(a => (a.Id, a.Direction, a.Turns)));
    }

    [Fact]
    public void SingularCalibration_FallsBackToGeometricUnguidedAlgorithm()
    {
        var response = new[] { (1.0, 0.0), (2.0, 0.0), (3.0, 0.0) };
        var result = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 90, null, new ScrewGuidanceContext(1, 3, 0, response, false)));
        var expected = OpticalAxisService.CalculateScrewAdjustments(0.1, 90, 0, 3);
        Assert.Equal(expected.Select(a => (a.Id, a.Direction, a.Turns)), result.Select(a => (a.Id, a.Direction, a.Turns)));
    }

    [Fact]
    public void Context_CanBeReusedWithDifferentMeasurementsAndRejectsNull()
    {
        var context = new ScrewGuidanceContext(1, 4, -90, null, true);
        var first = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 0, 0.5, context));
        var second = ScrewGuidanceCalculator.Calculate(new ScrewGuidanceInput(0.1, 0, 1, context));
        Assert.All(first, adjustment => Assert.Equal("Fixed", adjustment.Direction));
        Assert.Equal("CW", second[0].Direction);
        Assert.Equal(0, first[0].Turns, 10);
        Assert.Equal(0.125, second[0].Turns, 10);
        Assert.Throws<ArgumentNullException>(() => new ScrewGuidanceInput(0, 0, null, null!));
    }
}
