using CollimationCircles.Devices;
using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

// Alpaca implementation of IFocuserMotionCommands. Moves are only dispatched when no earlier move is unresolved.
// An ambiguous move quarantines the focuser (FocuserQuarantine), which survives reconnects of the server
// until an accepted halt and consecutive idle observations re-adopt it.
internal sealed class AlpacaFocuserMotionFeatureAdapter : IDeviceFeatureAdapter<IFocuserMotionCommands>
{
    public string ProviderId => AlpacaDeviceProvider.Id;

    public bool TryCreate(IDeviceProviderConnection connection, DeviceIdentity device, out DeviceFeature<IFocuserMotionCommands>? feature)
    {
        feature = null;
        if (connection is not AlpacaDeviceProvider.ProviderConnection alpaca || connection.Connection != device.Connection) return false;
        if (!alpaca.TryResolve(device, out var kind, out _, out var revision) || kind != DeviceStatusKind.Focuser) return false;
        var state = alpaca.GetDeviceState(device, () => new SafetyState { Indeterminate = FocuserQuarantine.IsQuarantined(device) });
        feature = new DeviceFeature<IFocuserMotionCommands>(device, new FocuserFeature(alpaca, device, revision, state));
        return true;
    }

    private sealed class SafetyState
    {
        public object Sync { get; } = new();
        // A move request is being planned or its PUT is in flight.
        public bool Dispatching { get; set; }
        // A move or halt was sent and the device has not yet been observed idle.
        public bool Unresolved { get; set; }
        // A move may still take effect later; no stop can be confirmed.
        public bool Indeterminate { get; set; }
        // The latest halt was accepted and no move has been dispatched since.
        public bool HaltAccepted { get; set; }
        public long HaltVersion { get; set; }
        public Task? MoveDispatch { get; set; }
    }

    private sealed class FocuserFeature(AlpacaDeviceProvider.ProviderConnection connection, DeviceIdentity identity, long? revision, SafetyState state) : IFocuserMotionCommands
    {
        public DeviceIdentity Identity => identity;

        public async Task<DeviceCommandDispatch> RequestMoveAsync(FocuserMoveRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            long version;
            lock (state.Sync)
            {
                if (state.Dispatching || state.Unresolved || state.Indeterminate) return DeviceCommandDispatch.NotSent;
                state.Dispatching = true;
                version = state.HaltVersion;
            }

            bool dispatched = false;
            try
            {
                using var linked = connection.Link(cancellationToken);
                var token = linked.Token;
                token.ThrowIfCancellationRequested();
                int number = ResolveNumber();
                int? target = await PlanTargetAsync(request, number, token).ConfigureAwait(false);
                if (target is null) return DeviceCommandDispatch.NotSent;

                Task put;
                lock (state.Sync)
                {
                    token.ThrowIfCancellationRequested();
                    connection.EnsureCurrent(revision);
                    if (version != state.HaltVersion || state.Unresolved || state.Indeterminate) return DeviceCommandDispatch.NotSent;
                    dispatched = true;
                    state.Unresolved = true;
                    state.HaltAccepted = false;
                    state.MoveDispatch = put = PutAsync(number, "move", token, ("Position", target.Value.ToString(CultureInfo.InvariantCulture)));
                }

                try
                {
                    await put.ConfigureAwait(false);
                    return DeviceCommandDispatch.Accepted;
                }
                catch (AlpacaErrorResponseException)
                {
                    lock (state.Sync) state.Unresolved = false;
                    return DeviceCommandDispatch.Rejected;
                }
                catch (Exception)
                {
                    lock (state.Sync) state.Indeterminate = true;
                    FocuserQuarantine.Mark(identity);
                    return DeviceCommandDispatch.Indeterminate;
                }
            }
            catch (Exception ex) when (!dispatched && IsRequestFailure(ex))
            {
                return DeviceCommandDispatch.NotSent;
            }
            finally
            {
                lock (state.Sync)
                {
                    state.Dispatching = false;
                    state.MoveDispatch = null;
                }
            }
        }

        public async Task<DeviceCommandDispatch> RequestHaltAsync(CancellationToken cancellationToken)
        {
            Task? pending;
            lock (state.Sync)
            {
                state.HaltVersion++;
                state.HaltAccepted = false;
                pending = state.MoveDispatch;
            }

            bool sent = false;
            try
            {
                using var linked = connection.Link(cancellationToken);
                var token = linked.Token;
                token.ThrowIfCancellationRequested();
                int number = ResolveNumber();
                if (pending is not null)
                {
                    try { await pending.ConfigureAwait(false); }
                    catch (Exception) { /* The move request reports its own outcome. */ }
                }

                Task put;
                lock (state.Sync)
                {
                    token.ThrowIfCancellationRequested();
                    connection.EnsureCurrent(revision);
                    sent = true;
                    state.Unresolved = true;
                    put = PutAsync(number, "halt", token);
                }

                try
                {
                    await put.ConfigureAwait(false);
                }
                catch (AlpacaErrorResponseException)
                {
                    return DeviceCommandDispatch.Rejected;
                }
                catch (Exception)
                {
                    return DeviceCommandDispatch.Indeterminate;
                }

                lock (state.Sync) state.HaltAccepted = true;
                return DeviceCommandDispatch.Accepted;
            }
            catch (Exception ex) when (!sent && IsRequestFailure(ex))
            {
                return DeviceCommandDispatch.NotSent;
            }
        }

        public async Task<FocuserMotionObservation> ObserveMotionAsync(CancellationToken cancellationToken)
        {
            long version;
            lock (state.Sync)
            {
                if (!state.HaltAccepted) return FocuserMotionObservation.Unknown;
                version = state.HaltVersion;
            }

            if (!await TryReadoptAsync(cancellationToken).ConfigureAwait(false)) return FocuserMotionObservation.Unknown;
            return await ObserveAsync(cancellationToken, () => state.HaltAccepted && version == state.HaltVersion).ConfigureAwait(false);
        }

        // Only a quarantined focuser whose halt was accepted can be re-adopted; the state is cleared once it has stayed idle.
        private async Task<bool> TryReadoptAsync(CancellationToken cancellationToken)
        {
            lock (state.Sync)
            {
                if (!state.Indeterminate) return true;
                if (state.Dispatching) return false;
            }

            try
            {
                var released = await FocuserQuarantine.TryReadoptAsync(identity, async token =>
                {
                    using var linked = connection.Link(token);
                    var value = await GetValueAsync(ResolveNumber(), "ismoving", linked.Token).ConfigureAwait(false);
                    return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : (bool?)null;
                }, cancellationToken).ConfigureAwait(false);
                if (!released) return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRequestFailure(ex))
            {
                return false;
            }

            lock (state.Sync)
            {
                if (!state.HaltAccepted) return false;
                state.Indeterminate = false;
                state.Unresolved = false;
            }
            return true;
        }

        public Task<FocuserMotionObservation> ObserveQuiescenceAsync(CancellationToken cancellationToken) =>
            ObserveAsync(cancellationToken, () => true);

        // isFresh runs under the state lock after the read; a false result means a newer request made the read stale.
        private async Task<FocuserMotionObservation> ObserveAsync(CancellationToken cancellationToken, Func<bool> isFresh)
        {
            lock (state.Sync)
            {
                if (state.Dispatching || state.Indeterminate) return FocuserMotionObservation.Unknown;
            }

            try
            {
                using var linked = connection.Link(cancellationToken);
                int number = ResolveNumber();
                var value = await GetValueAsync(number, "ismoving", linked.Token).ConfigureAwait(false);
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return FocuserMotionObservation.Unknown;

                lock (state.Sync)
                {
                    connection.EnsureCurrent(revision);
                    if (!isFresh() || state.Dispatching || state.Indeterminate) return FocuserMotionObservation.Unknown;
                    if (value.GetBoolean()) return FocuserMotionObservation.Moving;
                    state.Unresolved = false;
                    return FocuserMotionObservation.Stopped;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRequestFailure(ex))
            {
                return FocuserMotionObservation.Unknown;
            }
        }

        private int ResolveNumber()
        {
            if (!connection.TryResolve(identity, out var kind, out int number, out var current) || kind != DeviceStatusKind.Focuser || current != revision)
                throw new DeviceStatusException("The focuser is no longer available on this connection.");
            return number;
        }

        // Returns null when the request is unsupported or outside the device limits, so nothing is sent.
        // Inward is the direction of decreasing position; Alpaca does not define a physical direction.
        private async Task<int?> PlanTargetAsync(FocuserMoveRequest request, int number, CancellationToken token)
        {
            bool absolute = await ReadBoolAsync(number, "absolute", token).ConfigureAwait(false);
            int maxStep = await ReadIntAsync(number, "maxstep", token).ConfigureAwait(false);
            int maxIncrement = await ReadIntAsync(number, "maxincrement", token).ConfigureAwait(false);
            var limits = new FocuserMotionLimits(0, maxStep, maxIncrement);

            switch (request)
            {
                case FocuserMoveRequest.Absolute move:
                    return absolute && limits.IsWithinKnownPositionLimits(move.Position) ? (int)move.Position : null;
                case FocuserMoveRequest.Relative move:
                    if (!limits.IsWithinKnownRelativeLimit(move.Steps)) return null;
                    long signed = move.Direction == FocuserDirection.Inward ? -move.Steps : move.Steps;
                    if (!absolute) return (int)signed;
                    int position = await ReadIntAsync(number, "position", token).ConfigureAwait(false);
                    long target = position + signed;
                    return limits.IsWithinKnownPositionLimits(target) ? (int)target : null;
                default:
                    return null;
            }
        }

        private Task<bool> ReadBoolAsync(int number, string property, CancellationToken token) =>
            AlpacaDeviceRequests.ReadBoolAsync(connection, "focuser", number, property, token);

        private Task<int> ReadIntAsync(int number, string property, CancellationToken token) =>
            AlpacaDeviceRequests.ReadIntAsync(connection, "focuser", number, property, token);

        private Task<JsonElement> GetValueAsync(int number, string property, CancellationToken token) =>
            AlpacaDeviceRequests.GetValueAsync(connection, "focuser", number, property, token);

        private Task PutAsync(int number, string endpoint, CancellationToken token, params (string Name, string Value)[] parameters) =>
            AlpacaDeviceRequests.PutAsync(connection, "focuser", number, endpoint, token, parameters);

        private static bool IsRequestFailure(Exception ex) =>
            ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidDataException
                or AlpacaErrorResponseException or DeviceStatusException or ObjectDisposedException or ArgumentException;
    }
}
