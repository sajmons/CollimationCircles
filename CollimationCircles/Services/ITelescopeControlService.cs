using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

// Transitional interface for the existing single-server selection and movement workflow.
internal interface ITelescopeControlService
{
    Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port);
    void SelectMount(TelescopeMount mount);
    void ClearSelectedMount();
    Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token);
    Task StopMotion();
    Task<bool> GetTrackingAsync();
    Task SetTrackingAsync(bool tracking);
    Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync();
    Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync();
    Task<bool> GetParkedAsync();
    Task ParkAsync();
    Task UnparkAsync();
}

// Only used when no movement command was dispatched by this start attempt.
internal sealed class MotionNotStartedException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);