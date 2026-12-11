using CollimationCircles.Devices;
using CollimationCircles.Services;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace CollimationCircles.Services.Indi;

internal sealed class IndiConnection : IDeviceProviderConnection
{
    private const string ConnectionProperty = "CONNECTION";
    private const string DriverInfoProperty = "DRIVER_INFO";
    private const string ExposureProperty = "CCD_EXPOSURE";
    private const string ExposureValue = "CCD_EXPOSURE_VALUE";

    private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

    private static readonly HashSet<string> HandledElements = new(StringComparer.Ordinal)
    {
        "defSwitchVector", "setSwitchVector", "defTextVector", "setTextVector",
        "defNumberVector", "setNumberVector", "setBLOBVector", "delProperty", "message"
    };

    private static readonly string[] ActivityProperties =
    [
        "CCD_EXPOSURE", "EQUATORIAL_EOD_COORD", "HORIZONTAL_COORD", "ABS_FOCUS_POSITION",
        "REL_FOCUS_POSITION", "TELESCOPE_MOTION_NS", "TELESCOPE_MOTION_WE"
    ];

    private readonly object sync = new();
    private readonly Dictionary<string, DeviceEntry> devices = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly string host;
    private readonly int port;
    private readonly TimeSpan settleDelay;
    private readonly TimeSpan observationTimeout;
    private TaskCompletionSource changed = NewSignal();
    private long version;
    private long connectionStamp;
    private long propertyStamp;
    private long blobStamp;
    private Task? startTask;
    private Task? readerTask;
    private TcpClient? client;
    private Stream? stream;
    private Exception? failure;
    private bool disposed;

    public IndiConnection(ConnectionIdentity connection, string host, int port, TimeSpan settleDelay, TimeSpan observationTimeout)
    {
        Connection = connection;
        this.host = host;
        this.port = port;
        this.settleDelay = settleDelay;
        this.observationTimeout = observationTimeout;
    }

    public ConnectionIdentity Connection { get; }

    public async IAsyncEnumerable<DeviceChange> ReadChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        var token = linked.Token;
        await EnsureStartedAsync(token).ConfigureAwait(false);
        // INDI answers getProperties with a burst of definitions; wait briefly so the first snapshot is not nearly empty.
        if (settleDelay > TimeSpan.Zero) await Task.Delay(settleDelay, token).ConfigureAwait(false);

        long sequence = 0;
        long seen = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ImmutableArray<DeviceState> states;
            Task wait;
            long current;
            lock (sync)
            {
                ThrowIfFailed();
                current = version;
                states = BuildStates();
                wait = changed.Task;
            }

            if (current != seen)
            {
                seen = current;
                yield return new DeviceChange.Snapshot(++sequence, states);
            }

            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    internal bool TryGetDevice(DeviceIdentity identity)
    {
        if (identity.Connection != Connection) return false;
        lock (sync)
            return devices.TryGetValue(identity.SourceId, out var entry) && entry.Properties.ContainsKey(ConnectionProperty);
    }

    internal async Task SetConnectionAsync(DeviceIdentity identity, bool connected, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: true, out _);
        lock (sync)
        {
            if (devices.TryGetValue(device, out var requested))
            {
                requested.RequestStamp = connectionStamp;
                requested.LastMessage = null;
            }
        }
        var request = new XElement("newSwitchVector",
            new XAttribute("device", device),
            new XAttribute("name", ConnectionProperty),
            new XElement("oneSwitch", new XAttribute("name", "CONNECT"), connected ? "On" : "Off"),
            new XElement("oneSwitch", new XAttribute("name", "DISCONNECT"), connected ? "Off" : "On"));
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    // A driver that fails to connect reports it with an Alert state update (and usually a message), not by staying silent.
    internal bool TryGetConnectionFailure(DeviceIdentity identity, out string? message)
    {
        message = null;
        if (identity.Connection != Connection) return false;
        lock (sync)
        {
            if (!devices.TryGetValue(identity.SourceId, out var entry) || entry.ConnectionAlertStamp <= entry.RequestStamp) return false;
            message = entry.LastMessage;
            return true;
        }
    }

    // The value is read after a fresh getProperties round trip, so it is never a cached pre-request state.
    internal async Task<bool> ReadConnectionAsync(DeviceIdentity identity, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: true, out _);
        long before;
        lock (sync) before = connectionStamp;

        await SendAsync(new XElement("getProperties",
            new XAttribute("version", "1.7"),
            new XAttribute("device", device),
            new XAttribute("name", ConnectionProperty)), cancellationToken).ConfigureAwait(false);

        using var timeout = new CancellationTokenSource(observationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token, timeout.Token);
        try
        {
            while (true)
            {
                Task wait;
                lock (sync)
                {
                    ThrowIfFailed();
                    if (!devices.TryGetValue(device, out var entry) || !entry.Properties.ContainsKey(ConnectionProperty))
                        throw new DeviceStatusException($"INDI device '{device}' is no longer available.");
                    if (entry.ConnectionStamp > before)
                    {
                        return entry.Connection switch
                        {
                            DeviceConnectionState.Connected => true,
                            DeviceConnectionState.Disconnected => false,
                            _ => throw new DeviceStatusException($"INDI device '{device}' reported no usable connection state.")
                        };
                    }
                    wait = changed.Task;
                }
                await wait.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DeviceStatusException($"INDI device '{device}' did not answer the connection query.");
        }
    }

    // Drivers define most properties (tracking, park, coordinates, ...) a moment after CONNECTION reports connected, so features read right after a connect
    // would see them missing. Returns once the device's property set has stayed unchanged for the settle delay, or at the latest after the observation timeout.
    internal async Task WaitForDefinitionsAsync(DeviceIdentity identity, CancellationToken cancellationToken)
    {
        if (settleDelay <= TimeSpan.Zero) return;
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        var total = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        var count = -1;
        while (total.Elapsed < observationTimeout)
        {
            lock (sync)
            {
                ThrowIfFailed();
                var current = devices.TryGetValue(device, out var entry) ? entry.Properties.Count : 0;
                if (current != count)
                {
                    count = current;
                    quiet.Restart();
                }
            }
            if (quiet.Elapsed >= settleDelay) return;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(50, settleDelay.TotalMilliseconds)), cancellationToken).ConfigureAwait(false);
        }
    }

    internal bool TryGetKind(DeviceIdentity identity, out DeviceKind kind)
    {
        kind = DeviceKind.Unknown;
        if (identity.Connection != Connection) return false;
        lock (sync)
        {
            if (!devices.TryGetValue(identity.SourceId, out var entry)) return false;
            kind = entry.Kind;
            return true;
        }
    }

    // The last reported values; null when the device does not have the property.
    internal IndiProperty? TryGetProperty(DeviceIdentity identity, string property)
    {
        if (identity.Connection != Connection) return null;
        lock (sync)
            return devices.TryGetValue(identity.SourceId, out var entry) ? entry.Snapshot(property) : null;
    }

    // Asks the server for the property and waits for the answer, so the values are never a cached pre-request state.
    internal async Task<IndiProperty?> ReadPropertyAsync(DeviceIdentity identity, string property, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        long before;
        lock (sync)
        {
            if (!devices.TryGetValue(device, out var existing) || !existing.Properties.ContainsKey(property)) return null;
            before = propertyStamp;
        }

        await SendAsync(new XElement("getProperties",
            new XAttribute("version", "1.7"),
            new XAttribute("device", device),
            new XAttribute("name", property)), cancellationToken).ConfigureAwait(false);

        using var timeout = new CancellationTokenSource(observationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token, timeout.Token);
        try
        {
            while (true)
            {
                Task wait;
                lock (sync)
                {
                    ThrowIfFailed();
                    if (!devices.TryGetValue(device, out var entry) || !entry.Properties.ContainsKey(property)) return null;
                    if (entry.Stamps.GetValueOrDefault(property) > before) return entry.Snapshot(property);
                    wait = changed.Task;
                }
                await wait.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DeviceStatusException($"INDI device '{device}' did not answer the query for '{property}'.");
        }
    }

    internal Task SendNumbersAsync(DeviceIdentity identity, string property, IReadOnlyDictionary<string, double> values, CancellationToken cancellationToken)
    {
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        var request = new XElement("newNumberVector", new XAttribute("device", device), new XAttribute("name", property));
        foreach (var (name, value) in values)
            request.Add(new XElement("oneNumber", new XAttribute("name", name), value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        return SendAsync(request, cancellationToken);
    }

    // Switch elements not listed are left to the driver (a one-of-many rule turns the others off).
    internal Task SendSwitchesAsync(DeviceIdentity identity, string property, IReadOnlyDictionary<string, bool> values, CancellationToken cancellationToken)
    {
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        var request = new XElement("newSwitchVector", new XAttribute("device", device), new XAttribute("name", property));
        foreach (var (name, on) in values)
            request.Add(new XElement("oneSwitch", new XAttribute("name", name), on ? "On" : "Off"));
        return SendAsync(request, cancellationToken);
    }

    // INDI servers send no images until the client asks for them.
    internal async Task EnableBlobsAsync(DeviceIdentity identity, bool enable, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        await SendAsync(new XElement("enableBLOB", new XAttribute("device", device), enable ? "Also" : "Never"), cancellationToken).ConfigureAwait(false);
    }

    // Starts one exposure and returns the image the driver sends for it. Cancellation, a timeout or a driver alert abort the exposure on the device.
    // progress receives the remaining exposure seconds and whether the exposure itself has finished (the image is then being transferred).
    internal async Task<IndiBlob> ExposeAsync(DeviceIdentity identity, double seconds, TimeSpan transferTimeout, Action<double, bool>? progress, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var device = RequireDevice(identity, requireConnectionProperty: false, out _);
        long blobBefore, requestStamp;
        lock (sync)
        {
            blobBefore = blobStamp;
            requestStamp = propertyStamp;
        }

        await SendNumbersAsync(identity, ExposureProperty, new Dictionary<string, double> { [ExposureValue] = seconds }, cancellationToken).ConfigureAwait(false);
        var timer = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(seconds) + transferTimeout;
        try
        {
            while (true)
            {
                IndiBlob? blob = null;
                string? error = null;
                double remaining = 0;
                var exposed = false;
                Task wait;
                lock (sync)
                {
                    ThrowIfFailed();
                    if (!devices.TryGetValue(device, out var entry))
                        throw new DeviceStatusException($"INDI device '{device}' is no longer available.");
                    if (entry.Blob is { } received && received.Stamp > blobBefore)
                    {
                        blob = received;
                    }
                    else
                    {
                        var state = entry.Properties.GetValueOrDefault(ExposureProperty);
                        var updated = entry.Stamps.GetValueOrDefault(ExposureProperty) > requestStamp;
                        if (updated && state == "Alert") error = string.IsNullOrWhiteSpace(entry.LastMessage) ? "the driver reported an error" : entry.LastMessage;
                        exposed = updated && state != "Busy";
                        if (entry.Values.TryGetValue(ExposureProperty, out var values)) values.Numbers.TryGetValue(ExposureValue, out remaining);
                    }
                    wait = changed.Task;
                }

                if (blob is not null) return blob;
                if (error is not null) throw new DeviceStatusException($"INDI camera '{device}' could not expose: {error}");
                if (timer.Elapsed > limit) throw new DeviceStatusException($"INDI camera '{device}' did not deliver an image in time. Check that the image upload mode sends images to the client.");
                progress?.Invoke(remaining, exposed);

                try { await wait.WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or DeviceStatusException)
        {
            await AbortExposureAsync(identity).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AbortExposureAsync(DeviceIdentity identity)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendSwitchesAsync(identity, "CCD_ABORT_EXPOSURE", new Dictionary<string, bool> { ["ABORT"] = true }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Debug(ex, "Could not abort the INDI exposure of {0}.", identity.SourceId);
        }
    }

    internal async Task<bool> ReadActivityAsync(DeviceIdentity identity, CancellationToken cancellationToken)
    {
        await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        RequireDevice(identity, requireConnectionProperty: false, out var entry);
        lock (sync)
        {
            ThrowIfFailed();
            if (entry.HasError) throw new DeviceStatusException("INDI device reported an alert state.");
            return entry.Activity == DeviceActivityState.Busy;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? reader;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            reader = readerTask;
        }

        lifetime.Cancel();
        stream?.Dispose();
        client?.Dispose();
        if (reader is not null)
        {
            try { await reader.ConfigureAwait(false); }
            catch { }
        }
        lifetime.Dispose();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string RequireDevice(DeviceIdentity identity, bool requireConnectionProperty, out DeviceEntry entry)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.Connection != Connection)
            throw new ArgumentException("Device belongs to a different provider connection.", nameof(identity));
        lock (sync)
        {
            ThrowIfFailed();
            if (!devices.TryGetValue(identity.SourceId, out var found))
                throw new DeviceStatusException($"INDI device '{identity.SourceId}' is not available.");
            if (requireConnectionProperty && !found.Properties.ContainsKey(ConnectionProperty))
                throw new DeviceStatusException($"INDI device '{identity.SourceId}' does not support connection control.");
            entry = found;
            return identity.SourceId;
        }
    }

    private void ThrowIfFailed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(IndiConnection));
        if (failure is not null) throw new IOException("INDI connection was lost.", failure);
    }

    private Task EnsureStartedAsync(CancellationToken cancellationToken)
    {
        Task start;
        lock (sync)
        {
            ThrowIfFailed();
            start = startTask ??= StartAsync();
        }
        return start.WaitAsync(cancellationToken);
    }

    private async Task StartAsync()
    {
        try
        {
            var tcp = new TcpClient { NoDelay = true };
            client = tcp;
            await tcp.ConnectAsync(host, port, lifetime.Token).ConfigureAwait(false);
            stream = tcp.GetStream();
            readerTask = Task.Run(ReadLoopAsync);
            await SendAsync(new XElement("getProperties", new XAttribute("version", "1.7")), lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Fail(ex);
            throw;
        }
    }

    private async Task SendAsync(XElement message, CancellationToken cancellationToken)
    {
        var network = stream ?? throw new IOException("INDI connection is not open.");
        var bytes = Encoding.UTF8.GetBytes(message.ToString(SaveOptions.DisableFormatting));
        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await network.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await network.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Fail(ex);
            throw;
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                Async = true,
                ConformanceLevel = ConformanceLevel.Fragment,
                DtdProcessing = DtdProcessing.Prohibit,
                CloseInput = false
            };
            using var reader = XmlReader.Create(stream!, settings);
            while (!lifetime.IsCancellationRequested)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    if (!await reader.ReadAsync().ConfigureAwait(false)) break;
                    continue;
                }

                if (!HandledElements.Contains(reader.LocalName))
                {
                    await reader.SkipAsync().ConfigureAwait(false);
                    continue;
                }

                XElement element;
                using (var subtree = reader.ReadSubtree())
                    element = await XElement.LoadAsync(subtree, LoadOptions.None, lifetime.Token).ConfigureAwait(false);
                Apply(element);
                if (!await reader.ReadAsync().ConfigureAwait(false)) break;
            }

            if (!lifetime.IsCancellationRequested) Fail(new EndOfStreamException("INDI server closed the connection."));
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            Fail(ex);
        }
        catch (Exception) { }
    }

    private void Fail(Exception exception)
    {
        TaskCompletionSource previous;
        lock (sync)
        {
            if (disposed || failure is not null) return;
            failure = exception;
            previous = changed;
            changed = NewSignal();
        }
        previous.TrySetResult();
    }

    private void Apply(XElement element)
    {
        var device = (string?)element.Attribute("device");
        var name = (string?)element.Attribute("name");
        var state = (string?)element.Attribute("state");
        if (element.Name.LocalName == "message")
        {
            var text = (string?)element.Attribute("message");
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (sync)
            {
                if (device is not null && devices.TryGetValue(device, out var source)) source.LastMessage = text;
            }
            logger.Info("INDI {0}: {1}", device ?? "server", text);
            return;
        }

        if (element.Name.LocalName == "setBLOBVector")
        {
            ApplyBlob(element, device);
            return;
        }

        TaskCompletionSource previous;
        lock (sync)
        {
            if (!ApplyLocked(element, device, name, state)) return;
            version++;
            previous = changed;
            changed = NewSignal();
        }
        previous.TrySetResult();
    }

    // An image is kept only until the next one; it wakes waiters without counting as a device state change.
    private void ApplyBlob(XElement element, string? device)
    {
        var one = element.Elements("oneBLOB").FirstOrDefault();
        if (string.IsNullOrWhiteSpace(device) || one is null) return;

        var format = ((string?)one.Attribute("format") ?? string.Empty).Trim();
        byte[] data;
        try
        {
            data = Convert.FromBase64String(one.Value);
            if (format.EndsWith(".z", StringComparison.OrdinalIgnoreCase))
            {
                using var compressed = new MemoryStream(data);
                using var inflater = new ZLibStream(compressed, CompressionMode.Decompress);
                using var inflated = new MemoryStream();
                inflater.CopyTo(inflated);
                data = inflated.ToArray();
                format = format[..^2];
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            logger.Warn(ex, "Ignored an unreadable INDI image from {0}.", device);
            return;
        }

        TaskCompletionSource previous;
        lock (sync)
        {
            if (!devices.TryGetValue(device, out var entry)) return;
            entry.Blob = new IndiBlob(++blobStamp, format, data);
            previous = changed;
            changed = NewSignal();
        }
        previous.TrySetResult();
    }

    private bool ApplyLocked(XElement element, string? device, string? name, string? state)
    {
        if (element.Name.LocalName == "delProperty")
        {
            if (string.IsNullOrEmpty(device)) { devices.Clear(); return true; }
            if (!devices.TryGetValue(device, out var existing)) return false;
            if (string.IsNullOrEmpty(name)) return devices.Remove(device);
            var removed = existing.Properties.Remove(name);
            existing.Values.Remove(name);
            existing.Stamps.Remove(name);
            if (name == ConnectionProperty) existing.Connection = DeviceConnectionState.Unknown;
            return removed;
        }

        if (string.IsNullOrWhiteSpace(device) || string.IsNullOrWhiteSpace(name)) return false;
        if (!devices.TryGetValue(device, out var entry)) devices[device] = entry = new DeviceEntry();
        entry.Properties[name] = state ?? entry.Properties.GetValueOrDefault(name) ?? "Idle";
        entry.Stamps[name] = ++propertyStamp;
        StoreValues(entry, element, name);

        if (name == ConnectionProperty && element.Name.LocalName.EndsWith("SwitchVector", StringComparison.Ordinal))
        {
            var on = element.Elements()
                .Where(e => string.Equals(e.Value.Trim(), "On", StringComparison.Ordinal))
                .Select(e => (string?)e.Attribute("name"))
                .ToList();
            if (on.Contains("CONNECT")) entry.Connection = DeviceConnectionState.Connected;
            else if (on.Contains("DISCONNECT")) entry.Connection = DeviceConnectionState.Disconnected;
            entry.ConnectionStamp = ++connectionStamp;
            if (state == "Alert" && element.Name.LocalName == "setSwitchVector") entry.ConnectionAlertStamp = connectionStamp;
        }
        else if (name == DriverInfoProperty && element.Name.LocalName.EndsWith("TextVector", StringComparison.Ordinal))
        {
            var text = element.Elements().FirstOrDefault(e => (string?)e.Attribute("name") == "DRIVER_INTERFACE")?.Value.Trim();
            if (int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var mask))
                entry.Kind = KindFromInterface(mask);
        }

        return true;
    }

    private static void StoreValues(DeviceEntry entry, XElement element, string name)
    {
        var vector = element.Name.LocalName;
        var isNumber = vector.EndsWith("NumberVector", StringComparison.Ordinal);
        var isSwitch = vector.EndsWith("SwitchVector", StringComparison.Ordinal);
        if (!isNumber && !isSwitch) return;

        if (!entry.Values.TryGetValue(name, out var data) || vector.StartsWith("def", StringComparison.Ordinal))
            entry.Values[name] = data = new PropertyValues();

        foreach (var child in element.Elements())
        {
            var elementName = (string?)child.Attribute("name");
            if (string.IsNullOrEmpty(elementName)) continue;
            var text = child.Value.Trim();
            if (isSwitch)
            {
                data.Switches[elementName] = string.Equals(text, "On", StringComparison.Ordinal);
                continue;
            }

            if (TryParseNumber(text, out var value)) data.Numbers[elementName] = value;
            if (TryParseNumber((string?)child.Attribute("min"), out var minimum)) data.Minimums[elementName] = minimum;
            if (TryParseNumber((string?)child.Attribute("max"), out var maximum)) data.Maximums[elementName] = maximum;
        }
    }

    // INDI numbers are plain decimals or sexagesimal (for example 12:30:15.5 hours).
    internal static bool TryParseNumber(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (double.TryParse(text, System.Globalization.NumberStyles.Float, culture, out value)) return true;

        var negative = text.StartsWith('-');
        var parts = text.TrimStart('-', '+').Split([':', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3) return false;
        double total = 0, divisor = 1;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, System.Globalization.NumberStyles.Float, culture, out var piece)) return false;
            total += piece / divisor;
            divisor *= 60;
        }
        value = negative ? -total : total;
        return true;
    }

    // INDI driver interface bits: TELESCOPE=1, CCD=2, FOCUSER=8. A mixed device is left Unknown rather than guessed.
    private static DeviceKind KindFromInterface(int mask)
    {
        var kinds = new List<DeviceKind>(3);
        if ((mask & 1) != 0) kinds.Add(DeviceKind.Telescope);
        if ((mask & 2) != 0) kinds.Add(DeviceKind.Camera);
        if ((mask & 8) != 0) kinds.Add(DeviceKind.Focuser);
        return kinds.Count == 1 ? kinds[0] : DeviceKind.Unknown;
    }

    private ImmutableArray<DeviceState> BuildStates() =>
        [.. devices.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => d.Value.ToState(new DeviceIdentity(Connection, d.Key), d.Key))];

    private sealed class PropertyValues
    {
        public Dictionary<string, double> Numbers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, double> Minimums { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, double> Maximums { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, bool> Switches { get; } = new(StringComparer.Ordinal);
    }

    private sealed class DeviceEntry
    {
        public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, PropertyValues> Values { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Stamps { get; } = new(StringComparer.Ordinal);

        public IndiProperty? Snapshot(string property)
        {
            if (!Properties.TryGetValue(property, out var state)) return null;
            Values.TryGetValue(property, out var data);
            return new IndiProperty(state,
                data is null ? new Dictionary<string, double>() : new Dictionary<string, double>(data.Numbers),
                data is null ? new Dictionary<string, double>() : new Dictionary<string, double>(data.Minimums),
                data is null ? new Dictionary<string, double>() : new Dictionary<string, double>(data.Maximums),
                data is null ? new Dictionary<string, bool>() : new Dictionary<string, bool>(data.Switches));
        }

        public DeviceKind Kind { get; set; } = DeviceKind.Unknown;
        public DeviceConnectionState Connection { get; set; } = DeviceConnectionState.Unknown;
        public long ConnectionStamp { get; set; }
        public long ConnectionAlertStamp { get; set; }
        public long RequestStamp { get; set; }
        public string? LastMessage { get; set; }
        public IndiBlob? Blob { get; set; }

        public bool HasError => Properties.GetValueOrDefault(ConnectionProperty) == "Alert";

        public DeviceActivityState Activity
        {
            get
            {
                if (Connection == DeviceConnectionState.Unknown) return DeviceActivityState.Unknown;
                if (Connection == DeviceConnectionState.Disconnected) return DeviceActivityState.Idle;
                var busy = Properties.GetValueOrDefault(ConnectionProperty) == "Busy" ||
                    ActivityProperties.Any(p => Properties.GetValueOrDefault(p) == "Busy");
                return busy ? DeviceActivityState.Busy : DeviceActivityState.Idle;
            }
        }

        public DeviceState ToState(DeviceIdentity identity, string name) =>
            new(identity, name, Kind, Connection, Activity, HasError, Capabilities());

        // Properties can appear after connecting, so a missing property stays Unknown instead of Unsupported.
        private List<KeyValuePair<DeviceCapability, CapabilitySupport>> Capabilities()
        {
            var result = new List<KeyValuePair<DeviceCapability, CapabilitySupport>>();
            void Add(DeviceCapability capability, bool supported)
            {
                if (supported) result.Add(new(capability, CapabilitySupport.Supported));
            }

            switch (Kind)
            {
                case DeviceKind.Camera:
                    Add(DeviceCapability.ImageCapture, Properties.ContainsKey("CCD_EXPOSURE"));
                    break;
                case DeviceKind.Focuser:
                    Add(DeviceCapability.AbsoluteFocusMovement, Properties.ContainsKey("ABS_FOCUS_POSITION"));
                    Add(DeviceCapability.RelativeFocusMovement, Properties.ContainsKey("REL_FOCUS_POSITION"));
                    Add(DeviceCapability.HaltFocusMovement, Properties.ContainsKey("FOCUS_ABORT_MOTION"));
                    break;
                case DeviceKind.Telescope:
                    Add(DeviceCapability.ContinuousMountMotion, Properties.ContainsKey("TELESCOPE_MOTION_NS") && Properties.ContainsKey("TELESCOPE_MOTION_WE"));
                    Add(DeviceCapability.StopMountMotion, Properties.ContainsKey("TELESCOPE_ABORT_MOTION"));
                    Add(DeviceCapability.MountTracking, Properties.ContainsKey("TELESCOPE_TRACK_STATE"));
                    Add(DeviceCapability.MountParking, Properties.ContainsKey("TELESCOPE_PARK"));
                    break;
            }

            return result;
        }
    }
}
