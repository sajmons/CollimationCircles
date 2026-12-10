using CollimationCircles.Devices;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services.Alpaca;

internal sealed class AlpacaDeviceProvider : IDeviceProvider
{
    public const string Id = "alpaca";
    private readonly AlpacaDeviceStatusService status;
    private readonly HttpClient discoveryClient;
    private readonly TimeSpan pollInterval;

    public AlpacaDeviceProvider(AlpacaDeviceStatusService status)
        : this(status, AlpacaHttpClientFactory.Create(TimeSpan.FromSeconds(5)), TimeSpan.FromSeconds(5)) { }

    internal AlpacaDeviceProvider(AlpacaDeviceStatusService status, HttpClient discoveryClient, TimeSpan pollInterval)
    {
        this.status = status ?? throw new ArgumentNullException(nameof(status));
        this.discoveryClient = discoveryClient ?? throw new ArgumentNullException(nameof(discoveryClient));
        if (pollInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));
        this.pollInterval = pollInterval;
    }

    public string ProviderId => Id;

    public Task<IDeviceProviderConnection> OpenConnectionAsync(ConnectionIdentity connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.ProviderId != Id || !Uri.TryCreate(connection.ConnectionId, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Invalid Alpaca connection identity.", nameof(connection));
        return Task.FromResult<IDeviceProviderConnection>(new ProviderConnection(connection, uri, discoveryClient, status, pollInterval));
    }

    internal static ConnectionIdentity Identity(string address, int port) =>
        new(Id, new UriBuilder(Uri.UriSchemeHttp, address.Trim().Trim('[', ']'), port).Uri.AbsoluteUri);

    internal static DeviceIdentity Identity(ConnectionIdentity connection, DeviceStatusKind kind, int number)
    {
        if (number < 0) throw new ArgumentOutOfRangeException(nameof(number));
        var type = kind switch
        {
            DeviceStatusKind.Camera => "camera",
            DeviceStatusKind.Telescope => "telescope",
            DeviceStatusKind.Focuser => "focuser",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return new DeviceIdentity(connection, $"{type}/{number.ToString(CultureInfo.InvariantCulture)}");
    }

    internal static DeviceIdentity DiscoveredIdentity(ConnectionIdentity connection, DeviceStatusKind kind, int number, string? uniqueId)
    {
        var endpoint = Identity(connection, kind, number);
        if (string.IsNullOrWhiteSpace(uniqueId)) return endpoint;
        int separator = endpoint.SourceId.IndexOf('/');
        return new DeviceIdentity(connection, $"{endpoint.SourceId[..separator]}/uid/{Uri.EscapeDataString(uniqueId)}");
    }

    internal sealed class ProviderConnection : IDeviceProviderConnection
    {
        internal sealed record Endpoint(DeviceStatusKind Kind, int Number, string? UniqueId);
        private sealed record Observation(DeviceIdentity Identity, Endpoint Endpoint, string Name);
        private readonly Uri uri;
        private readonly HttpClient discoveryClient;
        private readonly AlpacaDeviceStatusService status;
        private readonly TimeSpan pollInterval;
        private readonly object sync = new();
        private readonly CancellationTokenSource lifetime = new();
        private bool disposed;
        private int observing;
        private readonly Dictionary<DeviceIdentity, Endpoint> discovered = new();
        private readonly ConcurrentDictionary<(DeviceIdentity, Type), object> deviceState = new();
        private long discoveryRevision;
        private bool hasDiscovered;

        public ProviderConnection(ConnectionIdentity connection, Uri uri, HttpClient discoveryClient, AlpacaDeviceStatusService status, TimeSpan pollInterval)
        {
            Connection = connection;
            this.uri = uri;
            this.discoveryClient = discoveryClient;
            this.status = status;
            this.pollInterval = pollInterval;
        }

        public ConnectionIdentity Connection { get; }

        internal Uri BaseUri => uri;

        internal long DiscoveryRevision { get { lock (sync) return discoveryRevision; } }

        internal HttpClient Http => discoveryClient;

        // Per-device state lives as long as this connection, so safety flags are shared by every feature created for the device.
        internal T GetDeviceState<T>(DeviceIdentity identity, Func<T> create) where T : class
        {
            lock (sync) ObjectDisposedException.ThrowIf(disposed, this);
            return (T)deviceState.GetOrAdd((identity, typeof(T)), _ => create());
        }

        internal CancellationTokenSource Link(CancellationToken token)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            }
        }

        internal bool TryResolve(DeviceIdentity identity, out DeviceStatusKind kind, out int number, out long? revision)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (identity.Connection != Connection) { kind = default; number = default; revision = null; return false; }
                if (discovered.TryGetValue(identity, out var endpoint))
                {
                    kind = endpoint.Kind;
                    number = endpoint.Number;
                    revision = discoveryRevision;
                    return true;
                }
                revision = null;
                if (!hasDiscovered && AlpacaDeviceStatusFeatureAdapter.TryParseEndpoint(identity.SourceId, out kind, out number))
                {
                    revision = discoveryRevision;
                    return true;
                }
                kind = default;
                number = default;
                return false;
            }
        }

        internal bool TryGetEndpoint(DeviceIdentity identity, out Endpoint? endpoint)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return discovered.TryGetValue(identity, out endpoint);
            }
        }

        private (DeviceStatusKind Kind, int Number, long? Revision) Resolve(DeviceIdentity identity)
        {
            if (!TryResolve(identity, out var kind, out var number, out var revision))
                throw new DeviceStatusException("The device is no longer available on this connection.");
            return (kind, number, revision);
        }

        internal void EnsureCurrent(long? revision)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (revision.HasValue && revision.Value != discoveryRevision)
                    throw new DeviceStatusException("Discovery changed during the device request.");
            }
        }

        internal async Task Execute(DeviceIdentity identity, long? expectedRevision, bool connected, CancellationToken token)
        {
            using var linked = Link(token);
            Task request;
            long? revision;
            lock (sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                EnsureCurrent(expectedRevision);
                var (kind, number, currentRevision) = Resolve(identity);
                revision = currentRevision;
                request = status.SetConnectionAsync(uri.Host, uri.Port, kind, number, connected, linked.Token);
            }
            await request.ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            EnsureCurrent(revision);
        }

        internal async Task<bool> Read(DeviceIdentity identity, long? expectedRevision, bool activity, CancellationToken token)
        {
            using var linked = Link(token);
            Task<bool> request;
            long? revision;
            lock (sync)
            {
                linked.Token.ThrowIfCancellationRequested();
                EnsureCurrent(expectedRevision);
                var (kind, number, currentRevision) = Resolve(identity);
                revision = currentRevision;
                request = activity
                    ? status.ReadActivityAsync(uri.Host, uri.Port, kind, number, linked.Token)
                    : status.ReadConnectionAsync(uri.Host, uri.Port, kind, number, linked.Token);
            }
            bool result = await request.ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            EnsureCurrent(revision);
            return result;
        }

        public async IAsyncEnumerable<DeviceChange> ReadChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref observing, 1, 0) != 0)
                throw new InvalidOperationException("Only one discovery reader is allowed per connection.");
            try
            {
                using var linked = Link(cancellationToken);
                long sequence = 0;
                while (true)
                {
                    var current = await DiscoverAsync(linked.Token).ConfigureAwait(false);
                    PrepareDiscovery(current, linked.Token);
                    var states = ImmutableArray.CreateBuilder<DeviceState>(current.Count);
                    foreach (var observation in current)
                    {
                        linked.Token.ThrowIfCancellationRequested();
                        states.Add(await ReadStateAsync(observation, linked.Token).ConfigureAwait(false));
                    }
                    var snapshot = new DeviceChange.Snapshot(checked(++sequence), states.MoveToImmutable());
                    UpdateDiscovered(current, linked.Token);
                    linked.Token.ThrowIfCancellationRequested();
                    yield return snapshot;
                    await Task.Delay(pollInterval, linked.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (sync)
                {
                    hasDiscovered = true;
                    discovered.Clear();
                    discoveryRevision++;
                }
                Interlocked.Exchange(ref observing, 0);
            }
        }

        private void PrepareDiscovery(List<Observation> current, CancellationToken token)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                token.ThrowIfCancellationRequested();
                bool firstDiscovery = !hasDiscovered;
                hasDiscovered = true;
                bool changed = firstDiscovery || current.Count != discovered.Count;
                if (!changed)
                    foreach (var observation in current)
                        if (!discovered.TryGetValue(observation.Identity, out var endpoint) || endpoint != observation.Endpoint) { changed = true; break; }
                if (changed)
                {
                    discovered.Clear();
                    discoveryRevision++;
                }
            }
        }

        private void UpdateDiscovered(List<Observation> current, CancellationToken token)
        {
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                token.ThrowIfCancellationRequested();
                discovered.Clear();
                foreach (var observation in current) discovered.Add(observation.Identity, observation.Endpoint);
            }
        }

        private async Task<DeviceState> ReadStateAsync(Observation observation, CancellationToken token)
        {
            var (identity, endpoint, name) = observation;
            var (kind, number, _) = endpoint;
            var connection = DeviceConnectionState.Unknown;
            var activity = DeviceActivityState.Unknown;
            bool error = false;
            try
            {
                bool connected = await status.ReadConnectionAsync(uri.Host, uri.Port, kind, number, token).ConfigureAwait(false);
                connection = connected ? DeviceConnectionState.Connected : DeviceConnectionState.Disconnected;
                if (connected)
                    activity = await status.ReadActivityAsync(uri.Host, uri.Port, kind, number, token).ConfigureAwait(false)
                        ? DeviceActivityState.Busy : DeviceActivityState.Idle;
            }
            catch (DeviceStatusException)
            {
                token.ThrowIfCancellationRequested();
                error = true;
            }
            var deviceKind = kind switch
            {
                DeviceStatusKind.Camera => DeviceKind.Camera,
                DeviceStatusKind.Telescope => DeviceKind.Telescope,
                DeviceStatusKind.Focuser => DeviceKind.Focuser,
                _ => throw new InvalidOperationException("Invalid device kind.")
            };
            return new DeviceState(identity, name, deviceKind, connection, activity, error, []);
        }

        private async Task<List<Observation>> DiscoverAsync(CancellationToken token)
        {
            using var response = await discoveryClient.GetAsync(new Uri(uri, "management/v1/configureddevices"), token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            var root = json.RootElement;
            JsonElement devices;
            if (root.ValueKind == JsonValueKind.Array) devices = root;
            else if (TryProperty(root, "ErrorNumber", out var error) && error.TryGetInt32(out int errorNumber) && errorNumber == 0 &&
                     TryProperty(root, "Value", out devices) && devices.ValueKind == JsonValueKind.Array) { }
            else throw new InvalidOperationException("Invalid or unsuccessful Alpaca discovery response.");

            var result = new List<Observation>();
            var seen = new HashSet<(DeviceStatusKind, int)>();
            var identities = new HashSet<DeviceIdentity>();
            foreach (var item in devices.EnumerateArray())
            {
                if (!TryProperty(item, "DeviceType", out var type) || type.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("Alpaca discovery returned a device without a type.");
                DeviceStatusKind? kind = type.GetString()?.ToLowerInvariant() switch
                {
                    "camera" => DeviceStatusKind.Camera,
                    "telescope" => DeviceStatusKind.Telescope,
                    "focuser" => DeviceStatusKind.Focuser,
                    _ => null
                };
                if (kind is null) continue;
                if (!TryProperty(item, "DeviceNumber", out var number) || number.ValueKind != JsonValueKind.Number ||
                    !number.TryGetInt32(out int value) || value < 0 || !seen.Add((kind.Value, value)))
                    throw new InvalidOperationException("Alpaca discovery returned an invalid or duplicate device number.");
                string? uniqueId = null;
                if (TryProperty(item, "UniqueID", out var unique))
                {
                    if (unique.ValueKind != JsonValueKind.String && unique.ValueKind != JsonValueKind.Null)
                        throw new InvalidOperationException("Alpaca discovery returned an invalid unique device ID.");
                    if (unique.ValueKind == JsonValueKind.String) uniqueId = unique.GetString();
                }
                var identity = DiscoveredIdentity(Connection, kind.Value, value, uniqueId);
                if (!identities.Add(identity)) throw new InvalidOperationException("Alpaca discovery returned a duplicate unique device ID.");
                string name = string.Empty;
                if (TryProperty(item, "DeviceName", out var deviceName))
                {
                    if (deviceName.ValueKind != JsonValueKind.String && deviceName.ValueKind != JsonValueKind.Null)
                        throw new InvalidOperationException("Alpaca discovery returned an invalid device name.");
                    if (deviceName.ValueKind == JsonValueKind.String) name = deviceName.GetString()!;
                }
                result.Add(new Observation(identity, new Endpoint(kind.Value, value, uniqueId), name));
            }
            return result;
        }

        private static bool TryProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; }
            value = default;
            return false;
        }

        public ValueTask DisposeAsync()
        {
            lock (sync)
            {
                if (disposed) return ValueTask.CompletedTask;
                disposed = true;
            }
            lifetime.Cancel();
            lifetime.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}