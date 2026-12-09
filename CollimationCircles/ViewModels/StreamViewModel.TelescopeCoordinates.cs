using CollimationCircles.Models;
using CollimationCircles.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.ViewModels
{
    public partial class StreamViewModel
    {
        private static readonly TimeSpan TelescopeCoordinatesInterval = TimeSpan.FromSeconds(2);

        [ObservableProperty]
        private string telescopeRightAscension = CelestialCoordinateFormatter.Unknown;

        [ObservableProperty]
        private string telescopeDeclination = CelestialCoordinateFormatter.Unknown;

        private async Task MonitorTelescopeCoordinatesAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    await RefreshTelescopeCoordinatesAsync();
                    await Task.Delay(TelescopeCoordinatesInterval, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                ResetTelescopeCoordinates();
            }
        }

        private async Task RefreshTelescopeCoordinatesAsync()
        {
            var mount = SelectedTelescopeMount;
            if (mount is null || !mount.IsConnected)
            {
                ResetTelescopeCoordinates();
                return;
            }

            double? rightAscension = null;
            double? declination = null;
            try
            {
                (rightAscension, declination) = await telescopeControlService.GetCoordinatesAsync();
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not read telescope coordinates.");
            }

            // The selection may have changed while the request was in flight.
            if (!ReferenceEquals(mount, SelectedTelescopeMount))
            {
                return;
            }

            TelescopeRightAscension = CelestialCoordinateFormatter.FormatRightAscension(rightAscension);
            TelescopeDeclination = CelestialCoordinateFormatter.FormatDeclination(declination);

            await SyncTelescopeTrackingAsync(mount);
        }

        // The server is the source of truth: it may ignore a tracking request or be changed by another client.
        private async Task SyncTelescopeTrackingAsync(TelescopeMount mount)
        {
            if (IsTelescopeBusy || IsTelescopeMoving || telescopeSettingsGate.CurrentCount == 0)
            {
                return;
            }

            try
            {
                var tracking = await telescopeControlService.GetTrackingAsync();
                ApplyTelescopeTracking(mount, tracking);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not read telescope tracking state.");
            }
        }

        private void ApplyTelescopeTracking(TelescopeMount mount, bool tracking)
        {
            if (!ReferenceEquals(mount, SelectedTelescopeMount) || IsTelescopeBusy || TelescopeTracking == tracking)
            {
                return;
            }

            suppressTelescopeStateDispatch = true;
            TelescopeTracking = tracking;
            suppressTelescopeStateDispatch = false;
        }

        private void ResetTelescopeCoordinates()
        {
            TelescopeRightAscension = CelestialCoordinateFormatter.Unknown;
            TelescopeDeclination = CelestialCoordinateFormatter.Unknown;
        }
    }
}
