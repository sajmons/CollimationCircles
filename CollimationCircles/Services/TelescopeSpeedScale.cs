using System;

namespace CollimationCircles.Services;

// Mount speeds are expressed as multiples of the sidereal rate (1x to 800x), like INDI slew rates.
internal static class TelescopeSpeedScale
{
    // Matches the minimum axis rate advertised by INDI servers (1x), so 800x equals their maximum of 3.344 deg/s.
    public const double SiderealRateDegreesPerSecond = 0.00418;
    public const double MaxMultiplier = 800d;

    public static readonly double[] Multipliers = [1d, 2d, 4d, 8d, 16d, 32d, 64d, 128d, 256d, 512d, MaxMultiplier];

    public static double ToDegreesPerSecond(double multiplier) => multiplier * SiderealRateDegreesPerSecond;

    public static double ToMultiplier(double degreesPerSecond) => degreesPerSecond / SiderealRateDegreesPerSecond;

    // Share (0..1) of the maximum speed on a logarithmic scale, so every step of the speed list is distinguishable.
    public static double ToLogarithmicFraction(double multiplier) =>
        Math.Clamp(Math.Log(Math.Max(multiplier, 1d)) / Math.Log(MaxMultiplier), 0d, 1d);
}
