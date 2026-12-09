using CollimationCircles.Extensions;
using CollimationCircles.Models;
using CommunityToolkit.Mvvm.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca
{
    internal class AlpacaFocuserClient : IFocuserControlService
    {
        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        private static readonly HttpClient sharedHttpClient = AlpacaHttpClientFactory.Create(TimeSpan.FromSeconds(5), 1);
        private readonly HttpClient httpClient;

        private const int ClientId = 7342;
        private static readonly TimeSpan MovePollInterval = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan MoveTimeout = TimeSpan.FromSeconds(120);

        private int clientTransactionId;
        private string serverAddress = string.Empty;
        private int serverPort;
        private readonly object sync = new();
        private readonly ConditionalWeakTable<Focuser, DiscoveryOrigin> discoveryOrigins = new();
        private long serverRevision;
        private Selection? selectedFocuser;
        private bool moveInProgress;
        private bool moveDispatchCommitted;
        private bool haltInProgress;
        private bool stopUnconfirmed;
        private bool indeterminateMove;
        private long haltVersion;
        private TaskCompletionSource? moveDispatchFinished;

        private sealed record DiscoveryOrigin(long ServerRevision);

        private sealed class Selection(Focuser focuser, string address, int port, long serverRevision, int number, long endpointRevision)
        {
            public Focuser Focuser { get; } = focuser;
            public string Address { get; } = address;
            public int Port { get; } = port;
            public long ServerRevision { get; } = serverRevision;
            public int Number { get; } = number;
            public long EndpointRevision { get; } = endpointRevision;
            public bool Ready { get; set; }
            public bool IsAbsolute { get; set; } = true;
            public int MaxStep { get; set; } = int.MaxValue;
            public int MaxIncrement { get; set; } = int.MaxValue;
        }

        // A failed/ambiguous dispatch cannot be cleared by a halt observation alone: the
        // server might still execute the earlier request after responding to the halt.
        internal bool IsStopUnconfirmed { get { lock (sync) return stopUnconfirmed; } }

        public AlpacaFocuserClient() : this(sharedHttpClient) { }

        internal AlpacaFocuserClient(HttpClient httpClient)
        {
            this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        }

        public async Task<List<Focuser>> DiscoverFocusersAsync(string address, int port)
        {
            long discoveryRevision;
            lock (sync)
            {
                var trimmedAddress = address.Trim();
                if (!string.Equals(serverAddress, trimmedAddress, StringComparison.OrdinalIgnoreCase) || serverPort != port)
                {
                    serverAddress = trimmedAddress;
                    serverPort = port;
                    serverRevision++;
                }
                discoveryRevision = serverRevision;
            }

            var endpoint = new Uri($"http://{NormalizeHost(address)}:{port}/management/v1/configureddevices");
            using var response = await httpClient.GetAsync(endpoint).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            var focusers = new List<Focuser>();

            if (!TryGetDeviceArray(json.RootElement, out var devicesElement))
            {
                EnsureDiscoveryCurrent(discoveryRevision);
                return focusers;
            }

            foreach (var item in devicesElement.EnumerateArray())
            {
                if (!string.Equals(TryReadString(item, "DeviceType"), "Focuser", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryReadInt(item, "DeviceNumber", out var deviceNumber))
                {
                    continue;
                }

                var name = TryReadString(item, "DeviceName");
                focusers.Add(new Focuser
                {
                    DeviceNumber = deviceNumber,
                    Name = string.IsNullOrWhiteSpace(name) ? Ioc.Default.GetRequiredService<IResourceService>().TryGetString("DefaultFocuserName").F(deviceNumber) : name,
                    UniqueId = TryReadString(item, "UniqueID") ?? TryReadString(item, "UniqueId") ?? string.Empty
                });
            }

            var result = focusers.OrderBy(f => f.Name).ToList();
            lock (sync)
            {
                if (serverRevision != discoveryRevision) throw new InvalidOperationException("Focuser discovery endpoint changed.");
                foreach (var device in result) discoveryOrigins.Add(device, new DiscoveryOrigin(discoveryRevision));
            }
            logger.Info($"Discovered {result.Count} focuser(s) at {address}:{port}");
            return result;
        }

        /// <summary>
        /// Selects the focuser, connects it and reads its capabilities. Returns the current position when the focuser reports one.
        /// </summary>
        public async Task<int?> SelectFocuserAsync(Focuser focuser)
        {
            ArgumentNullException.ThrowIfNull(focuser);
            Selection selection;
            lock (sync)
            {
                EnsureSwitchAllowed();
                if (discoveryOrigins.TryGetValue(focuser, out var origin) && origin.ServerRevision != serverRevision)
                    throw new InvalidOperationException("Focuser discovery endpoint changed.");
                var endpoint = focuser.CaptureEndpoint();
                selectedFocuser = selection = new Selection(focuser, serverAddress, serverPort, serverRevision, endpoint.Number, endpoint.Revision);
            }

            await EnsureConnectedAsync(selection).ConfigureAwait(false);
            EnsureCurrent(selection);
            selection.IsAbsolute = await TryGetBoolAsync(selection, "absolute").ConfigureAwait(false) ?? true;
            EnsureCurrent(selection);
            selection.MaxStep = await TryGetIntAsync(selection, "maxstep").ConfigureAwait(false) ?? int.MaxValue;
            EnsureCurrent(selection);
            selection.MaxIncrement = await TryGetIntAsync(selection, "maxincrement").ConfigureAwait(false) ?? int.MaxValue;
            EnsureCurrent(selection);
            var position = selection.IsAbsolute ? await TryGetIntAsync(selection, "position").ConfigureAwait(false) : null;
            lock (sync)
            {
                EnsureCurrentLocked(selection);
                selection.Ready = true;
            }
            logger.Info($"Focuser '{focuser.Name}': absolute={selection.IsAbsolute}, maxStep={selection.MaxStep}, maxIncrement={selection.MaxIncrement}");
            return position;
        }

        public void ClearSelectedFocuser()
        {
            lock (sync)
            {
                EnsureSwitchAllowed();
                selectedFocuser = null;
            }
        }

        public async Task<int?> GetPositionAsync()
        {
            var selection = GetSelection();
            var position = selection.IsAbsolute ? await TryGetIntAsync(selection, "position").ConfigureAwait(false) : null;
            EnsureCurrent(selection);
            return position;
        }

        /// <summary>
        /// Moves the focuser by a number of steps (negative values move towards zero) and waits until the movement finishes.
        /// Returns the resulting position when the focuser reports one.
        /// </summary>
        public async Task<int?> MoveByAsync(int steps)
        {
            Selection selection;
            long version;
            TaskCompletionSource dispatchFinished;
            lock (sync)
            {
                if (moveInProgress || haltInProgress || stopUnconfirmed)
                    throw new FocuserMotionUnconfirmedException("Previous focuser motion has not been confirmed stopped.");
                selection = GetSelectionLocked();
                moveInProgress = true;
                version = haltVersion;
                moveDispatchFinished = dispatchFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            try
            {
                if (steps == 0)
                {
                    var position = selection.IsAbsolute ? await TryGetIntAsync(selection, "position").ConfigureAwait(false) : null;
                    CheckMoveCurrent(selection, version);
                    return position;
                }
                int target;
                if (selection.IsAbsolute)
                {
                    var current = await GetIntAsync(selection, "position").ConfigureAwait(false);
                    CheckMoveCurrent(selection, version);
                    target = (int)Math.Clamp((long)current + steps, 0L, selection.MaxStep);
                    if (target == current) return current;
                }
                else target = Math.Clamp(steps, -selection.MaxIncrement, selection.MaxIncrement);

                Task? moveDispatch = null;
                lock (sync)
                {
                    CheckMoveCurrentLocked(selection, version);
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () =>
                    {
                        moveDispatchCommitted = true;
                        stopUnconfirmed = true;
                        moveDispatch = SendPutAsync(selection, "move", ("Position", target.ToString()));
                    }))
                        throw new InvalidOperationException("Focuser endpoint changed before move.");
                }
                try
                {
                    await moveDispatch!.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lock (sync) indeterminateMove = true;
                    throw new FocuserMotionUnconfirmedException("Focuser move dispatch is unconfirmed.", ex);
                }
                finally { dispatchFinished.TrySetResult(); }

                await WaitForMoveEndAsync(selection, version).ConfigureAwait(false);
                var result = selection.IsAbsolute ? await TryGetIntAsync(selection, "position").ConfigureAwait(false) : null;
                lock (sync)
                {
                    CheckMoveCurrentLocked(selection, version);
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () => stopUnconfirmed = false))
                        throw new InvalidOperationException("Focuser endpoint changed.");
                }
                return result;
            }
            catch (Exception ex) when (ex is not FocuserMotionUnconfirmedException && IsStopUnconfirmed)
            {
                throw new FocuserMotionUnconfirmedException("Focuser motion has not been confirmed stopped.", ex);
            }
            finally
            {
                dispatchFinished.TrySetResult();
                lock (sync) { moveInProgress = false; moveDispatchCommitted = false; moveDispatchFinished = null; }
            }
        }

        public async Task HaltAsync()
        {
            Selection selection;
            Task? dispatch;
            lock (sync)
            {
                selection = selectedFocuser ?? throw new InvalidOperationException("No focuser is selected.");
                if (haltInProgress) throw new FocuserMotionUnconfirmedException("A focuser halt is already in progress.");
                haltInProgress = true;
                haltVersion++;
                stopUnconfirmed = true;
                dispatch = moveDispatchCommitted ? moveDispatchFinished?.Task : null;
            }
            try
            {
                lock (sync) EnsureHaltEndpointCurrentLocked(selection);
                if (dispatch is not null) await dispatch.ConfigureAwait(false);

                Task? halt = null;
                lock (sync)
                {
                    EnsureHaltEndpointCurrentLocked(selection);
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () => halt = SendPutAsync(selection, "halt")))
                        throw new FocuserMotionUnconfirmedException("Focuser endpoint changed before halt.");
                }
                await halt!.ConfigureAwait(false);

                Task<bool>? observation = null;
                lock (sync)
                {
                    EnsureHaltEndpointCurrentLocked(selection);
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () => observation = GetBoolAsync(selection, "ismoving")))
                        throw new FocuserMotionUnconfirmedException("Focuser endpoint changed before halt observation.");
                }
                if (await observation!.ConfigureAwait(false))
                    throw new FocuserMotionUnconfirmedException("Focuser is still moving after halt.");
                lock (sync)
                {
                    EnsureHaltEndpointCurrentLocked(selection);
                    if (indeterminateMove)
                        throw new FocuserMotionUnconfirmedException("An earlier focuser move may still take effect after halt.");
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () => stopUnconfirmed = false))
                        throw new FocuserMotionUnconfirmedException("Focuser endpoint changed while confirming halt.");
                }
            }
            catch (Exception ex) when (ex is not FocuserMotionUnconfirmedException)
            {
                throw new FocuserMotionUnconfirmedException("Focuser halt could not be confirmed.", ex);
            }
            finally { lock (sync) haltInProgress = false; }
        }

        private async Task WaitForMoveEndAsync(Selection selection, long version)
        {
            var started = DateTime.UtcNow;
            while (true)
            {
                CheckMoveCurrent(selection, version);
                var moving = await GetBoolAsync(selection, "ismoving").ConfigureAwait(false);
                CheckMoveCurrent(selection, version);
                if (!moving) return;
                if (DateTime.UtcNow - started > MoveTimeout)
                {
                    throw new TimeoutException("Focuser movement did not finish in time.");
                }

                await Task.Delay(MovePollInterval).ConfigureAwait(false);
            }
        }

        private async Task EnsureConnectedAsync(Selection selection)
        {
            try
            {
                if (await GetBoolAsync(selection, "connected").ConfigureAwait(false))
                {
                    return;
                }

                Task? connect = null;
                lock (sync)
                {
                    EnsureCurrentLocked(selection);
                    if (!selection.Focuser.TryUseEndpoint(selection.EndpointRevision, () => connect = SendPutAsync(selection, "connected", ("Connected", "true"))))
                        throw new InvalidOperationException("Focuser endpoint changed before connection.");
                }
                await connect!.ConfigureAwait(false);
                logger.Info("Focuser device was not connected; connected it.");
            }
            catch (Exception ex)
            {
                logger.Debug(ex, "Could not verify/establish focuser connection.");
            }
        }

        private async Task<JsonDocument> SendGetAsync(Selection selection, string endpoint)
        {
            var uri = BuildFocuserUri(selection, endpoint, NextClientTransactionId());
            using var response = await httpClient.GetAsync(uri).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

            try
            {
                EnsureSuccess(json.RootElement, endpoint);
                return json;
            }
            catch
            {
                json.Dispose();
                throw;
            }
        }

        private async Task<bool> GetBoolAsync(Selection selection, string endpoint)
        {
            using var json = await SendGetAsync(selection, endpoint).ConfigureAwait(false);
            if (TryGetProperty(json.RootElement, "Value", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return value.GetBoolean();
            throw new InvalidOperationException($"Alpaca call '{endpoint}' returned no boolean value.");
        }

        private async Task<int> GetIntAsync(Selection selection, string endpoint)
        {
            using var json = await SendGetAsync(selection, endpoint).ConfigureAwait(false);
            if (TryGetProperty(json.RootElement, "Value", out var value) && value.TryGetInt32(out var result))
            {
                return result;
            }

            throw new InvalidOperationException($"Alpaca call '{endpoint}' returned no integer value.");
        }

        private async Task<bool?> TryGetBoolAsync(Selection selection, string endpoint)
        {
            try
            {
                return await GetBoolAsync(selection, endpoint).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"Could not read focuser property {endpoint}.");
                return null;
            }
        }

        private async Task<int?> TryGetIntAsync(Selection selection, string endpoint)
        {
            try
            {
                return await GetIntAsync(selection, endpoint).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.Debug(ex, $"Could not read focuser property {endpoint}.");
                return null;
            }
        }

        private async Task SendPutAsync(Selection selection, string endpoint, params (string Name, string Value)[] parameters)
        {
            var transactionId = NextClientTransactionId();
            var uri = BuildFocuserUri(selection, endpoint, transactionId, includeQuery: false);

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
            using var response = await httpClient.PutAsync(uri, content).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            EnsureSuccess(json.RootElement, endpoint);
        }

        private static Uri BuildFocuserUri(Selection selection, string endpoint, int transactionId, bool includeQuery = true)
        {
            var baseUri = $"http://{NormalizeHost(selection.Address)}:{selection.Port}/api/v1/focuser/{selection.Number}/{endpoint}";
            return new Uri(includeQuery ? $"{baseUri}?ClientID={ClientId}&ClientTransactionID={transactionId}" : baseUri);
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
                throw new InvalidOperationException($"Alpaca call '{endpoint}' returned no error number.");
            if (errorNumber == 0)
            {
                return;
            }

            var errorMessage = TryReadString(root, "ErrorMessage") ?? "Unknown Alpaca error";
            throw new InvalidOperationException($"Alpaca call '{endpoint}' failed: {errorNumber} {errorMessage}");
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
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private int NextClientTransactionId() => Interlocked.Increment(ref clientTransactionId);

        private void EnsureDiscoveryCurrent(long revision)
        {
            lock (sync)
            {
                if (serverRevision != revision) throw new InvalidOperationException("Focuser discovery endpoint changed.");
            }
        }

        private void EnsureSwitchAllowed()
        {
            if (moveInProgress || haltInProgress || stopUnconfirmed)
                throw new FocuserMotionUnconfirmedException("Focuser motion has not been confirmed stopped.");
        }

        private Selection GetSelection()
        {
            lock (sync) return GetSelectionLocked();
        }

        private Selection GetSelectionLocked()
        {
            var selection = selectedFocuser ?? throw new InvalidOperationException("No focuser is selected.");
            EnsureCurrentLocked(selection);
            if (!selection.Ready) throw new InvalidOperationException("Focuser selection is not complete.");
            return selection;
        }

        private void EnsureCurrent(Selection selection)
        {
            lock (sync) EnsureCurrentLocked(selection);
        }

        private void EnsureCurrentLocked(Selection selection)
        {
            if (!ReferenceEquals(selection, selectedFocuser) || selection.ServerRevision != serverRevision ||
                !selection.Focuser.IsCurrentEndpoint(selection.EndpointRevision))
                throw new InvalidOperationException("Focuser selection or endpoint changed.");
        }

        private void EnsureHaltEndpointCurrentLocked(Selection selection)
        {
            if (!ReferenceEquals(selection, selectedFocuser) || selection.ServerRevision != serverRevision ||
                !selection.Focuser.IsCurrentEndpoint(selection.EndpointRevision))
                throw new FocuserMotionUnconfirmedException("Focuser selection or endpoint changed; halt cannot be confirmed.");
        }

        private void CheckMoveCurrent(Selection selection, long version)
        {
            lock (sync) CheckMoveCurrentLocked(selection, version);
        }

        private void CheckMoveCurrentLocked(Selection selection, long version)
        {
            EnsureCurrentLocked(selection);
            if (version != haltVersion) throw new InvalidOperationException("Focuser move was interrupted by halt.");
        }
    }
}
