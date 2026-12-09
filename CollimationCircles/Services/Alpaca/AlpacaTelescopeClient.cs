using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca
{
    internal class AlpacaTelescopeClient : ITelescopeControlService
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private static readonly HttpClient defaultHttpClient = AlpacaHttpClientFactory.Create(TimeSpan.FromSeconds(5), 1);

        private const int ClientId = 7342;
        private const int TargetInvocationErrorNumber = -2146233069;

        private readonly HttpClient httpClient;
        private readonly SemaphoreSlim transactionLock = new(1, 1);
        private readonly SemaphoreSlim motionLock = new(1, 1);
        private readonly object selectionLock = new();
        // Each asynchronous operation (including the pulse loop) carries its own immutable target.
        private readonly AsyncLocal<OperationContext?> operationContext = new();

        private string serverAddress = string.Empty;
        private int serverPort;
        private TelescopeMount? selectedMount;
        private long selectionRevision;
        private long motionRevision;
        private TaskCompletionSource? activeStartStopSignal;
        private MotionTarget? motionTarget;
        private readonly List<MotionTarget> stopTargets = new();
        private readonly List<MotionTarget> pendingStarts = new();
        private readonly ConditionalWeakTable<TelescopeMount, DiscoveredEndpoint> discoveredEndpoints = new();
        private int clientTransactionId;
        private CancellationTokenSource? pulseGuideCancellationTokenSource;
        private Task? pulseGuideTask;
        private int potentiallyMovingAxes;
        private Dictionary<int, List<(double Min, double Max)>> axisRateLimits = new();
        private long cachedMountRevision = -1;

        private sealed record MotionTarget(string Address, int Port, TelescopeMount Mount, int Number, long MountRevision,
            long SelectionRevision, string UniqueId, Dictionary<int, List<(double Min, double Max)>> RateLimits)
        {
            public bool IdentityUncertain { get; set; }
            public bool MayHaveMoved { get; set; }
        }

        private sealed record OperationContext(MotionTarget Target, bool AllowStale = false,
            long? MotionRevision = null, Task? StopSignal = null);
        private sealed record DiscoveredEndpoint(string Address, int Port);

        public AlpacaTelescopeClient() : this(defaultHttpClient)
        {
        }

        internal AlpacaTelescopeClient(HttpClient httpClient)
        {
            this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        }

        public async Task<List<TelescopeMount>> DiscoverMountsAsync(string address, int port)
        {
            lock (selectionLock)
            {
                var newAddress = address.Trim();
                if (!string.Equals(serverAddress, newAddress, StringComparison.OrdinalIgnoreCase) || serverPort != port)
                {
                    serverAddress = newAddress;
                    serverPort = port;
                    selectedMount = null;
                    selectionRevision++;
                    axisRateLimits = new();
                    cachedMountRevision = -1;
                }
            }

            var endpoint = BuildManagementUri(address, port);
            using var response = await httpClient.GetAsync(endpoint).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            var mountList = new List<TelescopeMount>();

            if (!TryGetDeviceArray(json.RootElement, out var devicesElement))
            {
                return mountList;
            }

            foreach (var item in devicesElement.EnumerateArray())
            {
                var deviceType = TryReadString(item, "DeviceType");
                if (!string.Equals(deviceType, "Telescope", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryReadInt(item, "DeviceNumber", out var deviceNumber))
                {
                    continue;
                }

                var name = TryReadString(item, "DeviceName");
                var uniqueId = TryReadString(item, "UniqueID") ?? TryReadString(item, "UniqueId") ?? string.Empty;

                var mount = new TelescopeMount
                {
                    DeviceNumber = deviceNumber,
                    Name = string.IsNullOrWhiteSpace(name) ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultMountName").F(deviceNumber) : name,
                    UniqueId = uniqueId
                };
                lock (selectionLock)
                {
                    discoveredEndpoints.Add(mount, new DiscoveredEndpoint(address.Trim(), port));
                    ObserveIdentityUnderLock(address.Trim(), port, mount);
                }
                mountList.Add(mount);
            }

            var result = mountList.OrderBy(m => m.Name).ToList();
            logger.Info($"Discovered {result.Count} telescope mount(s) at {address}:{port}");
            return result;
        }

        public void SelectMount(TelescopeMount mount)
        {
            ArgumentNullException.ThrowIfNull(mount);
            lock (selectionLock)
            {
                if (discoveredEndpoints.TryGetValue(mount, out var endpoint)
                    && (!string.Equals(serverAddress, endpoint.Address, StringComparison.OrdinalIgnoreCase) || serverPort != endpoint.Port))
                    throw new InvalidOperationException("The telescope belongs to a different Alpaca server.");
                ObserveIdentityUnderLock(serverAddress, serverPort, mount);
                selectedMount = mount;
                selectionRevision++;
                axisRateLimits = new();
                cachedMountRevision = -1;
            }
        }

        public void ClearSelectedMount()
        {
            lock (selectionLock)
            {
                selectedMount = null;
                selectionRevision++;
                axisRateLimits = new();
                cachedMountRevision = -1;
            }
        }

        public async Task StartMotion(TelescopeDirection direction, double speed, CancellationToken token)
        {
            MotionTarget target;
            long revision;
            lock (selectionLock)
            {
                target = CaptureTarget();
                revision = motionRevision;
                pendingStarts.Add(target);
            }
            var entered = false;
            TaskCompletionSource? stopSignal = null;
            try
            {
                await motionLock.WaitAsync(token).ConfigureAwait(false);
                entered = true;
                lock (selectionLock)
                {
                    if (stopTargets.Count != 0 || pulseGuideTask is not null || Volatile.Read(ref potentiallyMovingAxes) != 0
                        || (motionTarget is { IdentityUncertain: true, MayHaveMoved: true }))
                        throw new InvalidOperationException("Previous telescope motion has not been stopped.");
                    if (revision != motionRevision)
                        throw new MotionStoppedException();
                    stopSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    activeStartStopSignal = stopSignal;
                    motionTarget = target;
                }
                operationContext.Value = new OperationContext(target, MotionRevision: revision, StopSignal: stopSignal.Task);
                try
                {
                    EnsureTargetCurrent(target);
                    await StartMotionCoreAsync(direction, speed, token).ConfigureAwait(false);
                }
                catch (StaleTelescopeSelectionException ex) when (pulseGuideTask is null && Volatile.Read(ref potentiallyMovingAxes) == 0)
                {
                    throw new MotionNotStartedException("Telescope selection changed before motion started.", ex);
                }
            }
            finally
            {
                lock (selectionLock)
                {
                    if (ReferenceEquals(activeStartStopSignal, stopSignal))
                        activeStartStopSignal = null;
                    if (motionTarget is null && !target.MayHaveMoved)
                        motionTarget = target;
                    var index = pendingStarts.FindIndex(item => ReferenceEquals(item, target));
                    if (index >= 0) pendingStarts.RemoveAt(index);
                }
                operationContext.Value = null;
                if (entered) motionLock.Release();
            }
        }

        private async Task StartMotionCoreAsync(TelescopeDirection direction, double speed, CancellationToken token)
        {
            try
            {
                await EnsureConnectedAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (await SendGetBoolAsync("atpark", token).ConfigureAwait(false))
                    throw new MotionNotStartedException("Cannot start motion while the mount is parked.");

                await EnsureMountQuiescentAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new MotionNotStartedException("Mount state could not be verified before motion.", ex);
            }
            catch (MotionNotStartedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or System.IO.IOException)
            {
                throw new MotionNotStartedException("Mount state could not be verified before motion.", ex);
            }
            token.ThrowIfCancellationRequested();

            var moveRate = Math.Abs(speed);

            var northSouthRate = direction switch
            {
                TelescopeDirection.Up or TelescopeDirection.UpLeft or TelescopeDirection.UpRight => moveRate,
                TelescopeDirection.Down or TelescopeDirection.DownLeft or TelescopeDirection.DownRight => -moveRate,
                _ => 0d
            };

            var eastWestRate = direction switch
            {
                TelescopeDirection.Right or TelescopeDirection.UpRight or TelescopeDirection.DownRight => moveRate,
                TelescopeDirection.Left or TelescopeDirection.UpLeft or TelescopeDirection.DownLeft => -moveRate,
                _ => 0d
            };

            // PulseGuide behaves the same on every server; MoveAxis rates are interpreted differently (INDI ignores the magnitude, ASCOM Device Hub rejects it).
            if ((eastWestRate != 0d || northSouthRate != 0d) && await ShouldUsePulseGuideAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                StartPulseGuideMotion(eastWestRate, northSouthRate, moveRate, token);
                return;
            }
            token.ThrowIfCancellationRequested();

            if (eastWestRate != 0d && northSouthRate != 0d)
            {
                if (await TryStartDiagonalMoveAxisMotionAsync(eastWestRate, northSouthRate, token).ConfigureAwait(false)
                    || await TryStartPulseGuideFallbackAsync(eastWestRate, northSouthRate, moveRate, token).ConfigureAwait(false))
                {
                    return;
                }

                throw new InvalidOperationException("Selected mount does not support MoveAxis or PulseGuide motion required for diagonal movement.");
            }

            if (eastWestRate != 0d)
            {
                if (await TryStartSingleAxisMoveAxisMotionAsync(eastWestRate, preferredAxis: 0, token).ConfigureAwait(false)
                    || await TryStartPulseGuideFallbackAsync(eastWestRate, northSouthRate, moveRate, token).ConfigureAwait(false))
                {
                    return;
                }

                throw new InvalidOperationException("Selected mount does not support MoveAxis or PulseGuide for east-west motion.");
            }

            if (northSouthRate != 0d)
            {
                if (await TryStartSingleAxisMoveAxisMotionAsync(northSouthRate, preferredAxis: 1, token).ConfigureAwait(false)
                    || await TryStartPulseGuideFallbackAsync(eastWestRate, northSouthRate, moveRate, token).ConfigureAwait(false))
                {
                    return;
                }

                throw new InvalidOperationException("Selected mount does not support MoveAxis or PulseGuide for north-south motion.");
            }
        }

        private async Task<bool> TryStartPulseGuideFallbackAsync(double eastWestRate, double northSouthRate, double moveRate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (await CanPulseGuideAsync(token).ConfigureAwait(false) != true)
            {
                return false;
            }

            token.ThrowIfCancellationRequested();
            StartPulseGuideMotion(eastWestRate, northSouthRate, moveRate, token);
            return true;
        }

        // Servers such as INDI refuse PulseGuide unless the mount is tracking; an unknown tracking state does not rule it out.
        private async Task<bool> ShouldUsePulseGuideAsync(CancellationToken token)
        {
            if (await CanPulseGuideAsync(token).ConfigureAwait(false) != true)
            {
                return false;
            }

            try
            {
                return await SendGetOptionalBoolAsync("tracking", token).ConfigureAwait(false) != false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (MotionStoppedException)
            {
                throw;
            }
            catch (StaleTelescopeSelectionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not read Tracking state.");
                return true;
            }
        }

        public async Task StopMotion()
        {
            MotionTarget target;
            bool knownStart;
            lock (selectionLock)
            {
                motionRevision++;
                activeStartStopSignal?.TrySetResult();
                knownStart = motionTarget is not null || pendingStarts.Count != 0;
                target = motionTarget ?? (pendingStarts.Count != 0 ? pendingStarts[0] : CaptureTarget());
                stopTargets.Add(target);
            }
            await motionLock.WaitAsync().ConfigureAwait(false);
            try
            {
                operationContext.Value = new OperationContext(target, AllowStale: true);
                bool noDispatchedMotion;
                lock (selectionLock)
                {
                    // The stop revision prevents any later motion dispatch under this same lock.
                    noDispatchedMotion = knownStart && !target.MayHaveMoved
                        && Volatile.Read(ref potentiallyMovingAxes) == 0;
                }
                if (noDispatchedMotion)
                {
                    await StopUndispatchedPulseLoopAsync().ConfigureAwait(false);
                }
                else
                {
                    await StopMotionCoreAsync().ConfigureAwait(false);
                }
                lock (selectionLock)
                {
                    if (!noDispatchedMotion)
                        EnsureStopIdentityUnderLock(target);
                    if (ReferenceEquals(motionTarget, target))
                        motionTarget = null;
                }
            }
            finally
            {
                operationContext.Value = null;
                motionLock.Release();
                lock (selectionLock)
                {
                    var index = stopTargets.FindIndex(item => ReferenceEquals(item, target));
                    if (index >= 0) stopTargets.RemoveAt(index);
                }
            }
        }

        private async Task StopUndispatchedPulseLoopAsync()
        {
            pulseGuideCancellationTokenSource?.Cancel();
            if (pulseGuideTask is not { } task)
                return;
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "PulseGuide loop ended before dispatch.");
            }
            pulseGuideTask = null;
            pulseGuideCancellationTokenSource?.Dispose();
            pulseGuideCancellationTokenSource = null;
        }

        private async Task StopMotionCoreAsync()
        {
            pulseGuideCancellationTokenSource?.Cancel();
            EnsureStopIdentity(operationContext.Value!.Target);
            try
            {
                await SendPutAsync("abortslew").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "AbortSlew failed, falling back to MoveAxis=0 on each axis.");
            }

            await TryStopAxisAsync(0).ConfigureAwait(false);
            await TryStopAxisAsync(1).ConfigureAwait(false);
            Exception? pulseFailure = null;
            try
            {
                await StopPulseGuideMotionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                pulseFailure = ex;
                logger.Warn(ex, "PulseGuide stop could not be confirmed.");
            }

            EnsureStopIdentity(operationContext.Value!.Target);
            if (Volatile.Read(ref potentiallyMovingAxes) != 0 || pulseFailure is not null)
            {
                throw new InvalidOperationException("Telescope motion could not be confirmed stopped.", pulseFailure);
            }
            lock (selectionLock)
            {
                var target = operationContext.Value!.Target;
                if (target.MayHaveMoved && (string.IsNullOrWhiteSpace(target.UniqueId)
                    || target.SelectionRevision != selectionRevision))
                {
                    target.IdentityUncertain = true;
                    throw new InvalidOperationException("The telescope identity cannot be confirmed after selection or endpoint changes.");
                }
            }
        }

        private async Task<bool?> CanPulseGuideAsync(CancellationToken token)
        {
            try
            {
                return await SendGetOptionalBoolAsync("canpulseguide", token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (MotionStoppedException)
            {
                throw;
            }
            catch (StaleTelescopeSelectionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not read CanPulseGuide capability.");
                return null;
            }
        }

        private async Task EnsureMountQuiescentAsync(CancellationToken token)
        {
            if (await SendGetBoolAsync("slewing", token).ConfigureAwait(false))
                throw new MotionNotStartedException("Cannot start manual motion while the mount is already slewing.");

            var canPulseGuide = await SendGetOptionalBoolAsync("canpulseguide", token).ConfigureAwait(false);
            var isPulseGuiding = canPulseGuide == false
                ? false
                : await SendGetOptionalBoolAsync("ispulseguiding", token, notImplementedValue: false).ConfigureAwait(false);
            if (isPulseGuiding != false)
                throw new MotionNotStartedException("Cannot start manual motion unless pulse-guiding state is known to be stopped.");
        }

        private void StartPulseGuideMotion(double eastWestRate, double northSouthRate, double speed, CancellationToken startToken)
        {
            startToken.ThrowIfCancellationRequested();
            EnsureTargetCurrent(operationContext.Value!.Target);

            var directions = GetPulseGuideDirections(eastWestRate, northSouthRate);
            if (directions.Count == 0)
            {
                return;
            }

            var pulseDurationMs = GetPulseDurationMilliseconds(speed);
            var cancellationTokenSource = new CancellationTokenSource();
            pulseGuideCancellationTokenSource = cancellationTokenSource;
            var token = cancellationTokenSource.Token;

            pulseGuideTask = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var cycleStart = Stopwatch.GetTimestamp();
                        foreach (var direction in directions)
                        {
                            if (token.IsCancellationRequested)
                            {
                                break;
                            }
                            try
                            {
                                await PulseGuideAsync(direction, pulseDurationMs, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (StaleTelescopeSelectionException)
                            {
                                return;
                            }
                            catch (MotionStoppedException)
                            {
                                return;
                            }
                        }

                        // PulseGuide moves at a fixed guide rate, so the requested speed is the share of the cycle spent pulsing.
                        var remainingMs = PulseCycleMilliseconds - (int)Stopwatch.GetElapsedTime(cycleStart).TotalMilliseconds;
                        try
                        {
                            await Task.Delay(Math.Max(20, remainingMs), token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "PulseGuide motion loop failed.");
                    throw;
                }
            });

            logger.Info($"Using PulseGuide fallback for motion. duration={pulseDurationMs}ms directions={string.Join(',', directions)}");
        }

        private async Task StopPulseGuideMotionAsync()
        {
            if (pulseGuideTask is not { } task)
            {
                return;
            }

            pulseGuideCancellationTokenSource?.Cancel();
            await task.ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (await ReadPulseGuidingAsync(timeout.Token).ConfigureAwait(false))
            {
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
            }

            pulseGuideTask = null;
            pulseGuideCancellationTokenSource?.Dispose();
            pulseGuideCancellationTokenSource = null;
        }

        private async Task<bool> ReadPulseGuidingAsync(CancellationToken token)
        {
            var transactionId = await NextClientTransactionIdAsync().ConfigureAwait(false);
            var uri = BuildTelescopeUri("ispulseguiding", transactionId);
            using var response = await httpClient.GetAsync(uri, token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            // Servers such as INDI do not implement IsPulseGuiding, so there is nothing to wait for.
            if (TryReadInt(json.RootElement, "ErrorNumber", out var errorNumber) && errorNumber == 1025)
            {
                return false;
            }
            response.EnsureSuccessStatusCode();
            EnsureSuccess(json.RootElement, "ispulseguiding");
            if (!TryReadBool(json.RootElement, "Value", out var value))
            {
                throw new InvalidOperationException("Invalid IsPulseGuiding response.");
            }
            return value;
        }

        private async Task PulseGuideAsync(int direction, int durationMilliseconds, CancellationToken token)
        {
            await SendPutAsync("pulseguide", token, ("Direction", direction.ToString()), ("Duration", durationMilliseconds.ToString())).ConfigureAwait(false);
        }

        private static List<int> GetPulseGuideDirections(double eastWestRate, double northSouthRate)
        {
            var directions = new List<int>(2);

            if (northSouthRate > 0d)
            {
                directions.Add(0);
            }
            else if (northSouthRate < 0d)
            {
                directions.Add(1);
            }

            if (eastWestRate > 0d)
            {
                directions.Add(2);
            }
            else if (eastWestRate < 0d)
            {
                directions.Add(3);
            }

            return directions;
        }

        private const int PulseCycleMilliseconds = 400;

        internal static int GetPulseDurationMilliseconds(double speed)
        {
            var fraction = TelescopeSpeedScale.ToLogarithmicFraction(TelescopeSpeedScale.ToMultiplier(speed));
            var scaled = (int)Math.Round(PulseCycleMilliseconds * fraction);
            return Math.Clamp(scaled, 50, PulseCycleMilliseconds);
        }

        public async Task<bool> GetTrackingAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            return await SendGetBoolAsync("tracking").ConfigureAwait(false);
        }

        public async Task SetTrackingAsync(bool tracking)
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            logger.Info("Alpaca PUT tracking={0}", tracking);
            await SendPutAsync("tracking", ("Tracking", tracking ? "true" : "false")).ConfigureAwait(false);
        }

        public async Task<(double? FocalLengthMm, double? ApertureMm)> GetOpticsAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            await EnsureConnectedAsync().ConfigureAwait(false);

            double? focalLength = await TryGetDoubleAsync("focallength").ConfigureAwait(false);
            double? aperture = await TryGetDoubleAsync("aperturediameter").ConfigureAwait(false);

            if (aperture is null)
            {
                var area = await TryGetDoubleAsync("aperturearea").ConfigureAwait(false);
                if (area is > 0)
                {
                    aperture = 2.0 * Math.Sqrt(area.Value / Math.PI);
                }
            }

            double? focalMm = focalLength is > 0 ? focalLength * 1000.0 : null;
            double? apertureMm = aperture is > 0 ? aperture * 1000.0 : null;
            logger.Info("Telescope optics: focal length={0} mm, aperture={1} mm", focalMm, apertureMm);
            return (focalMm, apertureMm);
        }

        public async Task<(double? RightAscensionHours, double? DeclinationDegrees)> GetCoordinatesAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            var rightAscension = await TryGetDoubleAsync("rightascension", logUnavailable: false).ConfigureAwait(false);
            var declination = await TryGetDoubleAsync("declination", logUnavailable: false).ConfigureAwait(false);
            return (rightAscension, declination);
        }

        private async Task<double?> TryGetDoubleAsync(string endpoint, bool logUnavailable = true)
        {
            try
            {
                var transactionId = await NextClientTransactionIdAsync().ConfigureAwait(false);
                var uri = BuildTelescopeUri(endpoint, transactionId);
                using var response = await httpClient.GetAsync(uri).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (logUnavailable)
                    {
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        logger.Info($"Telescope property {endpoint} not available: HTTP {(int)response.StatusCode} {body}");
                    }
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
                EnsureSuccess(json.RootElement, endpoint);

                if (TryGetProperty(json.RootElement, "Value", out var value) && value.TryGetDouble(out var result))
                {
                    return result;
                }
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"Could not read telescope property {endpoint}.");
            }

            return null;
        }

        public async Task<bool> GetParkedAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            return await SendGetBoolAsync("atpark").ConfigureAwait(false);
        }

        public async Task ParkAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            await SendPutAsync("park").ConfigureAwait(false);
        }

        public async Task UnparkAsync()
        {
            operationContext.Value = new OperationContext(CaptureTarget());
            await SendPutAsync("unpark").ConfigureAwait(false);
        }

        private Task MoveAxisAsync(int axis, double rate)
        {
            return SendPutAsync("moveaxis", ("Axis", axis.ToString()), ("Rate", rate.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        private async Task EnsureConnectedAsync(CancellationToken token = default)
        {
            try
            {
                if (await SendGetBoolAsync("connected", token).ConfigureAwait(false))
                {
                    return;
                }

                token.ThrowIfCancellationRequested();
                await AwaitPreflightAsync(SendPutAsync("connected", ("Connected", "true")), CancellationToken.None).ConfigureAwait(false);
                logger.Info("Telescope device was not connected; connected it.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (StaleTelescopeSelectionException)
            {
                throw;
            }
            catch (MotionStoppedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not verify/establish telescope connection.");
            }
        }

        private async Task<double> ClampRateAsync(int axis, double rate, CancellationToken token)
        {
            if (rate == 0d)
            {
                return 0d;
            }

            var rateLimits = operationContext.Value!.Target.RateLimits;
            if (!rateLimits.TryGetValue(axis, out var limits))
            {
                limits = await ReadAxisRateLimitsAsync(axis, token).ConfigureAwait(false);
                if (limits is null) return rate;
                rateLimits[axis] = limits;
            }

            var magnitude = Math.Abs(rate);
            double? lower = null;
            var minimum = double.MaxValue;
            foreach (var (min, max) in limits)
            {
                if (magnitude >= min && magnitude <= max) return rate;
                if (max < magnitude && (lower is null || max > lower.Value)) lower = max;
                minimum = Math.Min(minimum, min);
            }

            var clamped = lower ?? minimum;
            logger.Info("MoveAxis rate {0} adjusted to {1} for axis {2} using advertised ranges.", rate, Math.Sign(rate) * clamped, axis);
            return Math.Sign(rate) * clamped;
        }

        private async Task<List<(double Min, double Max)>?> ReadAxisRateLimitsAsync(int axis, CancellationToken token)
        {
            return await AwaitPreflightAsync(ReadAxisRateLimitsCoreAsync(axis, token), token).ConfigureAwait(false);
        }

        private async Task<List<(double Min, double Max)>?> ReadAxisRateLimitsCoreAsync(int axis, CancellationToken token)
        {
            try
            {
                var transactionId = await NextClientTransactionIdAsync(token).ConfigureAwait(false);
                var uri = BuildTelescopeUri("axisrates", transactionId, ("Axis", axis.ToString()));
                using var response = await httpClient.GetAsync(uri, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                EnsureSuccess(json.RootElement, "axisrates");

                if (!TryGetProperty(json.RootElement, "Value", out var value) || value.ValueKind != JsonValueKind.Array)
                    throw new FormatException("AxisRates must contain an array of ranges.");

                var limits = new List<(double Min, double Max)>();
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !TryGetProperty(item, "Minimum", out var minElement) || !minElement.TryGetDouble(out var min)
                        || !TryGetProperty(item, "Maximum", out var maxElement) || !maxElement.TryGetDouble(out var max)
                        || !double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max <= 0 || min > max)
                        throw new FormatException("AxisRates contains an invalid range.");
                    limits.Add((min, max));
                }

                if (limits.Count == 0)
                {
                    logger.Warn("Axis {0} returned no AxisRates; attempting the requested rate without clamping.", axis);
                    return null;
                }
                return limits;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.IO.IOException
                or JsonException or FormatException or InvalidOperationException)
            {
                logger.Warn(ex, "Could not read AxisRates for axis {0}; attempting the requested rate without clamping.", axis);
                return null;
            }
        }

        private Task<bool> SendGetBoolAsync(string endpoint)
        {
            return SendGetBoolAsync(endpoint, CancellationToken.None);
        }

        private Task<bool> SendGetBoolAsync(string endpoint, params (string Name, string Value)[] parameters)
        {
            return SendGetBoolAsync(endpoint, CancellationToken.None, parameters);
        }

        private async Task<bool> SendGetBoolAsync(string endpoint, CancellationToken token, params (string Name, string Value)[] parameters)
        {
            return await AwaitPreflightAsync(SendGetBoolCoreAsync(endpoint, token, parameters), token).ConfigureAwait(false);
        }

        private async Task<bool> SendGetBoolCoreAsync(string endpoint, CancellationToken token, params (string Name, string Value)[] parameters)
        {
            var transactionId = await NextClientTransactionIdAsync(token).ConfigureAwait(false);
            EnsureCurrentOperation();
            var uri = BuildTelescopeUri(endpoint, transactionId, parameters);
            using var response = await httpClient.GetAsync(uri, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            EnsureSuccess(json.RootElement, endpoint);
            if (!TryReadBool(json.RootElement, "Value", out var value))
                throw new InvalidOperationException($"Alpaca call '{endpoint}' returned an invalid boolean.");
            return value;
        }

        private async Task<bool?> SendGetOptionalBoolAsync(string endpoint, CancellationToken token, bool? notImplementedValue = null)
        {
            return await AwaitPreflightAsync(SendGetOptionalBoolCoreAsync(endpoint, token, notImplementedValue), token).ConfigureAwait(false);
        }

        private async Task<bool?> SendGetOptionalBoolCoreAsync(string endpoint, CancellationToken token, bool? notImplementedValue)
        {
            var transactionId = await NextClientTransactionIdAsync(token).ConfigureAwait(false);
            EnsureCurrentOperation();
            var uri = BuildTelescopeUri(endpoint, transactionId);
            using var response = await httpClient.GetAsync(uri, token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (!TryReadInt(json.RootElement, "ErrorNumber", out var errorNumber))
            {
                response.EnsureSuccessStatusCode();
                throw new InvalidOperationException($"Alpaca call '{endpoint}' returned no valid error number.");
            }

            if (errorNumber == 1025) return notImplementedValue;
            response.EnsureSuccessStatusCode();
            EnsureSuccess(json.RootElement, endpoint);
            if (!TryReadBool(json.RootElement, "Value", out var value))
                throw new InvalidOperationException($"Alpaca call '{endpoint}' returned an invalid boolean.");
            return value;
        }

        private void EnsureCurrentOperation()
        {
            var context = operationContext.Value ?? throw new InvalidOperationException("No telescope operation is active.");
            if (!context.AllowStale)
                EnsureTargetCurrent(context.Target);
        }

        private Task SendPutAsync(string endpoint, params (string Name, string Value)[] parameters)
        {
            return SendPutAsync(endpoint, CancellationToken.None, parameters);
        }

        private async Task SendPutAsync(string endpoint, CancellationToken token, params (string Name, string Value)[] parameters)
        {
            var transactionId = await NextClientTransactionIdAsync().ConfigureAwait(false);
            var uri = BuildTelescopeUri(endpoint, transactionId);

            if (string.Equals(endpoint, "moveaxis", StringComparison.OrdinalIgnoreCase))
            {
                var axis = parameters.FirstOrDefault(p => string.Equals(p.Name, "Axis", StringComparison.OrdinalIgnoreCase)).Value;
                var rate = parameters.FirstOrDefault(p => string.Equals(p.Name, "Rate", StringComparison.OrdinalIgnoreCase)).Value;
                logger.Debug($"Alpaca PUT moveaxis txId={transactionId} axis={axis} rate={rate} uri={uri}");
            }

            var payload = new List<KeyValuePair<string, string>>(parameters.Length + 2)
            {
                new("ClientID", ClientId.ToString()),
                new("ClientTransactionID", transactionId.ToString())
            };

            foreach (var parameter in parameters)
            {
                payload.Add(new KeyValuePair<string, string>(parameter.Name, parameter.Value));
            }

            using var content = new FormUrlEncodedContent(payload);
            Task<HttpResponseMessage> request;
            var context = operationContext.Value ?? throw new InvalidOperationException("No telescope operation is active.");
            var isStop = context.AllowStale || (string.Equals(endpoint, "moveaxis", StringComparison.OrdinalIgnoreCase)
                && parameters.Any(p => p.Name == "Rate" && p.Value == "0"));
            if (isStop)
            {
                lock (selectionLock)
                {
                    EnsureStopIdentityUnderLock(context.Target);
                    Task<HttpResponseMessage>? pending = null;
                    if (!context.Target.Mount.TryUseEndpoint(context.Target.MountRevision,
                        () => pending = httpClient.PutAsync(uri, content, token)))
                    {
                        context.Target.IdentityUncertain = true;
                        throw new InvalidOperationException("The original telescope endpoint identity is uncertain; stop was not confirmed.");
                    }
                    request = pending!;
                }
            }
            else
            {
                // Validation and dispatch must be atomic with both selection and device-number changes.
                lock (selectionLock)
                {
                    EnsureTargetCurrentUnderLock(context.Target);
                    EnsureMotionCurrentUnderLock(context);
                    Task<HttpResponseMessage>? pending = null;
                    if (!context.Target.Mount.TryUseEndpoint(context.Target.MountRevision,
                        () =>
                        {
                            if (string.Equals(endpoint, "moveaxis", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(endpoint, "pulseguide", StringComparison.OrdinalIgnoreCase))
                                context.Target.MayHaveMoved = true;
                            pending = httpClient.PutAsync(uri, content, token);
                        }))
                        throw new StaleTelescopeSelectionException();
                    request = pending!;
                }
            }
            using var response = await request.ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            EnsureSuccess(json.RootElement, endpoint);
        }

        private async Task<bool> CanMoveAxisAsync(int axis)
        {
            try
            {
                return await SendGetBoolAsync("canmoveaxis", ("Axis", axis.ToString())).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"Could not read CanMoveAxis for axis {axis}; proceeding with MoveAxis attempt.");
                return true;
            }
        }

        private async Task<bool> TryStartSingleAxisMoveAxisMotionAsync(double rate, int preferredAxis, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (await TryMoveAxisAsync(preferredAxis, rate, token).ConfigureAwait(false))
            {
                return true;
            }

            token.ThrowIfCancellationRequested();
            var fallbackAxis = preferredAxis == 0 ? 1 : 0;
            if (await TryMoveAxisAsync(fallbackAxis, rate, token).ConfigureAwait(false))
            {
                logger.Warn($"MoveAxis failed on preferred axis {preferredAxis}; using axis {fallbackAxis} as fallback.");
                return true;
            }

            return false;
        }

        private async Task<bool> TryStartDiagonalMoveAxisMotionAsync(double eastWestRate, double northSouthRate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (await TryMoveAxisAsync(0, eastWestRate, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (await TryMoveAxisAsync(1, northSouthRate, token).ConfigureAwait(false))
                {
                    return true;
                }

                if (!await TryStopAxisAsync(0).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Could not stop the first axis after a failed diagonal movement.");
                }
            }

            token.ThrowIfCancellationRequested();
            if (await TryMoveAxisAsync(1, eastWestRate, token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (await TryMoveAxisAsync(0, northSouthRate, token).ConfigureAwait(false))
                {
                    return true;
                }

                if (!await TryStopAxisAsync(1).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Could not stop the first axis after a failed diagonal movement.");
                }
            }

            return false;
        }

        private async Task<bool> TryMoveAxisAsync(int axis, double rate, CancellationToken token)
        {
            var clampedRate = await ClampRateAsync(axis, rate, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            EnsureTargetCurrent(operationContext.Value!.Target);
            var mask = 1 << axis;
            var previous = Interlocked.Or(ref potentiallyMovingAxes, mask);
            try
            {
                await MoveAxisAsync(axis, clampedRate).ConfigureAwait(false);
                return true;
            }
            catch (StaleTelescopeSelectionException)
            {
                if ((previous & mask) == 0)
                    Interlocked.And(ref potentiallyMovingAxes, ~mask);
                throw;
            }
            catch (MotionStoppedException)
            {
                if ((previous & mask) == 0)
                    Interlocked.And(ref potentiallyMovingAxes, ~mask);
                throw;
            }
            catch (AlpacaRequestException ex) when (ex.ErrorNumber == 0x400)
            {
                if ((previous & mask) == 0)
                {
                    Interlocked.And(ref potentiallyMovingAxes, ~mask);
                }
                logger.Debug(ex, $"MoveAxis is not implemented on axis {axis}.");
                return false;
            }
            catch (AlpacaRequestException ex) when (ex.ErrorNumber == TargetInvocationErrorNumber)
            {
                if (!await TryStopAxisAsync(axis).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"MoveAxis failed on axis {axis} and the server rejected the zero-rate stop command.", ex);
                }
                logger.Warn(ex, "MoveAxis returned a target invocation error on axis {0}; the server accepted a zero-rate command before another motion path was tried.", axis);
                return false;
            }
        }

        private async Task<int?> ResolveSingleAxisAsync(int preferredAxis)
        {
            if (await CanMoveAxisAsync(preferredAxis).ConfigureAwait(false))
            {
                return preferredAxis;
            }

            var fallbackAxis = preferredAxis == 0 ? 1 : 0;
            if (await CanMoveAxisAsync(fallbackAxis).ConfigureAwait(false))
            {
                logger.Warn($"MoveAxis not supported on preferred axis {preferredAxis}; using axis {fallbackAxis} as fallback.");
                return fallbackAxis;
            }

            return null;
        }

        private async Task<bool> TryStopAxisAsync(int axis)
        {
            try
            {
                await MoveAxisAsync(axis, 0d).ConfigureAwait(false);
                Interlocked.And(ref potentiallyMovingAxes, ~(1 << axis));
                return true;
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"Failed to stop MoveAxis on axis {axis}.");
                return false;
            }
        }

        private Uri BuildTelescopeUri(string endpoint, int transactionId, params (string Name, string Value)[] parameters)
        {
            var target = operationContext.Value?.Target ?? throw new InvalidOperationException("No telescope operation is active.");
            var host = NormalizeHost(target.Address);

            var query = new List<string>(parameters.Length + 2)
            {
                $"ClientID={ClientId}",
                $"ClientTransactionID={transactionId}"
            };

            foreach (var parameter in parameters)
            {
                query.Add($"{Uri.EscapeDataString(parameter.Name)}={Uri.EscapeDataString(parameter.Value)}");
            }

            var queryString = string.Join("&", query);
            return new Uri($"http://{host}:{target.Port}/api/v1/telescope/{target.Number}/{endpoint}?{queryString}");
        }

        private static Uri BuildManagementUri(string address, int port)
        {
            var host = NormalizeHost(address);
            return new Uri($"http://{host}:{port}/management/v1/configureddevices");
        }

        private static string NormalizeHost(string address)
        {
            var host = address.Trim().Trim('[', ']');
            if (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return $"[{host}]";
            }

            return host;
        }

        private static bool TryGetDeviceArray(JsonElement root, out JsonElement devices)
        {
            if (root.ValueKind == JsonValueKind.Array)
            {
                devices = root;
                return true;
            }

            if (TryGetProperty(root, "Value", out var value) && value.ValueKind == JsonValueKind.Array)
            {
                devices = value;
                return true;
            }

            devices = default;
            return false;
        }

        private static void EnsureSuccess(JsonElement root, string endpoint)
        {
            if (!TryReadInt(root, "ErrorNumber", out var errorNumber))
            {
                throw new InvalidOperationException($"Alpaca call '{endpoint}' returned no valid error number.");
            }
            if (errorNumber == 0)
            {
                return;
            }

            var errorMessage = TryReadString(root, "ErrorMessage") ?? "Unknown Alpaca error";
            throw new AlpacaRequestException(errorNumber, $"Alpaca call '{endpoint}' failed: {errorNumber} {errorMessage}");
        }

        private sealed class AlpacaRequestException(int errorNumber, string message) : InvalidOperationException(message)
        {
            public int ErrorNumber { get; } = errorNumber;
        }

        private static bool TryReadInt(JsonElement element, string propertyName, out int value)
        {
            if (TryGetProperty(element, propertyName, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value))
            {
                return true;
            }

            value = default;
            return false;
        }

        private static bool TryReadBool(JsonElement element, string propertyName, out bool value)
        {
            if (TryGetProperty(element, propertyName, out var property) && property.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }

            if (TryGetProperty(element, propertyName, out property) && property.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }

            value = default;
            return false;
        }

        private static string? TryReadString(JsonElement element, string propertyName)
        {
            if (TryGetProperty(element, propertyName, out var property) && property.ValueKind == JsonValueKind.String)
            {
                return property.GetString();
            }

            return null;
        }

        private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }

        private async Task<int> NextClientTransactionIdAsync(CancellationToken token = default)
        {
            await transactionLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return ++clientTransactionId;
            }
            finally
            {
                transactionLock.Release();
            }
        }

        private async Task<T> AwaitPreflightAsync<T>(Task<T> task, CancellationToken token)
        {
            try
            {
                var signal = operationContext.Value?.StopSignal;
                if (signal is not null)
                {
                    await Task.WhenAny(task, signal).WaitAsync(token).ConfigureAwait(false);
                    if (signal.IsCompleted)
                        throw new MotionStoppedException();
                }
                return await task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _ = ObserveAbandonedPreflightAsync(task);
                throw;
            }
        }

        private async Task AwaitPreflightAsync(Task task, CancellationToken token)
        {
            await AwaitPreflightAsync(WaitForCompletionAsync(task), token).ConfigureAwait(false);
        }

        private static async Task<bool> WaitForCompletionAsync(Task task)
        {
            await task.ConfigureAwait(false);
            return true;
        }

        private static async Task ObserveAbandonedPreflightAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { logger.Debug(ex, "Abandoned telescope preflight request failed."); }
        }

        private MotionTarget CaptureTarget()
        {
            lock (selectionLock)
            {
                var mount = selectedMount ?? throw new InvalidOperationException("No telescope mount is selected.");
                var (number, revision) = mount.CaptureEndpoint();
                if (cachedMountRevision != revision)
                {
                    axisRateLimits = new();
                    cachedMountRevision = revision;
                }
                return new MotionTarget(serverAddress, serverPort, mount, number, revision, selectionRevision, mount.UniqueId, axisRateLimits);
            }
        }

        private void ObserveIdentityUnderLock(string address, int port, TelescopeMount mount)
        {
            if (motionTarget is { } target)
                ObserveIdentityForTargetUnderLock(target, address, port, mount);
            foreach (var stopTarget in stopTargets)
                ObserveIdentityForTargetUnderLock(stopTarget, address, port, mount);
            foreach (var startTarget in pendingStarts)
                ObserveIdentityForTargetUnderLock(startTarget, address, port, mount);
        }

        private static void ObserveIdentityForTargetUnderLock(MotionTarget target, string address, int port, TelescopeMount mount)
        {
            if (target.Port != port || !string.Equals(target.Address, address, StringComparison.OrdinalIgnoreCase)
                || target.Number != mount.CaptureEndpoint().Number)
                return;
            if (ReferenceEquals(target.Mount, mount) && string.Equals(target.UniqueId, mount.UniqueId, StringComparison.Ordinal))
                return;
            if (string.IsNullOrWhiteSpace(target.UniqueId) || string.IsNullOrWhiteSpace(mount.UniqueId)
                || !string.Equals(target.UniqueId, mount.UniqueId, StringComparison.Ordinal))
                target.IdentityUncertain = true;
        }

        private void EnsureStopIdentity(MotionTarget target)
        {
            lock (selectionLock)
                EnsureStopIdentityUnderLock(target);
        }

        private static void EnsureStopIdentityUnderLock(MotionTarget target)
        {
            if (!target.Mount.IsCurrentEndpoint(target.MountRevision)
                || !string.Equals(target.UniqueId, target.Mount.UniqueId, StringComparison.Ordinal))
                target.IdentityUncertain = true;
            if (target.IdentityUncertain)
                throw new InvalidOperationException("The original telescope endpoint identity is uncertain; stop was not confirmed.");
        }

        private void EnsureTargetCurrent(MotionTarget target)
        {
            lock (selectionLock)
            {
                EnsureTargetCurrentUnderLock(target);
                if (!target.Mount.IsCurrentEndpoint(target.MountRevision))
                    throw new StaleTelescopeSelectionException();
            }
        }

        private void EnsureTargetCurrentUnderLock(MotionTarget target)
        {
            if (target.IdentityUncertain || selectionRevision != target.SelectionRevision || !ReferenceEquals(selectedMount, target.Mount))
                throw new StaleTelescopeSelectionException();
        }

        private void EnsureMotionCurrentUnderLock(OperationContext context)
        {
            if (context.MotionRevision is long revision && revision != motionRevision)
                throw new MotionStoppedException();
        }

        private sealed class StaleTelescopeSelectionException() : InvalidOperationException("The telescope selection or endpoint changed during the operation.") { }
        private sealed class MotionStoppedException() : OperationCanceledException("Telescope motion was stopped.") { }
    }
}
