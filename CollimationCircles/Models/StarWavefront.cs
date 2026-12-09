namespace CollimationCircles.Models;

internal sealed record StarWavefront(
    double ComaMagnitude,
    double ComaAngle,
    bool InsideFocus,
    double OffsetPx,
    double CentroidX,
    double CentroidY,
    double GeometricX,
    double GeometricY,
    double Radius,
    double ShadowRadius)
{
    public ScrewOffsetMeasurement Offset => new(ComaMagnitude, ComaAngle, OffsetPx);
}
