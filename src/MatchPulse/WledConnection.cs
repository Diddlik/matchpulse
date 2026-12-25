using System.Net.Sockets;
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
/// <see cref="WledConnectionState.Disconnected"/>, the controller did not answer in time or the connection was
/// disposed, or a newer command overtook it.</summary>
public sealed class WledUnavailableException(string host, Exception? inner = null) : Exception($"WLED {host} is not reachable.", inner)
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

    /// <summary>WebSocket connect, handshake and the first state message may take this long, including a blocking
    /// receive; when the limit runs out before a state arrived, the socket is aborted and the attempt counts as failed.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>WebSocket keep-alive probes; null leaves the platform default.</summary>
    public TimeSpan? KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a keep-alive probe may take before the socket counts as lost.</summary>
    public TimeSpan? KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>After a command went over the WebSocket, an answer must arrive within this time,
    /// or the socket is aborted and the connection rebuilt.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Each single send attempt (the WebSocket one and the HTTP retry) and each read of <c>/json/state</c>
    /// may take this long.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Commands whose JSON is longer than this many UTF-8 bytes go over HTTP, because the WebSocket
    /// buffer on small controllers is limited.</summary>
    public int MaxWebSocketMessageBytes { get; init; } = 1024;

    /// <summary>A state message only fills the cache when it arrived this long after the last own command,
    /// so the answer to a command that just changed the state cannot be read as the state before it.</summary>
    public TimeSpan CacheLockout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Each metadata HTTP request (<c>/json/effects</c>, <c>/json/palettes</c>, <c>/presets.json</c>)
    /// may take this long before it counts as failed for this connect.</summary>
    public TimeSpan MetadataTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// A WLED controller kept connected: one background loop holds the WebSocket <c>ws://host/ws</c> open, learns the
/// state from its messages and falls back to the HTTP API (<see cref="WledHttpClient"/>) while the socket is down.
/// Reconnects wait with a capped, jittered backoff that only resets after a stable connection. Commands are
/// serialized: while the WebSocket is up and the command is small, it goes over the socket (as a copy with
/// <c>"v": true</c> forced on top, so the controller answers with its state), otherwise over HTTP; queued commands all run,
/// also over HTTP. After a WebSocket error a command is sent over HTTP once, when the caller has not canceled,
/// no newer command waits and the connection is not disposed. Reads answer from the state last seen over the
/// WebSocket when it is recent enough, otherwise with <c>GET /json/state</c>; an HTTP answer only fills the
/// cache when no command overlapped the read, so a state from before a command never takes its place. While
/// <see cref="WledConnectionState.Disconnected"/> commands fail immediately with
/// <see cref="WledUnavailableException"/>; nothing is ever buffered. An HTTP error without a status code and a
/// timeout while sending or reading count as the controller not being reachable: they throw
/// <see cref="WledUnavailableException"/>, switch the connection straight to
/// <see cref="WledConnectionState.Disconnected"/> (unless the WebSocket is up) and let the loop try again
/// at once instead of waiting out the backoff. Every state change raises <see cref="StateChanged"/> outside the
/// lock. After <see cref="DisposeAsync"/> commands throw <see cref="WledUnavailableException"/> too.
/// The <see cref="HttpClient"/> belongs to the caller and is never disposed; <see cref="DisposeAsync"/> may be
/// called several times, stops the loop, aborts the socket and waits for the loop to end.
/// </summary>
public sealed class WledConnection : IWledTransport, IAsyncDisposable
{
    readonly WledHttpClient _api; // all HTTP calls; the HttpClient itself stays the caller's
    readonly ILogger _log;
    readonly string _host;
    readonly string _baseUrl;
    readonly Uri _wsUri;
    readonly WledConnectionOptions _options;
    readonly CancellationTokenSource _stopping = new();
    readonly SemaphoreSlim _sendGate = new(1, 1); // never disposed: avoids ObjectDisposedException racing with DisposeAsync
    readonly Random _jitter = new();

    // Everything below is guarded by _gateLock, so sends, the receive loop, the response timer and Dispose
    // cannot swap the socket or the cache under each other. State changes are raised outside this lock.
    readonly object _gateLock = new();
    WledConnectionState _state = WledConnectionState.Connecting;
    ClientWebSocket? _socket;          // the running session's socket; null while no session runs
    CancellationTokenSource? _responseTimer;
    readonly List<TaskCompletionSource<bool>> _wsAcks = []; // callers awaiting confirmation of a WebSocket command
    WledState? _cachedState;
    DateTimeOffset _cachedAt;
    DateTimeOffset _lastCommandAt = DateTimeOffset.MinValue;
    int _commandSeq;                   // counts arriving commands, so a send can tell whether it was overtaken
    int _commandDone;                  // counts finished commands; a read caches only when this stood still
    long _stateVersion;                // counts state messages seen over the WebSocket
    DateTimeOffset? _lastContactAt;    // last time any data or HTTP response arrived from the controller
    int? _ledCount;                    // total LED count reported by /json/info or WebSocket "info"
    int? _maxSegments;                 // maximum segments reported by /json/info or WebSocket "info"
    bool _errorLogged;                 // while the controller is not reachable, one warning is enough
    bool _probeTimeoutLogged;          // the same for a timed out HTTP probe, which mostly follows a logged WebSocket failure
    int _connectionLossGeneration;     // incremented each time the state transitions to Disconnected or Reconnecting
    bool _disposed;
    volatile bool _closedByConfigure;
    volatile bool _inBackoff;          // true while the loop waits out a reconnect backoff; tests watch this
    CancellationTokenSource? _earlyRetry; // cuts a running reconnect wait short once (see FromUnreachable)
    readonly Task _loop; // the one and only background loop; started after every field it touches is assigned

    public WledConnection(HttpClient http, string host, ILogger log, WledConnectionOptions? options = null)
    {
        _api = new WledHttpClient(http, host);
        _log = log;
        _host = host;
        _options = options ?? new();
        _wsUri = new(WebSocketUrl(host));
        _baseUrl = WledHttpClient.BaseUrl(host); // the normalized address, like the HTTP transport's slot key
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

    /// <summary>The last time data or an HTTP response was received from the controller, or null before any contact.</summary>
    public DateTimeOffset? LastContactAt
    {
        get { lock (_gateLock) return _lastContactAt; }
    }

    /// <summary>Total LED count reported by the controller, or null before it has been seen.</summary>
    public int? LedCount
    {
        get { lock (_gateLock) return _ledCount; }
    }

    /// <summary>Maximum segment count reported by the controller, or null before it has been seen.</summary>
    public int? MaxSegments
    {
        get { lock (_gateLock) return _maxSegments; }
    }

    /// <summary>Raised outside the lock when <see cref="LedCount"/> or <see cref="MaxSegments"/> changes.</summary>
    public event Action? InfoChanged;

    /// <summary>True while the loop waits out a reconnect backoff; lets tests tell "waiting" from "about to wait".</summary>
    internal bool InBackoff => _inBackoff;

    /// <summary>True when <see cref="WledConnections.Configure"/> closed this connection because the device was removed or disabled.</summary>
    internal bool ClosedByConfigure => _closedByConfigure;

    /// <summary>Incremented every time the connection transitions to <see cref="WledConnectionState.Disconnected"/>
    /// or <see cref="WledConnectionState.Reconnecting"/>.</summary>
    internal int ConnectionLossGeneration
    {
        get { lock (_gateLock) return _connectionLossGeneration; }
    }

    internal void MarkRemovedByConfigure() => _closedByConfigure = true;

    /// <summary>The normalized address of the controller, like the HTTP transport's key (<see cref="WledHttpClient.BaseUrl"/>).</summary>
    internal string BaseUrl => _baseUrl;

    /// <summary>Raised after the state changed, with the new state, outside the lock; raised on whichever thread
    /// changed the state.</summary>
    public event Action<WledConnectionState>? StateChanged;

    /// <summary>Raised after <see cref="LastContactAt"/> updated, outside the lock.</summary>
    public event Action<DateTimeOffset>? ContactChanged;

    /// <summary>Waits until the connection is up again (WebSocket or HTTP) or the token is canceled; throws
    /// <see cref="WledUnavailableException"/> when the connection is disposed.</summary>
    internal async Task WaitUntilUpAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged(WledConnectionState next)
        {
            if (next is WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp)
                tcs.TrySetResult();
        }
        StateChanged += OnStateChanged;
        try
        {
            CancellationToken stopToken;
            lock (_gateLock)
            {
                if (_disposed) throw new WledUnavailableException(_host);
                if (_state is WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp) return;
                stopToken = _stopping.Token;
            }
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken);
                using var registration = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));
                await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new WledUnavailableException(_host);
            }
            catch (ObjectDisposedException)
            {
                throw new WledUnavailableException(_host);
            }
        }
        finally
        {
            StateChanged -= OnStateChanged;
        }
    }

    public async Task SendAsync(JsonObject state, CancellationToken cancellationToken)
    {
        _ = await SendCoreAsync(state, cancellationToken, trackWsDelivery: false).ConfigureAwait(false);
    }

    /// <summary>Sends <paramref name="state"/> and invokes <paramref name="onSucceeded"/> right after a successful
    /// send while the send gate is still held, so a waiting conditional restore sees the updated state.</summary>
    internal async Task SendAsync(JsonObject state, Action? onSucceeded, CancellationToken cancellationToken)
    {
        _ = await SendCoreAsync(state, cancellationToken, trackWsDelivery: false, onSucceeded: onSucceeded).ConfigureAwait(false);
    }

    /// <summary>Sends <paramref name="state"/> only if <paramref name="canSend"/> still returns true both before
    /// and after acquiring the send gate; returns false when skipped without sending.</summary>
    internal async Task<bool> SendIfAsync(JsonObject state, Func<bool> canSend, CancellationToken cancellationToken)
    {
        var (sent, _) = await SendCoreAsync(state, cancellationToken, trackWsDelivery: false, canSend: canSend).ConfigureAwait(false);
        return sent;
    }

    /// <summary>Sends <paramref name="state"/> if <paramref name="canSend"/> still returns true when serialized,
    /// and when it went over the WebSocket, waits until the controller answers (or the socket drops /
    /// <see cref="WledConnectionOptions.ResponseTimeout"/> aborts it). Throws <see cref="WledUnavailableException"/>
    /// if the connection loss generation changed since <paramref name="expectedLossGeneration"/> or if the socket
    /// failed before an answer arrived.</summary>
    internal async Task<bool> SendWithDeliveryCheckAsync(JsonObject state, int expectedLossGeneration, Func<bool> canSend, CancellationToken cancellationToken)
    {
        var (sent, ack) = await SendCoreAsync(state, cancellationToken, trackWsDelivery: true, expectedLossGeneration, canSend: canSend).ConfigureAwait(false);
        if (!sent) return false;
        if (ack is not null && !await ack.Task.ConfigureAwait(false))
            throw new WledUnavailableException(_host);
        return true;
    }

    async Task<(bool Sent, TaskCompletionSource<bool>? Ack)> SendCoreAsync(JsonObject state, CancellationToken cancellationToken, bool trackWsDelivery, int? expectedLossGeneration = null, Func<bool>? canSend = null, Action? onSucceeded = null)
    {
        if (canSend is not null && !canSend()) return (false, null);
        // Disconnected or disposed fails before waiting on the gate, so commands do not pile up behind a dead controller.
        int seq = 0;
        CancellationToken stopToken;
        lock (_gateLock)
        {
            if (_disposed || _state == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
            if (expectedLossGeneration is { } gen && _connectionLossGeneration != gen) throw new WledUnavailableException(_host);
            if (canSend is null) seq = ++_commandSeq;
            stopToken = _stopping.Token;
        }
        try
        {
            using var gateWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopToken);
            await _sendGate.WaitAsync(gateWait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (canSend is not null && !canSend()) return (false, null);
            throw new WledUnavailableException(_host);
        }
        catch (ObjectDisposedException)
        {
            if (canSend is not null && !canSend()) return (false, null);
            throw new WledUnavailableException(_host);
        }
        bool counted = canSend is null;
        try
        {
            // Re-check outside _gateLock while holding _sendGate so a preceding command's onSucceeded has already run.
            if (canSend is not null && !canSend()) return (false, null);
            lock (_gateLock)
            {
                if (_disposed || _state == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
                if (expectedLossGeneration is { } gen && _connectionLossGeneration != gen) throw new WledUnavailableException(_host);
                if (canSend is not null) { seq = ++_commandSeq; counted = true; }
                _lastCommandAt = DateTimeOffset.UtcNow; // from now on the cache counts as stale
            }
            string json = state.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= _options.MaxWebSocketMessageBytes)
            {
                // A copy with "v": true forced on top, so WLED answers with its state and the cache stays filled;
                // the copy loop skips "v", so a command setting "v" itself cannot turn the request off again.
                var reply = new JsonObject();
                foreach (var (key, value) in state) if (key != "v") reply[key] = value is null ? null : value.DeepClone();
                reply["v"] = true;
                var (sent, ack) = await SendOverWebSocketAsync(reply.ToJsonString(), seq, trackWsDelivery, expectedLossGeneration).ConfigureAwait(false);
                if (sent)
                {
                    onSucceeded?.Invoke();
                    return (true, ack);
                }
            }
            if (canSend is not null && !canSend()) return (false, null);
            // A regular HTTP command runs serialized like every other one, also while newer commands wait behind
            // it; only the retry after a failed WebSocket send gives up on an overtaken command (that check sits
            // in SendOverWebSocketAsync, which threw already when a newer command took over).
            cancellationToken.ThrowIfCancellationRequested();
            using var sendDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sendDeadline.CancelAfter(_options.SendTimeout);
            try
            {
                await _api.SendAsync(state, sendDeadline.Token).ConfigureAwait(false);
                RecordContact();
                ClearFailure();
                onSucceeded?.Invoke();
                return (true, null);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                if (e is HttpRequestException { StatusCode: not null }) RecordContact();
                // A send the caller itself canceled is the caller's decision, not a connection failure.
                if (FromUnreachable(e, "Sending the command to") is { } unavailable) throw unavailable;
                LogFailure(e);
                throw;
            }
        }
        finally
        {
            if (counted) lock (_gateLock) _commandDone++; // a read only caches an answer that overlaps no command
            _sendGate.Release();
        }
    }

    public async Task<WledState?> ReadStateAsync(CancellationToken cancellationToken)
    {
        int seq;
        long version;
        int done;
        lock (_gateLock)
        {
            if (_disposed || _state == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
            seq = _commandSeq;
            version = _stateVersion;
            done = _commandDone;
            // The cache counts only while the WebSocket is up, no command runs and its state message arrived
            // after the lockout that follows the last own command.
            if (_state == WledConnectionState.ConnectedWebSocket && _sendGate.CurrentCount == 1
                && _cachedState is not null && _cachedAt - _lastCommandAt >= _options.CacheLockout)
                return _cachedState;
        }
        var state = await ReadOverHttpAsync(_api.ReadStateAsync, "Reading the state from", cancellationToken).ConfigureAwait(false);
        lock (_gateLock)
        {
            // Take the read only when nothing happened in between: no command started, none finished and none
            // still runs (the send gate is free), no newer state message arrived and no command waits for its
            // answer. Otherwise the answer may predate a command the read overlapped — also a long-running HTTP
            // POST — and caching it would keep a state from before that command.
            if (!_disposed && _sendGate.CurrentCount == 1 && _commandSeq == seq && _commandDone == done
                && _stateVersion == version && _responseTimer is null && state is not null)
            {
                _cachedState = state;
                _cachedAt = DateTimeOffset.UtcNow;
            }
        }
        return state;
    }

    /// <summary>The state with every field, always read from the controller: the cache only holds what
    /// <see cref="WledState"/> carries.</summary>
    public Task<JsonNode?> ReadRawStateAsync(CancellationToken cancellationToken) =>
        ReadOverHttpAsync(_api.ReadRawStateAsync, "Reading the state from", cancellationToken);

    public Task<JsonNode?> ReadInfoAsync(CancellationToken cancellationToken) =>
        ReadOverHttpAsync(_api.ReadInfoAsync, "Reading the info from", cancellationToken);

    /// <summary>One read over HTTP, bounded by <see cref="WledConnectionOptions.SendTimeout"/>: a device that does not
    /// answer within it is treated as not reachable, also when the caller waits without a token (a flash reads before
    /// it flashes).</summary>
    async Task<T> ReadOverHttpAsync<T>(Func<CancellationToken, Task<T>> read, string operation, CancellationToken cancellationToken)
    {
        lock (_gateLock)
            if (_disposed || _state == WledConnectionState.Disconnected) throw new WledUnavailableException(_host);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.SendTimeout);
        T answer;
        try
        {
            answer = await read(deadline.Token).ConfigureAwait(false);
            RecordContact();
        }
        catch (Exception e)
        {
            // A cancel of the caller passes on as it is; a timeout or a failed HTTP request without a status code
            // means the controller did not answer.
            if (cancellationToken.IsCancellationRequested) throw;
            if (IsHttpResponseException(e)) RecordContact();
            if (FromUnreachable(e, operation) is { } unavailable) throw unavailable;
            LogFailure(e);
            throw;
        }
        ClearFailure();
        return answer;
    }

    /// <summary>An HTTP failure of a send or a read: an error status of the controller stays as it is (a rule
    /// that failed is not a connection problem); a timeout or an error without a status code means the
    /// controller did not answer at all — it throws <see cref="WledUnavailableException"/> with the cause and
    /// drops the connection straight to <see cref="WledConnectionState.Disconnected"/> when the WebSocket is
    /// not up, shortening a running backoff wait once so the loop retries promptly. Null for anything else.</summary>
    WledUnavailableException? FromUnreachable(Exception e, string operation)
    {
        if (e is HttpRequestException { StatusCode: not null }) return null;
        if (e is not (HttpRequestException or OperationCanceledException or TaskCanceledException or IOException or SocketException or WebSocketException)) return null;
        var cause = e is OperationCanceledException
            ? new TimeoutException($"{operation} WLED {_host} over HTTP timed out after {_options.SendTimeout.TotalMilliseconds:0} ms.", e)
            : e;
        LogFailure(cause);
        bool switched = false;
        CancellationTokenSource? retry = null;
        lock (_gateLock)
        {
            if (!_disposed && _state != WledConnectionState.ConnectedWebSocket)
            {
                if (_state != WledConnectionState.Disconnected)
                {
                    var previous = _state;
                    _state = WledConnectionState.Disconnected;
                    _connectionLossGeneration++;
                    switched = true;
                    _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, previous, WledConnectionState.Disconnected);
                }
                retry = _earlyRetry;
                _earlyRetry = null; // shorten the current backoff wait at most once
            }
        }
        if (switched) StateChanged?.Invoke(WledConnectionState.Disconnected);
        try { retry?.Cancel(); }
        catch (ObjectDisposedException) { }
        return new WledUnavailableException(_host, cause);
    }

    /// <summary>A command or a read went through: the next failure is logged again (after a controller came back,
    /// a new problem must not stay silent behind an old one).</summary>
    void ClearFailure()
    {
        lock (_gateLock) ResetLoggedFailures();
    }

    /// <summary>Must be called under <see cref="_gateLock"/>.</summary>
    void ResetLoggedFailures()
    {
        _errorLogged = false;
        _probeTimeoutLogged = false;
    }

    /// <summary>Sends one command over the current socket; returns (false, null) when there is none or the send fails.</summary>
    async Task<(bool Sent, TaskCompletionSource<bool>? Ack)> SendOverWebSocketAsync(string json, int seq, bool trackWsDelivery, int? expectedLossGeneration = null)
    {
        ClientWebSocket? socket;
        TaskCompletionSource<bool>? ack = null;
        lock (_gateLock)
        {
            if (expectedLossGeneration is { } gen && _connectionLossGeneration != gen) throw new WledUnavailableException(_host);
            if (_state != WledConnectionState.ConnectedWebSocket || _disposed || _socket is null) return (false, null);
            socket = _socket;
            if (trackWsDelivery)
            {
                ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _wsAcks.Add(ack);
            }
            ArmResponseTimer(socket);
        }
        try
        {
            // The caller's token must not reach ClientWebSocket.SendAsync: canceling there would destroy the socket.
            using var sendDeadline = new CancellationTokenSource();
            sendDeadline.CancelAfter(_options.SendTimeout);
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, sendDeadline.Token).ConfigureAwait(false);
            return (true, ack);
        }
        catch (Exception e)
        {
            LogFailure(e);
            if (trackWsDelivery)
            {
                bool reconnecting = false;
                lock (_gateLock)
                {
                    if (ack is not null) _wsAcks.Remove(ack);
                    if (!_disposed && ReferenceEquals(_socket, socket))
                    {
                        try { socket.Abort(); }
                        catch (ObjectDisposedException) { }
                        if (_state == WledConnectionState.ConnectedWebSocket)
                        {
                            _state = WledConnectionState.Reconnecting;
                            _connectionLossGeneration++;
                            reconnecting = true;
                            _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, WledConnectionState.ConnectedWebSocket, WledConnectionState.Reconnecting);
                        }
                    }
                }
                if (reconnecting) StateChanged?.Invoke(WledConnectionState.Reconnecting);
                throw new WledUnavailableException(_host, e);
            }
            // A newer command meanwhile overtook this one; its result matters, not this send.
            lock (_gateLock)
            {
                if (ack is not null) _wsAcks.Remove(ack);
                if (_disposed || _commandSeq != seq) throw new WledUnavailableException(_host, e);
            }
            return (false, null);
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
                connectedAt = await RunSessionAsync().ConfigureAwait(false);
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
            // An established connection that ended counts as lost, also when it was aborted; the probe below
            // decides between HTTP and disconnected.
            if (connectedAt is not null) SetState(WledConnectionState.Reconnecting);
            // The backoff resets only after the connection stayed up for a stable time.
            if (connectedAt is { } at && DateTimeOffset.UtcNow - at >= _options.StableConnectionTime)
                backoff = _options.InitialBackoff;
            // Probe HTTP before the next attempt: the connection keeps working over HTTP, or counts as disconnected.
            var probeOk = await ProbeAsync().ConfigureAwait(false);
            if (_disposed || _stopping.IsCancellationRequested) break;
            var nextState = probeOk ? WledConnectionState.ConnectedHttp : WledConnectionState.Disconnected;
            var wait = ComputeBackoffWait(backoff, _options.BackoffJitter, _jitter.NextDouble(), _options.MaxBackoff);
            var retry = new CancellationTokenSource();
            bool stateChanged = false;
            lock (_gateLock)
            {
                if (_disposed || _stopping.IsCancellationRequested)
                {
                    retry.Dispose();
                    break;
                }
                if (_state != nextState)
                {
                    var previous = _state;
                    _state = nextState;
                    if (nextState == WledConnectionState.Disconnected) _connectionLossGeneration++;
                    if (nextState == WledConnectionState.ConnectedHttp) ResetLoggedFailures();
                    stateChanged = true;
                    _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, previous, nextState);
                }
                _inBackoff = true; // Dispose must be able to end the wait; tests watch for it
                _earlyRetry = retry;
            }
            try
            {
                if (stateChanged) StateChanged?.Invoke(nextState);
                using var waitDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, retry.Token);
                await Task.Delay(wait, waitDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { } // early retry triggered by unreachable HTTP call; keep backoff level
            finally
            {
                lock (_gateLock)
                {
                    _inBackoff = false;
                    if (ReferenceEquals(_earlyRetry, retry)) _earlyRetry = null;
                }
                retry.Dispose();
            }
            backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, _options.MaxBackoff.TotalMilliseconds));
        }
    }

    /// <summary>The wait before the next attempt: the backoff varied by up to the jitter in both directions, but
    /// never past the maximum, so the jitter cannot stretch a wait beyond <see cref="WledConnectionOptions.MaxBackoff"/>.</summary>
    internal static TimeSpan ComputeBackoffWait(TimeSpan backoff, double jitter, double sample, TimeSpan max)
    {
        var wait = TimeSpan.FromMilliseconds(backoff.TotalMilliseconds * (1 + jitter * (sample * 2 - 1)));
        if (wait < TimeSpan.Zero) return TimeSpan.Zero;
        return wait > max ? max : wait;
    }

    /// <summary>Holds one WebSocket session until it ends; returns when the session connected, even if it ended
    /// abruptly, so the loop can tell a lost established session from one that never came up.</summary>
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
        // The session counts as connected only with a state message, and the connect limit runs until that message:
        // connect, handshake and the first, possibly blocking, receive all fall under one deadline.
        DateTimeOffset? connectedAt = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            deadline.CancelAfter(_options.ConnectTimeout);
            // Aborting ends a blocked receive at once; the token alone would not reach a receive in progress.
            using var connectGuard = deadline.Token.Register(() => socket.Abort());
            await socket.ConnectAsync(_wsUri, deadline.Token).ConfigureAwait(false);
            await socket.SendAsync(Encoding.UTF8.GetBytes("""{"v":true}"""), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
            while (true)
            {
                if (connectedAt is null) deadline.Token.ThrowIfCancellationRequested(); // no state within the connect limit
                var node = await ReceiveMessageAsync(socket).ConfigureAwait(false);
                RecordContact();
                lock (_gateLock)
                {
                    StopResponseTimer(); // any message counts as the answer a command waits for
                    CompleteWsAcks(true);
                }
                if (node is JsonObject msgObj && msgObj["info"] is JsonObject infoObj)
                    RecordInfo(infoObj);
                if (IsStateMessage(node))
                {
                    CacheState(node);
                    connectedAt ??= DateTimeOffset.UtcNow;
                    connectGuard.Dispose(); // from now on the session stays open; only Dispose ends it
                    SetState(WledConnectionState.ConnectedWebSocket);
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            throw; // Dispose ends the whole loop, not just this session
        }
        catch (Exception e)
        {
            LogFailure(e); // the session ended abnormally, but its time stays counted for the backoff reset
        }
        finally
        {
            bool reconnecting = false;
            lock (_gateLock)
            {
                _socket = null;
                StopResponseTimer();
                // Transition out of ConnectedWebSocket BEFORE releasing waiters so they never observe a stale state.
                if (connectedAt is not null && !_disposed && !_stopping.IsCancellationRequested && _state == WledConnectionState.ConnectedWebSocket)
                {
                    _state = WledConnectionState.Reconnecting;
                    _connectionLossGeneration++;
                    reconnecting = true;
                    _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, WledConnectionState.ConnectedWebSocket, WledConnectionState.Reconnecting);
                }
                CompleteWsAcks(false);
            }
            if (reconnecting) StateChanged?.Invoke(WledConnectionState.Reconnecting);
            socket.Dispose();
        }
        return connectedAt;
    }

    static bool IsStateMessage([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] JsonNode? node) =>
        node is JsonObject obj && obj["state"] is JsonObject;

    /// <summary>Opens a short-lived WebSocket to <paramref name="host"/>, sends <c>{"v":true}</c> and returns true
    /// only if a valid WLED state message arrives before <paramref name="timeout"/> elapses.</summary>
    internal static async Task<bool> ProbeWebSocketAsync(string host, TimeSpan timeout, Action? onMessage = null)
    {
        Uri uri;
        try { uri = new Uri(WebSocketUrl(host)); }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return false; }

        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(timeout);
        using var abortGuard = deadline.Token.Register(() => { try { socket.Abort(); } catch (ObjectDisposedException) { } });
        try
        {
            await socket.ConnectAsync(uri, deadline.Token).ConfigureAwait(false);
            await socket.SendAsync(Encoding.UTF8.GetBytes("""{"v":true}"""), WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var node = await ReceiveMessageAsync(socket, deadline.Token, onBinary: onMessage).ConfigureAwait(false);
                onMessage?.Invoke();
                if (IsStateMessage(node))
                {
                    abortGuard.Dispose();
                    try
                    {
                        using var closeTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception) { }
                    return true;
                }
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Receives one whole text message as JSON; null for binary messages and broken JSON. State messages of
    /// any size are accepted; only the outgoing limit applies to commands.</summary>
    Task<JsonNode?> ReceiveMessageAsync(ClientWebSocket socket) =>
        ReceiveMessageAsync(socket, _stopping.Token, RecordContact, LogFailure);

    static async Task<JsonNode?> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken, Action? onBinary = null, Action<JsonException>? onJsonError = null)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException($"WLED closed the WebSocket ({socket.CloseStatus}).");
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                // A binary message is dropped whole, at its own fragment boundary, never parsed half-built.
                while (!result.EndOfMessage) result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                onBinary?.Invoke();
                continue;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            try { return JsonNode.Parse(message.ToArray()); }
            catch (JsonException e) { onJsonError?.Invoke(e); return null; }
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

    /// <summary>Starts the answer timer for a command; any received message stops it, expiry aborts the socket.
    /// Must be called under <see cref="_gateLock"/>.</summary>
    void ArmResponseTimer(ClientWebSocket socket)
    {
        // The deadline of the oldest pending command stands: further commands must not push it back, or a
        // stream of commands to a silent controller would keep a dead socket alive forever.
        if (_responseTimer is not null) return;
        var timer = new CancellationTokenSource();
        _responseTimer = timer;
        _ = WaitAndAbortAsync(timer, socket);
    }

    /// <summary>Must be called under <see cref="_gateLock"/>.</summary>
    void StopResponseTimer()
    {
        _responseTimer?.Cancel();
        _responseTimer = null;
    }

    /// <summary>Must be called under <see cref="_gateLock"/>.</summary>
    void CompleteWsAcks(bool delivered)
    {
        foreach (var ack in _wsAcks) ack.TrySetResult(delivered);
        _wsAcks.Clear();
    }

    async Task WaitAndAbortAsync(CancellationTokenSource timer, ClientWebSocket socket)
    {
        try
        {
            await Task.Delay(_options.ResponseTimeout, timer.Token).ConfigureAwait(false);
            lock (_gateLock) if (ReferenceEquals(_responseTimer, timer)) socket.Abort(); // no answer came: rebuild the connection
        }
        catch (OperationCanceledException)
        {
            // An answer arrived, a new command started the timer again or the connection ended.
        }
    }

    /// <summary>Asks <c>GET /json/info</c> whether the HTTP API answers, for at most
    /// <see cref="WledConnectionOptions.ResponseTimeout"/>. A timeout is logged once per outage; other errors only
    /// decide the state, because the WebSocket failure before the probe already reported the connection error.</summary>
    async Task<bool> ProbeAsync()
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            timeout.CancelAfter(_options.ResponseTimeout);
            var info = await _api.ReadInfoAsync(timeout.Token).ConfigureAwait(false);
            RecordInfo(info);
            RecordContact();
            return true;
        }
        catch (OperationCanceledException e) when (!_stopping.IsCancellationRequested)
        {
            LogProbeTimeout(e);
            return false;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Logs a timed out HTTP probe once per outage. It has its own flag, because the WebSocket failure
    /// before the probe has mostly set <see cref="_errorLogged"/> already.</summary>
    void LogProbeTimeout(OperationCanceledException error)
    {
        var timeout = new TimeoutException($"Probing WLED {_host} over HTTP (GET /json/info) timed out after {_options.ResponseTimeout.TotalMilliseconds:0} ms.", error);
        lock (_gateLock)
        {
            if (_disposed || _probeTimeoutLogged) return;
            _probeTimeoutLogged = true;
            _log.LogWarning(timeout, "WLED {Host}: {Message}", _host, timeout.Message);
        }
    }

    /// <summary>True when an exception came from an actual HTTP response sent by the controller (error status,
    /// malformed JSON, or unsupported content type), as opposed to a timeout or connection failure.</summary>
    internal static bool IsHttpResponseException(Exception e) =>
        e is HttpRequestException { StatusCode: not null } or JsonException or NotSupportedException;

    internal void RecordInfo(JsonNode? info)
    {
        if (info?["leds"] is not JsonObject leds) return;
        int? count = leds["count"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c > 0 ? c : null;
        int? maxSeg = leds["maxseg"] is JsonValue mv && mv.TryGetValue<int>(out var m) && m > 0 ? m : null;
        var changed = false;
        lock (_gateLock)
        {
            if (count is not null && count != _ledCount) { _ledCount = count; changed = true; }
            if (maxSeg is not null && maxSeg != _maxSegments) { _maxSegments = maxSeg; changed = true; }
        }
        if (changed) InfoChanged?.Invoke();
    }

    internal void RecordContact()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gateLock)
        {
            if (_disposed || _closedByConfigure) return;
            if (_lastContactAt is { } prev && now < prev) now = prev;
            _lastContactAt = now;
        }
        ContactChanged?.Invoke(now);
    }

    void SetState(WledConnectionState next)
    {
        bool changed;
        lock (_gateLock)
        {
            if (_disposed || _state == next) return;
            var previous = _state;
            _state = next;
            if (next is WledConnectionState.Disconnected or WledConnectionState.Reconnecting) _connectionLossGeneration++;
            if (next is WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp)
                ResetLoggedFailures();
            changed = true;
            _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, previous, next);
        }
        // Outside the lock: a listener may take its own lock (the UI hub does) and must not block the connection.
        if (changed) StateChanged?.Invoke(next);
    }

    /// <summary>Logs a failure; while the controller is not reachable one warning is enough, whatever text the
    /// failures carry (they alternate between timeouts and socket errors). Only a timed out HTTP probe adds one warning of its own
    /// (<see cref="LogProbeTimeout"/>). After a connection comes back or a
    /// command or read succeeds (<see cref="ClearFailure"/>) the next failure is logged again.</summary>
    void LogFailure(Exception error)
    {
        lock (_gateLock)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            _log.LogWarning(error, "WLED {Host}: {Message}", _host, error.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gateLock)
        {
            if (_disposed) return;
            _disposed = true;
            StopResponseTimer();
            _socket?.Abort(); // ends the connect, the handshake send and the receive loop at once
            CompleteWsAcks(false);
        }
        _stopping.Cancel();
        try { await _loop.ConfigureAwait(false); }
        catch (Exception) { } // the loop reports its own errors; Dispose never throws
        _stopping.Dispose();
    }
}
