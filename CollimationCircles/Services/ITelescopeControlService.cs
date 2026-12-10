using CollimationCircles.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services;

// Selection and movement workflow over any number of Alpaca servers; only one mount is selected at a time.
internal interface ITelescopeControlService
{
    // Keeps one discovery session per server; discovering a server replaces only that server's session.
    Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port);
    void SelectMount(TelescopeMount mount);
    // Clears the selection and releases the sessions of every server.
    void ClearSelectedMount();
    // Releases one server's session and clears the selection when it belongs to that server.
    Task ReleaseServerAsync(string address, int port);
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