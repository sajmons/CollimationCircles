using CollimationCircles.Devices;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Alpaca implementation of IMountMotionCommands. Directional motion uses MoveAxis, or timed PulseGuide cycles on tracking mounts that
// support it. After an ambiguous dispatch no new motion is accepted for the lifetime of the provider connection.
internal sealed class AlpacaMountMotionFeatureAdapter : IDeviceFeatureAdapter<IMountMotionCommands>
{
    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    private const long CatalogRevision = 1;
    private const int PulseCycleMilliseconds = 400;
    private const int NotImplementedError = 0x400;
    private const int TargetInvocationError = -2146233069;
    private const int PropertyNotImplementedError = 1024;
    private const int PropertyNotImplementedErrorAlternative = 1025;

    private readonly TimeSpan settleTimeout;
    private readonly TimeSpan pulseDrainTimeout;

    public AlpacaMountMotionFeatureAdapter() : this(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5)) { }

    internal AlpacaMountMotionFeatureAdapter(TimeSpan settleTimeout, TimeSpan pulseDrainTimeout)
    {
        this.settleTimeout = settleTimeout;
        this.pulseDrainTimeout = pulseDrainTimeout;
    }

    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IMountMotionCommands>? feature)
    {
        feature = null;
        if (!AlpacaMountFeatures.TryBind(connection, device, out var alpaca, out var revision)) return false;
        var state = alpaca!.GetDeviceState(device, () => new MotionState());
        feature = new DeviceFeature<IMountMotionCommands>(device, new MotionFeature(alpaca, device, revision, state, settleTimeout, pulseDrainTimeout));
        return true;
    }

    // Share of the cycle spent pulsing: PulseGuide moves at a fixed guide rate, so the requested speed only sets the duty cycle.
    internal static int GetPulseDurationMilliseconds(double speed)
    {
        var fraction = TelescopeSpeedScale.ToLogarithmicFraction(TelescopeSpeedScale.ToMultiplier(speed));
        return Math.Clamp((int)Math.Round(PulseCycleMilliseconds * fraction), 50, PulseCycleMilliseconds);
    }

    internal static string RateId(double multiplier) => multiplier.ToString(CultureInfo.InvariantCulture);

    private sealed class MotionState
    {
        public object Sync { get; } = new();
        // Serializes start and stop sequences; a start never queues behind another one.
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long StopVersion { get; set; }
        public CancellationTokenSource? StartCancellation { get; set; }
        public CancellationTokenSource? PulseCancellation { get; set; }
        public Task? PulseTask { get; set; }
        public bool PulseUsed { get; set; }
        // Bit 0 is the primary and bit 1 the secondary axis: set when a non-zero MoveAxis may be in effect.
        public int Axes { get; set; }
        public bool MayHaveMoved { get; set; }
        public bool Indeterminate { get; set; }
        public bool StopAccepted { get; set; }
        public bool ObserveRequired { get; set; }
    }

    private enum PutResult { Done, Skipped, Error, Unknown }

    private readonly record struct PutOutcome(PutResult Result, int ErrorNumber = 0);

    private enum MoveResult { Started, Unsupported, Refused, Unknown, Skipped }

    private sealed class MotionFeature(
        AlpacaDeviceProvider.ProviderConnection connection,
        DeviceIdentity identity,
        long? revision,
        MotionState state,
        TimeSpan settleTimeout,
        TimeSpan pulseDrainTimeout) : IMountMotionCommands
    {
        private readonly Dictionary<int, List<(double Min, double Max)>> rateLimits = [];

        public DeviceIdentity Identity => identity;

        public Task<MountMotionRateCatalog> GetMotionRatesAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            connection.EnsureCurrent(revision);
            var rates = TelescopeSpeedScale.Multipliers.Select(m => new MountMotionRate(RateId(m), $"{RateId(m)}x"));
            return Task.FromResult(new MountMotionRateCatalog(identity, CatalogRevision, rates));
        }

        public async Task<DeviceCommandDispatch> RequestStartAsync(MountMotionRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            double? multiplier = request.RateRevision == CatalogRevision
                ? TelescopeSpeedScale.Multipliers.Cast<double?>().FirstOrDefault(m => RateId(m!.Value) == request.RateId)
                : null;
            if (multiplier is null) return DeviceCommandDispatch.NotSent;
            double speed = TelescopeSpeedScale.ToDegreesPerSecond(multiplier.Value);

            if (!state.Gate.Wait(0)) return DeviceCommandDispatch.NotSent;
            var startCancellation = new CancellationTokenSource();
            long version;
            lock (state.Sync)
            {
                if (state.Indeterminate || state.PulseTask is not null || state.Axes != 0)
                {
                    startCancellation.Dispose();
                    state.Gate.Release();
                    return DeviceCommandDispatch.NotSent;
                }
                version = state.StopVersion;
                state.StartCancellation = startCancellation;
            }

            try
            {
                // Preflight can be abandoned by the caller or a stop; dispatching is bound to the connection only, so a request that
                // already reached the device is always followed through and reported instead of being left unresolved.
                using var preflightLink = connection.Link(cancellationToken);
                using var preflight = CancellationTokenSource.CreateLinkedTokenSource(preflightLink.Token, startCancellation.Token);
                using var dispatch = connection.Link(CancellationToken.None);
                return await StartCoreAsync(request, speed, version, preflight.Token, dispatch.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRequestFailure(ex))
            {
                return DeviceCommandDispatch.NotSent;
            }
            finally
            {
                lock (state.Sync) state.StartCancellation = null;
                startCancellation.Dispose();
                state.Gate.Release();
            }
        }

        private async Task<DeviceCommandDispatch> StartCoreAsync(MountMotionRequest request, double speed, long version, CancellationToken preflight, CancellationToken dispatch)
        {
            preflight.ThrowIfCancellationRequested();
            int number = AlpacaMountFeatures.Resolve(connection, identity, revision);

            await EnsureConnectedAsync(number, preflight).ConfigureAwait(false);
            if (await ReadBoolAsync(number, "atpark", preflight).ConfigureAwait(false)) return DeviceCommandDispatch.NotSent;
            if (await ReadBoolAsync(number, "slewing", preflight).ConfigureAwait(false)) return DeviceCommandDispatch.NotSent;
            bool canPulse = await ReadCanPulseGuideAsync(number, preflight).ConfigureAwait(false);
            if (canPulse && await ReadPulseGuidingAsync(number, preflight).ConfigureAwait(false)) return DeviceCommandDispatch.NotSent;
            bool tracking = !canPulse || await ReadTrackingOrAssumeAsync(number, preflight).ConfigureAwait(false);

            double northSouth = request.NorthSouth switch { MountNorthSouthDirection.North => speed, MountNorthSouthDirection.South => -speed, _ => 0d };
            double eastWest = request.EastWest switch { MountEastWestDirection.East => speed, MountEastWestDirection.West => -speed, _ => 0d };

            if (canPulse && tracking) return await StartPulseAsync(number, request, speed, version, dispatch).ConfigureAwait(false);

            var result = await StartMoveAxesAsync(number, northSouth, eastWest, version, preflight, dispatch).ConfigureAwait(false);
            if (result is null)
            {
                if (!canPulse) return DeviceCommandDispatch.NotSent;
                return await StartPulseAsync(number, request, speed, version, dispatch).ConfigureAwait(false);
            }
            return result.Value;
        }

        // The mount can be connected on the server but report disconnected after a server restart; failures here are not fatal.
        private async Task EnsureConnectedAsync(int number, CancellationToken token)
        {
            try
            {
                if (!await ReadBoolAsync(number, "connected", token).ConfigureAwait(false))
                    await AlpacaDeviceRequests.PutAsync(connection, AlpacaMountFeatures.DeviceType, number, "connected", token, ("Connected", "true")).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not DeviceStatusException and not ObjectDisposedException && !(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                logger.Debug(ex, "Could not verify/establish telescope connection.");
            }
        }

        private async Task<bool> ReadTrackingOrAssumeAsync(int number, CancellationToken token)
        {
            try
            {
                return await ReadBoolAsync(number, "tracking", token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not DeviceStatusException and not ObjectDisposedException && !(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                return true;
            }
        }

        // Not every server implements pulse guiding; an unimplemented capability means it is unavailable.
        private async Task<bool> ReadCanPulseGuideAsync(int number, CancellationToken token)
        {
            try
            {
                return await ReadBoolAsync(number, "canpulseguide", token).ConfigureAwait(false);
            }
            catch (AlpacaErrorResponseException ex) when (ex.ErrorNumber is PropertyNotImplementedError or PropertyNotImplementedErrorAlternative)
            {
                return false;
            }
        }

        // Servers such as INDI do not implement IsPulseGuiding, so there is nothing to wait for.
        private async Task<bool> ReadPulseGuidingAsync(int number, CancellationToken token)
        {
            try
            {
                return await ReadBoolAsync(number, "ispulseguiding", token).ConfigureAwait(false);
            }
            catch (AlpacaErrorResponseException ex) when (ex.ErrorNumber is PropertyNotImplementedError or PropertyNotImplementedErrorAlternative)
            {
                return false;
            }
        }

        // Returns null when no axis assignment is supported, so the caller can fall back to pulse guiding.
        private async Task<DeviceCommandDispatch?> StartMoveAxesAsync(int number, double northSouth, double eastWest, long version, CancellationToken preflight, CancellationToken dispatch)
        {
            foreach (var candidate in BuildCandidates(northSouth, eastWest))
            {
                var clamped = new (int Axis, double Rate)[candidate.Length];
                for (int i = 0; i < candidate.Length; i++)
                    clamped[i] = (candidate[i].Axis, await ClampRateAsync(number, candidate[i].Axis, candidate[i].Rate, preflight).ConfigureAwait(false));

                switch (await DispatchCandidateAsync(number, clamped, version, preflight, dispatch).ConfigureAwait(false))
                {
                    case MoveResult.Started: return DeviceCommandDispatch.Accepted;
                    case MoveResult.Unsupported: continue;
                    case MoveResult.Refused: return DeviceCommandDispatch.Rejected;
                    case MoveResult.Unknown: return DeviceCommandDispatch.Indeterminate;
                    default: return DeviceCommandDispatch.NotSent;
                }
            }
            return null;
        }

        // Mounts differ in which axis carries which direction, so the swapped assignment is tried when the first is not implemented.
        private static List<(int Axis, double Rate)[]> BuildCandidates(double northSouth, double eastWest)
        {
            const int primary = 0, secondary = 1;
            if (northSouth != 0d && eastWest != 0d)
                return [[(primary, eastWest), (secondary, northSouth)], [(secondary, eastWest), (primary, northSouth)]];
            if (eastWest != 0d)
                return [[(primary, eastWest)], [(secondary, eastWest)]];
            return [[(secondary, northSouth)], [(primary, northSouth)]];
        }

        private async Task<MoveResult> DispatchCandidateAsync(int number, (int Axis, double Rate)[] moves, long version, CancellationToken preflight, CancellationToken dispatch)
        {
            for (int i = 0; i < moves.Length; i++)
            {
                // A release or stop that arrives between two axes must not start the remaining ones.
                var result = preflight.IsCancellationRequested
                    ? MoveResult.Skipped
                    : await MoveAxisAsync(number, moves[i].Axis, moves[i].Rate, version, dispatch).ConfigureAwait(false);
                if (result == MoveResult.Started) continue;
                if (i == 0) return result;

                // A later axis failed: undo the axes already started so nothing keeps moving on its own.
                bool anyUnknown = false, anyRefused = false;
                for (int j = 0; j < i; j++)
                {
                    var undo = await StopAxisAsync(number, moves[j].Axis, dispatch).ConfigureAwait(false);
                    if (undo.Result == PutResult.Done) continue;
                    if (undo.Result == PutResult.Error) anyRefused = true; else anyUnknown = true;
                }
                if (anyUnknown) { MarkIndeterminate(); return MoveResult.Unknown; }
                return anyRefused ? MoveResult.Refused : result;
            }
            return MoveResult.Started;
        }

        private async Task<MoveResult> MoveAxisAsync(int number, int axis, double rate, long version, CancellationToken dispatch)
        {
            var outcome = await SendAsync(number, "moveaxis", 1 << axis, pulse: false, version, dispatch,
                ("Axis", axis.ToString(CultureInfo.InvariantCulture)), ("Rate", rate.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
            switch (outcome.Result)
            {
                case PutResult.Done:
                    return MoveResult.Started;
                case PutResult.Skipped:
                    return MoveResult.Skipped;
                case PutResult.Unknown:
                    MarkIndeterminate();
                    return MoveResult.Unknown;
            }

            if (outcome.ErrorNumber == NotImplementedError)
            {
                ClearAxis(1 << axis);
                return MoveResult.Unsupported;
            }
            if (outcome.ErrorNumber == TargetInvocationError)
            {
                var stop = await StopAxisAsync(number, axis, dispatch).ConfigureAwait(false);
                switch (stop.Result)
                {
                    case PutResult.Done: return MoveResult.Unsupported;
                    case PutResult.Error: return MoveResult.Refused;
                    default:
                        MarkIndeterminate();
                        return MoveResult.Unknown;
                }
            }
            return MoveResult.Refused;
        }

        private async Task<PutOutcome> StopAxisAsync(int number, int axis, CancellationToken token)
        {
            var outcome = await TryPutAsync(number, "moveaxis", token, ("Axis", axis.ToString(CultureInfo.InvariantCulture)), ("Rate", "0")).ConfigureAwait(false);
            if (outcome.Result == PutResult.Done) ClearAxis(1 << axis);
            return outcome;
        }

        private async Task<double> ClampRateAsync(int number, int axis, double rate, CancellationToken token)
        {
            if (rate == 0d) return 0d;

            List<(double Min, double Max)>? limits;
            lock (rateLimits) rateLimits.TryGetValue(axis, out limits);
            if (limits is null)
            {
                limits = await ReadAxisRateLimitsAsync(number, axis, token).ConfigureAwait(false);
                if (limits is null) return rate;
                lock (rateLimits) rateLimits[axis] = limits;
            }

            double magnitude = Math.Abs(rate);
            double? lower = null;
            double minimum = double.MaxValue;
            foreach (var (min, max) in limits)
            {
                if (magnitude >= min && magnitude <= max) return rate;
                if (max < magnitude && (lower is null || max > lower.Value)) lower = max;
                minimum = Math.Min(minimum, min);
            }

            double clamped = Math.Sign(rate) * (lower ?? minimum);
            logger.Info("MoveAxis rate {0} adjusted to {1} for axis {2} using advertised ranges.", rate, clamped, axis);
            return clamped;
        }

        private async Task<List<(double Min, double Max)>?> ReadAxisRateLimitsAsync(int number, int axis, CancellationToken token)
        {
            try
            {
                var value = await AlpacaDeviceRequests.GetValueAsync(connection, AlpacaMountFeatures.DeviceType, number, "axisrates", token,
                    ("Axis", axis.ToString(CultureInfo.InvariantCulture))).ConfigureAwait(false);
                if (value.ValueKind != JsonValueKind.Array) throw new InvalidDataException("AxisRates must contain an array of ranges.");

                var limits = new List<(double Min, double Max)>();
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !TryGetProperty(item, "Minimum", out var minElement) || !minElement.TryGetDouble(out double min)
                        || !TryGetProperty(item, "Maximum", out var maxElement) || !maxElement.TryGetDouble(out double max)
                        || !double.IsFinite(min) || !double.IsFinite(max) || min < 0 || max <= 0 || min > max)
                        throw new InvalidDataException("AxisRates contains an invalid range.");
                    limits.Add((min, max));
                }

                if (limits.Count == 0)
                {
                    logger.Warn("Axis {0} returned no AxisRates; attempting the requested rate without clamping.", axis);
                    return null;
                }
                return limits;
            }
            catch (Exception ex) when (ex is not DeviceStatusException and not ObjectDisposedException && !(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                logger.Warn(ex, "Could not read AxisRates for axis {0}; attempting the requested rate without clamping.", axis);
                return null;
            }
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
            value = default;
            return false;
        }

        private async Task<DeviceCommandDispatch> StartPulseAsync(int number, MountMotionRequest request, double speed, long version, CancellationToken dispatch)
        {
            var directions = new List<int>(2);
            if (request.NorthSouth == MountNorthSouthDirection.North) directions.Add(0);
            else if (request.NorthSouth == MountNorthSouthDirection.South) directions.Add(1);
            if (request.EastWest == MountEastWestDirection.East) directions.Add(2);
            else if (request.EastWest == MountEastWestDirection.West) directions.Add(3);

            int duration = GetPulseDurationMilliseconds(speed);
            long cycleStart = Stopwatch.GetTimestamp();
            for (int i = 0; i < directions.Count; i++)
            {
                var outcome = await PulseAsync(number, directions[i], duration, version, dispatch).ConfigureAwait(false);
                if (outcome.Result == PutResult.Done) continue;
                if (outcome.Result == PutResult.Unknown) { MarkIndeterminate(); return DeviceCommandDispatch.Indeterminate; }
                if (i == 0) return outcome.Result == PutResult.Skipped ? DeviceCommandDispatch.NotSent : DeviceCommandDispatch.Rejected;
                return DeviceCommandDispatch.Rejected;
            }

            var cancellation = new CancellationTokenSource();
            lock (state.Sync)
            {
                state.PulseCancellation = cancellation;
                state.PulseTask = Task.Run(() => PulseLoopAsync(number, directions, duration, version, cycleStart, cancellation.Token));
            }
            logger.Info($"Using PulseGuide for motion. duration={duration}ms directions={string.Join(',', directions)}");
            return DeviceCommandDispatch.Accepted;
        }

        private async Task PulseLoopAsync(int number, List<int> directions, int duration, long version, long cycleStart, CancellationToken cancel)
        {
            try
            {
                using var link = connection.Link(CancellationToken.None);
                while (true)
                {
                    int remaining = PulseCycleMilliseconds - (int)Stopwatch.GetElapsedTime(cycleStart).TotalMilliseconds;
                    await Task.Delay(Math.Max(20, remaining), cancel).ConfigureAwait(false);
                    cycleStart = Stopwatch.GetTimestamp();
                    foreach (var direction in directions)
                    {
                        if (cancel.IsCancellationRequested) return;
                        var outcome = await PulseAsync(number, direction, duration, version, link.Token).ConfigureAwait(false);
                        if (outcome.Result != PutResult.Done) return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.Error(ex, "PulseGuide motion loop failed.");
            }
        }

        private Task<PutOutcome> PulseAsync(int number, int direction, int duration, long version, CancellationToken token) =>
            SendAsync(number, "pulseguide", 0, pulse: true, version, token,
                ("Direction", direction.ToString(CultureInfo.InvariantCulture)), ("Duration", duration.ToString(CultureInfo.InvariantCulture)));

        public async Task<DeviceCommandDispatch> RequestStopAsync(CancellationToken cancellationToken)
        {
            CancellationTokenSource? startCancellation, pulseCancellation;
            lock (state.Sync)
            {
                state.StopVersion++;
                state.StopAccepted = false;
                startCancellation = state.StartCancellation;
                pulseCancellation = state.PulseCancellation;
            }
            Cancel(startCancellation);
            Cancel(pulseCancellation);

            try
            {
                await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return DeviceCommandDispatch.NotSent;
            }

            bool sent = false;
            try
            {
                using var linked = connection.Link(cancellationToken);
                linked.Token.ThrowIfCancellationRequested();
                int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
                return await StopCoreAsync(number, linked.Token, () => sent = true).ConfigureAwait(false);
            }
            catch (Exception ex) when (!sent && IsRequestFailure(ex))
            {
                return DeviceCommandDispatch.NotSent;
            }
            finally
            {
                state.Gate.Release();
            }
        }

        private async Task<DeviceCommandDispatch> StopCoreAsync(int number, CancellationToken token, Action markSent)
        {
            Task? pulseTask;
            bool needed;
            lock (state.Sync)
            {
                pulseTask = state.PulseTask;
                needed = state.MayHaveMoved || state.Axes != 0 || state.PulseUsed || pulseTask is not null || state.Indeterminate;
                if (!needed)
                {
                    state.StopAccepted = true;
                    state.ObserveRequired = false;
                    return DeviceCommandDispatch.Accepted;
                }
            }

            markSent();
            bool failed = false, onlyErrorResponses = true;
            void Fail(PutOutcome outcome)
            {
                failed = true;
                if (outcome.Result != PutResult.Error) onlyErrorResponses = false;
            }

            // AbortSlew may legitimately fail (for example while parked); the zero-rate stops below are what is verified.
            await TryPutAsync(number, "abortslew", token).ConfigureAwait(false);

            for (int axis = 0; axis < 2; axis++)
            {
                var outcome = await StopAxisAsync(number, axis, token).ConfigureAwait(false);
                if (outcome.Result != PutResult.Done && AxisMayMove(1 << axis)) Fail(outcome);
            }

            bool pulseUsed;
            lock (state.Sync) pulseUsed = state.PulseUsed || pulseTask is not null;
            if (pulseUsed)
            {
                var drain = await DrainPulsesAsync(number, pulseTask, token).ConfigureAwait(false);
                if (drain.Result == PutResult.Done)
                    lock (state.Sync)
                    {
                        state.PulseTask = null;
                        state.PulseCancellation = null;
                        state.PulseUsed = false;
                    }
                else
                    Fail(drain);
            }

            if (failed) return onlyErrorResponses ? DeviceCommandDispatch.Rejected : DeviceCommandDispatch.Indeterminate;
            lock (state.Sync)
            {
                state.StopAccepted = true;
                state.ObserveRequired = true;
            }
            return DeviceCommandDispatch.Accepted;
        }

        private async Task<PutOutcome> DrainPulsesAsync(int number, Task? loop, CancellationToken token)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(pulseDrainTimeout);
                if (loop is not null) await loop.WaitAsync(timeout.Token).ConfigureAwait(false);
                while (await ReadPulseGuidingAsync(number, timeout.Token).ConfigureAwait(false))
                    await Task.Delay(50, timeout.Token).ConfigureAwait(false);
                return new PutOutcome(PutResult.Done);
            }
            catch (AlpacaErrorResponseException ex)
            {
                return new PutOutcome(PutResult.Error, ex.ErrorNumber);
            }
            catch (Exception)
            {
                return new PutOutcome(PutResult.Unknown);
            }
        }

        public async Task<MountManualMotionObservation> ObserveManualMotionAsync(CancellationToken cancellationToken)
        {
            long version;
            lock (state.Sync)
            {
                if (!state.StopAccepted || state.Indeterminate || state.StartCancellation is not null) return MountManualMotionObservation.Unknown;
                if (!state.ObserveRequired) return MountManualMotionObservation.Stopped;
                version = state.StopVersion;
            }

            try
            {
                using var linked = connection.Link(cancellationToken);
                int number = AlpacaMountFeatures.Resolve(connection, identity, revision);
                var started = Stopwatch.GetTimestamp();
                bool moving;
                while (true)
                {
                    moving = await ReadBoolAsync(number, "slewing", linked.Token).ConfigureAwait(false)
                        || await ReadPulseGuidingAsync(number, linked.Token).ConfigureAwait(false);
                    if (!moving || Stopwatch.GetElapsedTime(started) >= settleTimeout) break;
                    await Task.Delay(50, linked.Token).ConfigureAwait(false);
                }

                lock (state.Sync)
                {
                    connection.EnsureCurrent(revision);
                    if (version != state.StopVersion || !state.StopAccepted || state.Indeterminate || state.StartCancellation is not null)
                        return MountManualMotionObservation.Unknown;
                    if (moving) return MountManualMotionObservation.Moving;
                    state.MayHaveMoved = false;
                    state.ObserveRequired = false;
                    return MountManualMotionObservation.Stopped;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRequestFailure(ex))
            {
                return MountManualMotionObservation.Unknown;
            }
        }

        // The PUT is created under the state lock together with the state change, so a stop can never miss a request in flight.
        private async Task<PutOutcome> SendAsync(int number, string endpoint, int axisBit, bool pulse, long version, CancellationToken token, params (string Name, string Value)[] parameters)
        {
            Task put;
            try
            {
                lock (state.Sync)
                {
                    token.ThrowIfCancellationRequested();
                    connection.EnsureCurrent(revision);
                    if (version != state.StopVersion || state.Indeterminate) return new PutOutcome(PutResult.Skipped);
                    state.MayHaveMoved = true;
                    state.StopAccepted = false;
                    state.Axes |= axisBit;
                    if (pulse) state.PulseUsed = true;
                    put = AlpacaDeviceRequests.PutAsync(connection, AlpacaMountFeatures.DeviceType, number, endpoint, token, parameters);
                }
            }
            catch (Exception ex) when (IsRequestFailure(ex))
            {
                return new PutOutcome(PutResult.Skipped);
            }

            try
            {
                await put.ConfigureAwait(false);
                return new PutOutcome(PutResult.Done);
            }
            catch (AlpacaErrorResponseException ex)
            {
                return new PutOutcome(PutResult.Error, ex.ErrorNumber);
            }
            catch (Exception)
            {
                return new PutOutcome(PutResult.Unknown);
            }
        }

        private async Task<PutOutcome> TryPutAsync(int number, string endpoint, CancellationToken token, params (string Name, string Value)[] parameters)
        {
            try
            {
                connection.EnsureCurrent(revision);
                token.ThrowIfCancellationRequested();
                await AlpacaDeviceRequests.PutAsync(connection, AlpacaMountFeatures.DeviceType, number, endpoint, token, parameters).ConfigureAwait(false);
                return new PutOutcome(PutResult.Done);
            }
            catch (AlpacaErrorResponseException ex)
            {
                return new PutOutcome(PutResult.Error, ex.ErrorNumber);
            }
            catch (Exception)
            {
                return new PutOutcome(PutResult.Unknown);
            }
        }

        private Task<bool> ReadBoolAsync(int number, string property, CancellationToken token) =>
            AlpacaDeviceRequests.ReadBoolAsync(connection, AlpacaMountFeatures.DeviceType, number, property, token);

        private void MarkIndeterminate()
        {
            lock (state.Sync) state.Indeterminate = true;
        }

        private void ClearAxis(int bit)
        {
            lock (state.Sync) state.Axes &= ~bit;
        }

        private bool AxisMayMove(int bit)
        {
            lock (state.Sync) return (state.Axes & bit) != 0;
        }

        private static void Cancel(CancellationTokenSource? source)
        {
            try { source?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private static bool IsRequestFailure(Exception ex) =>
            ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException
                or AlpacaErrorResponseException or DeviceStatusException or ObjectDisposedException or ArgumentException;
    }
}
