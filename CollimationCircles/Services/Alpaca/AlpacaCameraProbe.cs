using ASCOM.Alpaca.Clients;
using ASCOM.Common.Alpaca;
using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Direct device-number probing for servers that do not answer the management API.
internal static class AlpacaCameraProbe
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    public static async Task<List<Camera>> ProbeAsync(string address, int port, int maxDeviceNumber, CancellationToken token)
    {
        var cameras = new List<Camera>();

        for (int deviceNumber = 0; deviceNumber <= maxDeviceNumber; deviceNumber++)
        {
            token.ThrowIfCancellationRequested();
            var dev = new AlpacaCamera(ServiceType.Http, address, port, deviceNumber, true, null);
            try
            {
                var cameraName = await Task.Run(() =>
                {
                    dev.Connected = true;
                    return dev.Name;
                });

                cameras.Add(new Camera
                {
                    Index = cameras.Count,
                    Name = string.IsNullOrWhiteSpace(cameraName)
                        ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultCameraName").F(deviceNumber)
                        : cameraName,
                    APIType = APIType.Alpaca,
                    ServerAddress = address,
                    ServerPort = port,
                    DeviceNumber = deviceNumber
                });
            }
            catch (ASCOM.DriverException ex) when (IsExpectedProbeMiss(ex))
            {
                logger.Trace($"Alpaca camera probe skipped for {address}:{port} device {deviceNumber}: {ex.Message}");
            }
            catch (TimeoutException ex)
            {
                logger.Warn($"Alpaca server {address}:{port} is unreachable, aborting probe: {ex.Message}");
                break;
            }
            catch (Exception ex)
            {
                logger.Debug($"Alpaca camera probe failed for {address}:{port} device {deviceNumber}: {ex.Message}");
            }
            finally
            {
                try { dev.Connected = false; } catch { }
                try { dev.Dispose(); } catch (Exception ex) { logger.Warn($"Alpaca device dispose failed: {ex.Message}"); }
            }
        }

        logger.Info($"Direct camera probing found {cameras.Count} camera(s) at {address}:{port}");
        return cameras;
    }

    private static bool IsExpectedProbeMiss(ASCOM.DriverException ex)
    {
        return ex.Message.Contains("\"ErrorNumber\":1003", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("\"ErrorNumber\":1004", StringComparison.OrdinalIgnoreCase);
    }
}
