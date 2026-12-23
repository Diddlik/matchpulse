using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>
/// Caches a WLED controller's effects, palettes and presets. Fetches missing parts sequentially
/// (<c>/json/effects</c>, <c>/json/palettes</c>, <c>/presets.json</c>) over <see cref="WledHttpClient"/>
/// once the connection reaches <see cref="WledConnectionState.ConnectedWebSocket"/> or
/// <see cref="WledConnectionState.ConnectedHttp"/>. Failures are isolated per request, never alter the
/// connection state, and only missing parts are retried on the next connect.
/// </summary>
public sealed class WledMetadata : IAsyncDisposable
{
    readonly WledConnection _connection;
    readonly WledHttpClient _api;
    readonly string _host;
    readonly ILogger _log;
    readonly TimeSpan _timeout;
    readonly Lock _lock = new();
    readonly CancellationTokenSource _cts = new();

    IReadOnlyList<string>? _effects;
    IReadOnlyList<string>? _palettes;
    IReadOnlyDictionary<int, string>? _presets;
    Task? _loadTask;
    bool _retryRequested;
    bool _started;
    bool _disposed;

    public WledMetadata(WledConnection connection, HttpClient http, string host, ILogger log, TimeSpan timeout)
    {
        _connection = connection;
        _api = new WledHttpClient(http, host);
        _host = host;
        _log = log;
        _timeout = timeout;
    }

    public IReadOnlyList<string>? Effects
    {
        get { lock (_lock) return _effects; }
    }

    public IReadOnlyList<string>? Palettes
    {
        get { lock (_lock) return _palettes; }
    }

    public IReadOnlyDictionary<int, string>? Presets
    {
        get { lock (_lock) return _presets; }
    }

    /// <summary>Raised outside the lock when one or more metadata parts finished loading.</summary>
    public event Action? Changed;

    /// <summary>Subscribes to state changes and checks the current state immediately.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_started || _disposed) return;
            _started = true;
        }
        _connection.StateChanged += OnStateChanged;
        OnStateChanged(_connection.State);
    }

    void OnStateChanged(WledConnectionState state)
    {
        if (state is not (WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp)) return;
        lock (_lock)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            if (_effects is not null && _palettes is not null && _presets is not null) return;
            if (_loadTask is { IsCompleted: false })
            {
                _retryRequested = true;
                return;
            }
            _retryRequested = false;
            _loadTask = Task.Run(LoadMissingAsync);
        }
    }

    async Task LoadMissingAsync()
    {
        while (true)
        {
            bool needEffects, needPalettes, needPresets;
            lock (_lock)
            {
                if (_disposed || _cts.IsCancellationRequested) return;
                needEffects = _effects is null;
                needPalettes = _palettes is null;
                needPresets = _presets is null;
                if (!needEffects && !needPalettes && !needPresets) return;
            }

            var updated = false;

            if (needEffects && !_cts.IsCancellationRequested)
            {
                var effects = await TryFetchAsync("effects", _api.ReadEffectsAsync, ParseStringList).ConfigureAwait(false);
                if (effects is not null)
                {
                    lock (_lock) if (!_disposed && _effects is null) { _effects = effects; updated = true; }
                }
            }

            if (needPalettes && !_cts.IsCancellationRequested)
            {
                var palettes = await TryFetchAsync("palettes", _api.ReadPalettesAsync, ParseStringList).ConfigureAwait(false);
                if (palettes is not null)
                {
                    lock (_lock) if (!_disposed && _palettes is null) { _palettes = palettes; updated = true; }
                }
            }

            if (needPresets && !_cts.IsCancellationRequested)
            {
                var presets = await TryFetchAsync("presets", _api.ReadPresetsAsync, ParsePresets).ConfigureAwait(false);
                if (presets is not null)
                {
                    lock (_lock) if (!_disposed && _presets is null) { _presets = presets; updated = true; }
                }
            }

            if (updated && !_cts.IsCancellationRequested)
                Changed?.Invoke();

            lock (_lock)
            {
                var missing = _effects is null || _palettes is null || _presets is null;
                var connected = _connection.State is WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp;
                if (_disposed || _cts.IsCancellationRequested || !_retryRequested || !missing || !connected)
                {
                    _retryRequested = false;
                    return;
                }
                _retryRequested = false;
            }
        }
    }

    async Task<T?> TryFetchAsync<T>(string name, Func<CancellationToken, Task<JsonNode?>> fetch, Func<JsonNode?, T?> parse)
        where T : class
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            deadline.CancelAfter(_timeout);
            var node = await fetch(deadline.Token).ConfigureAwait(false);
            if (!_cts.IsCancellationRequested) _connection.RecordContact();
            return parse(node);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            if (!_cts.IsCancellationRequested && WledConnection.IsHttpResponseException(e))
                _connection.RecordContact();
            _log.LogDebug(e, "WLED {Host}: could not load {Part}", _host, name);
            return null;
        }
    }

    internal static IReadOnlyList<string>? ParseStringList(JsonNode? node)
    {
        if (node is not JsonArray arr) return null;
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<string>(out var s) && s is not null)
                list.Add(s);
        }
        return list;
    }

    internal static IReadOnlyDictionary<int, string>? ParsePresets(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        var dict = new Dictionary<int, string>();
        foreach (var (key, value) in obj)
        {
            if (!int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0)
                continue;
            if (value is not JsonObject entry) continue;
            if (entry["n"] is JsonValue nv && nv.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name))
                dict[id] = name.Trim();
        }
        return dict;
    }

    internal void Cancel()
    {
        lock (_lock)
        {
            if (_disposed) return;
        }
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _retryRequested = false;
            pending = _loadTask;
        }
        _connection.StateChanged -= OnStateChanged;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { }
        if (pending is not null)
        {
            try { await pending.ConfigureAwait(false); }
            catch (Exception) { }
        }
        _cts.Dispose();
    }
}
