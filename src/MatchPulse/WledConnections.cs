using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>
/// Keeps one <see cref="WledConnection"/> per controller address across settings saves and rebuilt Event Sinks:
/// devices that share a normalized address (<see cref="WledHttpClient.BaseUrl"/>, case-insensitive) share the
/// connection, addresses that stay keep their instance, and addresses that are gone or disabled are closed in
/// the background, so a settings save never waits for a connection to wind down. An address that cannot be
/// turned into a connection (an invalid host) is logged once and skipped, so the other devices still connect.
/// The <see cref="HttpClient"/> stays the caller's and is never disposed here.
/// </summary>
public sealed class WledConnections(ILogger log, HttpClient http, WledConnectionOptions? options = null) : IAsyncDisposable
{
    readonly ILogger _log = log;
    readonly HttpClient _http = http;
    readonly WledConnectionOptions _options = options ?? new();
    readonly Lock _lock = new();
    readonly Dictionary<string, WledConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, WledMetadata> _metadata = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _invalidLogged = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, Task> _closing = [];
    int _closeId;
    bool _disposed;

    /// <summary>Raised when a connection changed its state; carries the connection itself.</summary>
    public event Action<WledConnection, WledConnectionState>? StateChanged;

    /// <summary>Raised when a connection received data or an HTTP response from its controller.</summary>
    public event Action<WledConnection, DateTimeOffset>? ContactChanged;

    /// <summary>Raised when cached metadata (effects, palettes or presets) of a connection updated.</summary>
    public event Action<WledConnection, WledMetadata>? MetadataChanged;

    /// <summary>Raised when a connection learned or updated its LED count or segment limit.</summary>
    public event Action<WledConnection>? InfoChanged;

    /// <summary>Raised after <see cref="Configure"/> finished updating the connections, outside the lock.</summary>
    public event Action? Configured;

    /// <summary>Brings the connections in line with the settings. Unchanged addresses keep their instance;
    /// removed or disabled addresses are closed in the background without blocking the caller.</summary>
    public void Configure(WledSettings settings)
    {
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // address -> the device's host
        if (settings.Enabled)
            foreach (var device in settings.Devices)
            {
                var host = device.Host.Trim();
                if (host != "" && TryAddress(host, out var address)) wanted.TryAdd(address, host);
            }
        lock (_lock)
        {
            if (_disposed) return;
            List<WledConnection> removed = [.. _connections.Where(c => !wanted.ContainsKey(c.Key)).Select(c => c.Value)];
            foreach (var connection in removed)
            {
                _connections.Remove(connection.BaseUrl);
                _metadata.Remove(connection.BaseUrl, out var metadata);
                metadata?.Cancel();
                connection.MarkRemovedByConfigure();
                var id = ++_closeId;
                _closing[id] = CloseInBackgroundAsync(connection, metadata, id);
            }
            foreach (var (address, host) in wanted)
            {
                if (_connections.ContainsKey(address)) continue;
                TryConnect(host, address);
            }
        }
        Configured?.Invoke();
    }

    void TryConnect(string host, string address)
    {
        WledConnection connection;
        try { connection = new WledConnection(_http, host, _log, _options); }
        catch (Exception e) when (e is UriFormatException or ArgumentException)
        {
            // An invalid host must not stop the other devices; one warning per address is enough.
            if (_invalidLogged.Add(address))
                _log.LogWarning(e, "WLED host {Host} is not a valid address; the device is skipped", host);
            return;
        }
        _connections[address] = connection;
        var metadata = new WledMetadata(connection, _http, host, _log, _options.MetadataTimeout);
        _metadata[address] = metadata;
        connection.StateChanged += state => StateChanged?.Invoke(connection, state);
        connection.ContactChanged += at => ContactChanged?.Invoke(connection, at);
        connection.InfoChanged += () => InfoChanged?.Invoke(connection);
        metadata.Changed += () => MetadataChanged?.Invoke(connection, metadata);
        metadata.Start();
    }

    /// <summary>The connection of a device address, or null when it has none.</summary>
    public WledConnection? For(string host)
    {
        if (!TryAddress(host, out var address)) return null;
        lock (_lock) return _connections.GetValueOrDefault(address);
    }

    /// <summary>The cached metadata of a device address, or null when it has none.</summary>
    public WledMetadata? MetadataFor(string host)
    {
        if (!TryAddress(host, out var address)) return null;
        lock (_lock) return _metadata.GetValueOrDefault(address);
    }

    /// <summary>The state of a device address, or null when it has no connection.</summary>
    public WledConnectionState? StateOf(string host) => For(host)?.State;

    static bool TryAddress(string host, out string address)
    {
        address = "";
        try { address = WledHttpClient.BaseUrl(host.Trim()); return true; }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return false; }
    }

    async Task CloseInBackgroundAsync(WledConnection connection, WledMetadata? metadata, int id)
    {
        try
        {
            await Task.Run(async () =>
            {
                if (metadata is not null) await DisposeMetadataAsync(metadata).ConfigureAwait(false);
                await DisposeConnectionAsync(connection).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception) { } // a connection reports its own errors; closing one never throws
        finally { lock (_lock) _closing.Remove(id); }
    }

    static async Task DisposeMetadataAsync(WledMetadata metadata)
    {
        try { await metadata.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    static async Task DisposeConnectionAsync(WledConnection connection)
    {
        try { await connection.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { } // a connection reports its own errors; closing one never throws
    }

    /// <summary>Closes every active connection and waits for background closes started by <see cref="Configure"/>;
    /// the HttpClient stays the caller's.</summary>
    public async ValueTask DisposeAsync()
    {
        WledConnection[] all;
        WledMetadata[] allMetadata;
        Task[] closing;
        lock (_lock)
        {
            _disposed = true;
            all = [.. _connections.Values];
            _connections.Clear();
            allMetadata = [.. _metadata.Values];
            _metadata.Clear();
            closing = [.. _closing.Values];
        }
        foreach (var metadata in allMetadata) metadata.Cancel();
        await Task.WhenAll([.. allMetadata.Select(DisposeMetadataAsync), .. all.Select(DisposeConnectionAsync), .. closing]).ConfigureAwait(false);
    }
}
