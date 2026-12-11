using System;
using System.Linq;

namespace CollimationCircles.Models
{
    public enum CatalogKind
    {
        Telescopes,
        Cameras
    }

    public sealed class CatalogManifest
    {
        public int Version { get; set; }
        public string Url { get; set; } = string.Empty;
        public string? Updated { get; set; }
    }

    public abstract class CatalogEntry
    {
        public string Brand { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;

        public string DisplayName =>
            string.IsNullOrWhiteSpace(Brand) || Model.StartsWith(Brand, StringComparison.OrdinalIgnoreCase)
                ? Model
                : $"{Brand} {Model}";

        public override string ToString() => DisplayName;
    }

    public sealed class TelescopeCatalogEntry : CatalogEntry
    {
        public double ApertureMm { get; set; }
        public double FocalLengthMm { get; set; }
        public string? OpticalDesign { get; set; }
    }

    public sealed class CameraCatalogEntry : CatalogEntry
    {
        public double PixelSizeUm { get; set; }
        public string? Sensor { get; set; }
    }

    public static class CatalogSearch
    {
        // Every whitespace separated word of the search text must occur somewhere in the entry name.
        public static bool Matches(string? search, string? displayName)
        {
            if (string.IsNullOrWhiteSpace(search))
            {
                return true;
            }

            if (string.IsNullOrEmpty(displayName))
            {
                return false;
            }

            return search
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .All(word => displayName.Contains(word, StringComparison.OrdinalIgnoreCase));
        }
    }
}
