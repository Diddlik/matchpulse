using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse;

/// <summary>How far a <see cref="WledConnection"/> is with its controller.</summary>
public enum WledConnectionState
{
    /// <summary>The first connection attempt is still running.</summary>
    Connecting,
    /// <summary>The WebSocket <c>/ws</c> is open and reports state changes.</summary>
    ConnectedWebSocket,
    /// <summary>The WebSocket is down but the HTTP API answers; commands go over HTTP.</summary>
    ConnectedHttp,
    /// <summary>The WebSocket was lost; commands still go over HTTP while reconnecting is tried.</summary>
    Reconnecting,
    /// <summary>Neither the WebSocket nor the HTTP API answers; commands fail immediately.</summary>
    Disconnected,
}

/// <summary>A command or a read cannot reach the controller because the connection is
/// <see cref="WledConnectionState.Disconnected"/>, or a newer command overtook it.</summary>
public sealed class WledUnavailableException(string host) : Exception($"WLED {host} is not reachable.")
{
    public string Host { get; } = host;
}

/// <summary>Times and limits of a <see cref="WledConnection"/>; the defaults suit a real controller, tests use short ones.</summary>
public sealed record WledConnectionOptions
{
    /// <summary>Wait before the first reconnect attempt after a connection was lost.</summary>
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The reconnect wait never grows past this.</summary>
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Reconnect waits are varied by up to this fraction in both directions, so several controllers
    /// that went down together do not come back at the same moment.</summary>
    public double BackoffJitter { get; init; } = 0.25;

    /// <summary>A connection must stay up this long before the backoff starts from the beginning again.</summary>
    public TimeSpan StableConnectionTime { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>WebSocket connect, handshake and the first state message may take this long.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>WebSocket keep-alive probes; null leaves the platform default.</summary>
    public TimeSpan? KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a keep-alive probe may take before the socket counts as lost.</summary>
    public TimeSpan? KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>After a command went over the WebSocket, an answer must arrive within this time,
    /// or the socket is aborted and the connection rebuilt.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Each single send attempt (the WebSocket one and the HTTP retry) may take this long.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Commands whose JSON is longer than this many UTF-8 bytes go over HTTP, because the WebSocket
    /// buffer on small controllers is limited.</summary>
    public int MaxWebSocketMessageBytes { get; init; } = 1024;

    /// <summary>A state message only fills the cache when it arrived this long after the last own command,
    /// so the answer to a command that just changed the state cannot be read as the state before it.</summary>
    public TimeSpan CacheLockout { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// A WLED controller kept connected: one background loop holds the WebSocket <c>ws://host/ws</c> open, learns the
/// state from its messages and falls back to the HTTP API (<see cref="WledHttpClient"/>) while the socket is down.
/// Reconnects wait with a capped, jittered backoff that only resets after a stable connection. Commands are
/// serialized: while the WebSocket is up and the command is small, it goes over the socket (as a copy with
/// <c>"v": true</c>, so the controller answers with its state), otherwise over HTTP. After a WebSocket error a
/// command is sent over HTTP once, when the caller has not canceled, no newer command waits and the connection is
/// not disposed. Reads answer from the state last seen over the WebSocket when it is recent enough, otherwise with
/// <c>GET /json/state</c>. While <see cref="WledConnectionState.Disconnected"/> commands fail immediately with
/// <see cref="WledUnavailableException"/>; nothing is ever buffered.
/// The <see cref="HttpClient"/> belongs to the caller and is never disposed; <see cref="DisposeAsync"/> may be
/// called several times, stops the loop, aborts the socket and waits for the loop to end.
/// </summary>
public sealed class WledConnection : IWledTransport, IAsyncDisposable
{
    readonly WledHttpClient _api; // all HTTP calls; the HttpClient itself stays the caller's
    readonly ILogger _log;
    readonly string _host;
    readonly Uri _wsUri;
    readonly WledConnectionOptions _options;
    readonly CancellationTokenSource _stopping = new();
    readonly SemaphoreSlim _sendGate = new(1, 1);
    readonly Random _jitter = new();

    // Everything below is guarded by _gateLock, so sends, the receive loop, the response timer and Dispose
    // cannot swap the socket or the cache under each other.
    readonly object _gateLock = new();
    WledConnectionState _state = WledConnectionState.Connecting;
    ClientWebSocket? _socket;          // the running session's socket; null while no session runs
    CancellationTokenSource? _responseTimer;
    WledState? _cachedState;
    DateTimeOffset _cachedAt;
    DateTimeOffset _lastCommandAt = DateTimeOffset.MinValue;
    int _commandSeq;                   // counts arriving commands, so a send can tell whether it was overtaken
    long _stateVersion;                // counts state messages seen over the WebSocket
    Exception? _lastLoggedError;
    bool _disposed;
    readonly Task _loop; // the one and only background loop; started after every field it touches is assigned

    public WledConnection(HttpClient http, string host, ILogger log, WledConnectionOptions? options = null)
    {
        _api = new WledHttpClient(http, host);
        _log = log;
        _host = host;
        _options = options ?? new();
        _wsUri = new(WebSocketUrl(host));
        _loop = Task.Run(RunAsync);
    }

    /// <summary>"192.168.1.50" becomes "ws://192.168.1.50/ws", the WebSocket address of the HTTP one.</summary>
    internal static string WebSocketUrl(string host)
    {
        var root = WledHttpClient.RootUrl(host);
        if (root.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return "wss://" + root[8..] + "/ws";
        return "ws://" + root[7..] + "/ws";
    }

    public WledConnectionState State
    {
        get { lock (_gateLock) return _state; }
    }

    public async Task SendAsync(JsonObject state, CancellationToken cancellationToken)
    {
        // Disconnected fails before waiting on the gate, so commands do not pile up behind a dead controller.
        if (State == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
        int seq;
        lock (_gateLock) seq = ++_commandSeq;
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            if (State == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
            lock (_gateLock) _lastCommandAt = DateTimeOffset.UtcNow; // from now on the cache counts as stale
            string json = state.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= _options.MaxWebSocketMessageBytes)
            {
                // A copy with "v": true on top, so WLED answers with its state and the cache stays filled.
                var reply = new JsonObject { ["v"] = true };
                foreach (var (key, value) in state) reply[key] = value is null ? null : value.DeepClone();
                if (await SendOverWebSocketAsync(reply.ToJsonString(), seq)) return;
            }
            // No usable WebSocket: once over HTTP, but only while this command is still the newest one.
            cancellationToken.ThrowIfCancellationRequested();
            bool current;
            lock (_gateLock) current = !_disposed && _commandSeq == seq;
            if (!current) throw new WledUnavailableException(_host);
            using var sendDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sendDeadline.CancelAfter(_options.SendTimeout);
            await _api.SendAsync(state, sendDeadline.Token);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    public async Task<WledState?> ReadStateAsync(CancellationToken cancellationToken)
    {
        if (State == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
        int seq;
        long version;
        lock (_gateLock)
        {
            seq = _commandSeq;
            version = _stateVersion;
            // The cache counts only while the WebSocket is up, no command runs and its state message arrived
            // after the lockout that follows the last own command.
            if (State == WledConnectionState.ConnectedWebSocket && _sendGate.CurrentCount == 1
                && _cachedState is not null && _cachedAt - _lastCommandAt >= _options.CacheLockout)
                return _cachedState;
        }
        var state = await _api.ReadStateAsync(cancellationToken);
        lock (_gateLock)
        {
            // Take the read only when nothing happened in between: no command started and no newer state message arrived.
            if (!_disposed && _commandSeq == seq && _stateVersion == version && state is not null)
            {
                _cachedState = state;
                _cachedAt = DateTimeOffset.UtcNow;
            }
        }
        return state;
    }

    /// <summary>Sends one command over the current socket; false when there is none or the send fails.</summary>
    async Task<bool> SendOverWebSocketAsync(string json, int seq)
    {
        ClientWebSocket? socket;
        lock (_gateLock) socket = _state == WledConnectionState.ConnectedWebSocket && !_disposed ? _socket : null;
        if (socket is null) return false;
        try
        {
            ArmResponseTimer(socket);
            // The caller's token must not reach ClientWebSocket.SendAsync: canceling there would destroy the socket.
            using var sendDeadline = new CancellationTokenSource();
            sendDeadline.CancelAfter(_options.SendTimeout);
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, sendDeadline.Token);
            return true;
        }
        catch (Exception e)
        {
            LogFailure(e);
            // A newer command meanwhile overtook this one; its result matters, not this send.
            lock (_gateLock) if (_disposed || _commandSeq != seq) throw new WledUnavailableException(_host);
            return false;
        }
    }

    /// <summary>The receive loop: keeps trying the WebSocket, probes HTTP after each loss and waits with a growing backoff.</summary>
    async Task RunAsync()
    {
        var backoff = _options.InitialBackoff;
        while (!_stopping.IsCancellationRequested)
        {
            DateTimeOffset? connectedAt;
            try
            {
                connectedAt = await RunSessionAsync();
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                LogFailure(e);
                connectedAt = null;
            }
            if (_disposed || _stopping.IsCancellationRequested) break;
            // An established connection that ended counts as lost; the probe below decides between HTTP and disconnected.
            if (connectedAt is not null) SetState(WledConnectionState.Reconnecting);
            // The backoff resets only after the connection stayed up for a stable time.
            if (connectedAt is { } at && DateTimeOffset.UtcNow - at >= _options.StableConnectionTime)
                backoff = _options.InitialBackoff;
            // Probe HTTP before the next attempt: the connection keeps working over HTTP, or counts as disconnected.
            SetState(await ProbeAsync() ? WledConnectionState.ConnectedHttp : WledConnectionState.Disconnected);
            if (_disposed || _stopping.IsCancellationRequested) break;
            var wait = TimeSpan.FromMilliseconds(backoff.TotalMilliseconds * (1 + _options.BackoffJitter * (_jitter.NextDouble() * 2 - 1)));
            try { await Task.Delay(wait, _stopping.Token); }
            catch (OperationCanceledException) { break; }
            backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, _options.MaxBackoff.TotalMilliseconds));
        }
    }

    /// <summary>Holds one WebSocket session until it ends; returns when the first state message arrived.</summary>
    async Task<DateTimeOffset?> RunSessionAsync()
    {
        var socket = new ClientWebSocket();
        if (_options.KeepAliveInterval is { } interval) socket.Options.KeepAliveInterval = interval;
        if (_options.KeepAliveTimeout is { } timeout) socket.Options.KeepAliveTimeout = timeout;
        lock (_gateLock)
        {
            if (_disposed || _stopping.IsCancellationRequested) { socket.Dispose(); throw new OperationCanceledException(_stopping.Token); }
            _socket = socket;
        }
        try
        {
            // Connect and handshake under one limit: the session counts as connected only with a state message.
            DateTimeOffset? connectedAt = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            deadline.CancelAfter(_options.ConnectTimeout);
            await socket.ConnectAsync(_wsUri, deadline.Token);
            await socket.SendAsync(Encoding.UTF8.GetBytes("""{"v":true}"""), WebSocketMessageType.Text, true, deadline.Token);
            while (true)
            {
                if (connectedAt is null) deadline.Token.ThrowIfCancellationRequested(); // no state within the connect limit
                var node = await ReceiveMessageAsync(socket);
                StopResponseTimer(); // any message counts as the answer a command waits for
                if (node is JsonObject { } obj && obj["state"] is JsonObject)
                {
                    CacheState(node);
                    connectedAt ??= DateTimeOffset.UtcNow;
                    SetState(WledConnectionState.ConnectedWebSocket);
                }
            }
        }
        finally
        {
            lock (_gateLock)
            {
                _socket = null;
                StopResponseTimer();
            }
            socket.Dispose();
        }
    }

    /// <summary>Receives one whole text message as JSON; null for binary messages, oversized ones and broken JSON.</summary>
    async Task<JsonNode?> ReceiveMessageAsync(ClientWebSocket socket)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        var oversized = false;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, _stopping.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException($"WLED closed the WebSocket ({socket.CloseStatus}).");
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                while (!result.EndOfMessage) result = await socket.ReceiveAsync(buffer, _stopping.Token);
                continue;
            }
            if (!oversized)
            {
                message.Write(buffer, 0, result.Count);
                // A message beyond the limit is dropped whole, never handed to the parser half-built.
                if (message.Length > _options.MaxWebSocketMessageBytes) { oversized = true; continue; }
            }
            if (!result.EndOfMessage) continue;
            if (oversized) return null;
            try { return JsonNode.Parse(message.ToArray()); }
            catch (JsonException e) { LogFailure(e); return null; }
        }
    }

    void CacheState(JsonNode node)
    {
        var parsed = WledState.Parse(node, DateTimeOffset.UtcNow);
        lock (_gateLock)
        {
            _cachedState = parsed;
            _cachedAt = DateTimeOffset.UtcNow;
            _stateVersion++;
        }
    }

    /// <summary>Starts the answer timer for a command; any received message stops it, expiry aborts the socket.</summary>
    void ArmResponseTimer(ClientWebSocket socket)
    {
        lock (_gateLock)
        {
            _responseTimer?.Cancel();
            var timer = new CancellationTokenSource();
            _responseTimer = timer;
            _ = WaitAndAbortAsync(timer, socket);
        }
    }

    void StopResponseTimer()
    {
        _responseTimer?.Cancel();
        _responseTimer = null;
    }

    async Task WaitAndAbortAsync(CancellationTokenSource timer, ClientWebSocket socket)
    {
        try
        {
            await Task.Delay(_options.ResponseTimeout, timer.Token);
            lock (_gateLock) if (ReferenceEquals(_responseTimer, timer)) socket.Abort(); // no answer came: rebuild the connection
        }
        catch (OperationCanceledException)
        {
            // An answer arrived, a new command started the timer again or the connection ended.
        }
    }

    async Task<bool> ProbeAsync()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            timeout.CancelAfter(_options.ResponseTimeout);
            _ = await _api.ReadInfoAsync(timeout.Token);
            return true;
        }
        catch (Exception) { return false; } // the probe only decides the state; its error is not the connection error
    }

    void SetState(WledConnectionState next)
    {
        lock (_gateLock)
        {
            if (_state == next) return;
            var previous = _state;
            _state = next;
            _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, previous, next);
        }
    }

    /// <summary>Logs a failure; the same error is only reported again after a different one came before.</summary>
    void LogFailure(Exception error)
    {
        lock (_gateLock)
        {
            if (_lastLoggedError?.Message == error.Message) return;
            _lastLoggedError = error;
            _log.LogWarning(error, "WLED {Host}: {Message}", _host, error.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _responseTimer?.Cancel();
            _responseTimer = null;
            _socket?.Abort(); // ends the connect, the handshake send and the receive loop at once
        }
        _stopping.Cancel();
        try { await _loop; }
        catch (Exception) { } // the loop reports its own errors; Dispose never throws
        _sendGate.Dispose();
        _stopping.Dispose();
    }
}