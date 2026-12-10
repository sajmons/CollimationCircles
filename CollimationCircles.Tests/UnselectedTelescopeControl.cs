using CollimationCircles.Models;
using CollimationCircles.Services;

namespace CollimationCircles.Tests;

// Stand-in for a telescope service with no mount selected, for view-model tests that do not exercise the mount.
internal sealed class UnselectedTelescopeControl : ITelescopeControlService
{
    public Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port) => throw NoMount();
    public void SelectMount(TelescopeMount mount) => throw NoMount();
        public void ClearSelectedMount() { }
    public Task ReleaseServerAsync(string address, int port) => Task.CompletedTask;
    public Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token) => throw NoMount();
    public Task StopMotion() => throw NoMount();
    public Task<bool> GetTrackingAsync() => throw NoMount();
    public Task SetTrackingAsync(bool tracking) => throw NoMount();
    public Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync() => throw NoMount();
    public Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync() => throw NoMount();
    public Task<bool> GetParkedAsync() => throw NoMount();
    public Task ParkAsync() => throw NoMount();
    public Task UnparkAsync() => throw NoMount();

    private static InvalidOperationException NoMount() => new("No telescope mount is selected.");
}
