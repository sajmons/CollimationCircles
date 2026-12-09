using Avalonia;
using System;

namespace CollimationCircles.Views
{
    internal static class OverlayTransform
    {
        public static (Matrix Translation, Matrix Global) Create(
            double width, double height, int dockedWidth, double scale, double rotationAngle, double offsetX, double offsetY)
        {
            var translation = Matrix.CreateTranslation(width / 2 - dockedWidth + offsetX, height / 2 + offsetY);
            var scaling = Matrix.CreateScale(scale, scale);
            var rotation = Matrix.CreateRotation(rotationAngle * Math.PI / 180);
            return (translation, translation.Invert() * scaling * rotation * translation);
        }
    }
}
