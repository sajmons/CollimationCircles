using System;
using System.Globalization;

namespace CollimationCircles.Services;

internal static class CelestialCoordinateFormatter
{
    public const string Unknown = "--";

    private const long TenthsPerUnit = 36000;

    public static string FormatRightAscension(double? hours)
    {
        if (hours is not { } value || !double.IsFinite(value))
        {
            return Unknown;
        }

        const long tenthsPerDay = 24 * TenthsPerUnit;
        var tenths = (long)Math.Round(value * TenthsPerUnit) % tenthsPerDay;
        if (tenths < 0)
        {
            tenths += tenthsPerDay;
        }

        var (units, minutes, seconds) = Split(tenths);
        return string.Create(CultureInfo.InvariantCulture, $"{units:00}h {minutes:00}m {seconds:00.0}s");
    }

    public static string FormatDeclination(double? degrees)
    {
        if (degrees is not { } value || !double.IsFinite(value))
        {
            return Unknown;
        }

        var tenths = (long)Math.Round(Math.Min(Math.Abs(value), 90d) * TenthsPerUnit);
        var sign = value < 0 && tenths > 0 ? '-' : '+';
        var (units, minutes, seconds) = Split(tenths);
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{units:00}\u00B0 {minutes:00}\u2032 {seconds:00.0}\u2033");
    }

    private static (long Units, long Minutes, double Seconds) Split(long tenths)
    {
        var units = tenths / TenthsPerUnit;
        var remainder = tenths % TenthsPerUnit;
        return (units, remainder / 600, remainder % 600 / 10d);
    }
}
