using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    readonly HashSet<string> _invalidLogged = [];

    /// <summary>Raised when a connection changed its state; carries the connection itself.</summary>
    public event Action<WledConnection, WledConnectionState>? StateChanged;

    /// <summary>Brings the connections in line with the settings and returns the connection for a device's
    /// address (null when the plugin is off, the device has no address or its host is invalid).</summary>
    public WledConnection? Configure(WledSettings settings)
    {
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // address -> the device's host
        if (settings.Enabled)
            foreach (var device in settings.Devices)
                if (device.Host.Trim() != "" && TryAddress(device.Host, out var address)) wanted[address] = device.Host;
        WledConnection? found = null;
        List<WledConnection> removed = [];
        lock (_lock)
        {
            removed = [.. _connections.Where(c => !wanted.ContainsKey(c.Key)).Select(c => c.Value)];
            foreach (var connection in removed) _connections.Remove(connection.BaseUrl);
            foreach (var (address, host) in wanted)
            {
                if (_connections.TryGetValue(address, out var existing)) found ??= existing;
                else if (TryConnect(host, address, out var connection)) found ??= connection;
            }
        }
        // Closing in the background: the caller does not wait for a connection to stop.
        foreach (var connection in removed) _ = DisposeAsync(connection);
        return found;
    }

    bool TryConnect(string host, string address, out WledConnection? connection)
    {
        connection = null;
        try { _connections[address] = connection = new WledConnection(_http, host, _log, _options); }
        catch (Exception e) when (e is UriFormatException or ArgumentException)
        {
            // An invalid host must not stop the other devices; one warning per address is enough.
            if (_invalidLogged.Add(address.ToLowerInvariant()))
                _log.LogWarning(e, "WLED host {Host} is not a valid address; the device is skipped", host);
            return false;
        }
        var own = connection;
        own.StateChanged += state => StateChanged?.Invoke(own, state);
        return true;
    }

    /// <summary>The connection of a device address, or null when it has none.</summary>
    public WledConnection? For(string host)
    {
        if (!TryAddress(host, out var address)) return null;
        lock (_lock) return _connections.GetValueOrDefault(address);
    }

    /// <summary>The state of a device address, or null when it has no connection.</summary>
    public WledConnectionState? StateOf(string host) => For(host)?.State;

    static string Address(string host) => WledHttpClient.BaseUrl(host.Trim());

    static bool TryAddress(string host, out string address)
    {
        address = "";
        try { address = Address(host); return true; }
        catch (Exception e) when (e is UriFormatException or ArgumentException) { return false; }
    }

    static async Task DisposeAsync(WledConnection connection)
    {
        try { await connection.DisposeAsync(); }
        catch (Exception) { } // a connection reports its own errors; closing one never throws
    }

    /// <summary>Closes every connection, waiting for all of them; the HttpClient stays the caller's.</summary>
    public async ValueTask DisposeAsync()
    {
        WledConnection[] all;
        lock (_lock) { all = [.. _connections.Values]; _connections.Clear(); }
        await Task.WhenAll([.. all.Select(DisposeAsync)]);
    }
}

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

    /// <summary>Each single send attempt (the WebSocket one and the HTTP retry) may take this long.</summary>
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Commands whose JSON is longer than this many UTF-8 bytes go over HTTP, because the WebSocket
    /// buffer on small controllers is limited.</summary>
    public int MaxWebSocketMessageBytes { get; init; } = 1024;

    /// <summary>A state message only fills the cache when it arrived this long after the last own command,
    /// so the answer to a command that just changed the state cannot be read as the state before it.</summary>
    public TimeSpan CacheLockout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>A read of <c>/json/state</c> may take this long; a device that does not answer within it is
    /// treated as not reachable (the read throws <see cref="WledUnavailableException"/>).</summary>
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(3);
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
    SemaphoreSlim? _sendGate = new(1, 1);
    readonly Random _jitter = new();

    // Everything below is guarded by _gateLock, so sends, the receive loop, the response timer and Dispose
    // cannot swap the socket or the cache under each other. State changes are raised outside this lock.
    readonly object _gateLock = new();
    WledConnectionState _state = WledConnectionState.Connecting;
    ClientWebSocket? _socket;          // the running session's socket; null while no session runs
    CancellationTokenSource? _responseTimer;
    WledState? _cachedState;
    DateTimeOffset _cachedAt;
    DateTimeOffset _lastCommandAt = DateTimeOffset.MinValue;
    int _commandSeq;                   // counts arriving commands, so a send can tell whether it was overtaken
    int _commandDone;                  // counts finished commands; a read caches only when this stood still
    long _stateVersion;                // counts state messages seen over the WebSocket
    bool _errorLogged;                 // while the controller is not reachable, one warning is enough
    bool _disposed;
    volatile bool _disposedReleasing;  // true while Dispose unwinds: waiters on the gate are released (see SendAsync)
    volatile bool _inBackoff;          // true while the loop waits out a reconnect backoff; tests watch this
    CancellationTokenSource? _earlyRetry; // cuts a running reconnect wait short once (see SetState)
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

    /// <summary>True while the loop waits out a reconnect backoff; lets tests tell "waiting" from "about to wait".</summary>
    internal bool InBackoff => _inBackoff;

    /// <summary>The normalized address of the controller, like the HTTP transport's key (<see cref="WledHttpClient.BaseUrl"/>).</summary>
    internal string BaseUrl => _baseUrl;

    /// <summary>Raised after the state changed, with the new state, outside the lock; raised on whichever thread
    /// changed the state.</summary>
    public event Action<WledConnectionState>? StateChanged;

    /// <summary>True when the state is up: the WebSocket or, while it is down, HTTP.</summary>
    bool Up => State is WledConnectionState.ConnectedWebSocket or WledConnectionState.ConnectedHttp;

    /// <summary>Releases the send gate repeatedly while a Dispose is unwinding, so commands still waiting on it
    /// wake up and fail as not reachable. A sender that takes the gate in between will fail on its own, so the
    /// releasing stops then.</summary>
    Task ReleaseGateForWaitersAsync() => Task.Run(async () =>
    {
        while (_disposedReleasing)
        {
            try { _sendGate!.Release(); }
            catch (SemaphoreFullException) { return; } // the gate is full again: no waiter left that needs a release
            await Task.Delay(10);
        }
    });

    /// <summary>Waits until the connection is up again or the token is canceled; ends also when the connection is
    /// disposed. Used by a flash whose restore failed, to try again after the reconnect.</summary>
    public async Task WaitUntilUpAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        while (true)
        {
            linked.Token.ThrowIfCancellationRequested();
            if (Up) return;
            await Task.Delay(50, linked.Token);
        }
    }

    public async Task SendAsync(JsonObject state, CancellationToken cancellationToken)
    {
        // Disconnected fails before waiting on the gate, so commands do not pile up behind a dead controller.
        // The same holds after Dispose: commands still waiting on the gate are released and fail like these.
        if (!Up) throw new WledUnavailableException(_host);
        int seq;
        SemaphoreSlim gate;
        lock (_gateLock)
        {
            if (_disposed) throw new WledUnavailableException(_host);
            seq = ++_commandSeq;
            gate = _sendGate!;
            // Dispose while this command waits on the gate: hand the gate on to the waiter at once, so the
            // command fails as not reachable instead of running behind the connection's end.
            if (_disposedReleasing) _ = ReleaseGateForWaitersAsync();
        }
        await gate.WaitAsync(cancellationToken);
        try
        {
            lock (_gateLock)
            {
                // A Dispose in between ended the connection while the command waited on the gate.
                if (_disposed) throw new WledUnavailableException(_host);
            }
            if (!Up) throw new WledUnavailableException(_host);
            lock (_gateLock) _lastCommandAt = DateTimeOffset.UtcNow; // from now on the cache counts as stale
            string json = state.ToJsonString();
            if (Encoding.UTF8.GetByteCount(json) <= _options.MaxWebSocketMessageBytes)
            {
                // A copy with "v": true forced on top, so WLED answers with its state and the cache stays filled;
                // the copy loop skips "v", so a command setting "v" itself cannot turn the request off again.
                var reply = new JsonObject();
                foreach (var (key, value) in state) if (key != "v") reply[key] = value is null ? null : value.DeepClone();
                reply["v"] = true;
                if (await SendOverWebSocketAsync(reply.ToJsonString(), seq)) return;
            }
            // A regular HTTP command runs serialized like every other one, also while newer commands wait behind
            // it; only the retry after a failed WebSocket send gives up on an overtaken command (that check sits
            // in SendOverWebSocketAsync, which threw already when a newer command took over).
            cancellationToken.ThrowIfCancellationRequested();
            using var sendDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sendDeadline.CancelAfter(_options.SendTimeout);
            try
            {
                await _api.SendAsync(state, sendDeadline.Token);
                ClearFailure();
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // A send the caller itself canceled is the caller's decision, not a connection failure.
                if (e is OperationCanceledException) LogFailure(new TimeoutException($"Sending the command to WLED {_host} over HTTP timed out after {_options.SendTimeout.TotalMilliseconds:0} ms."));
                else LogFailure(e);
                throw;
            }
        }
        finally
        {
            lock (_gateLock)
            {
                _commandDone++; // a read only caches an answer that overlaps no command
                // A Dispose in between may already have released the gate for every waiting sender; releasing
                // one that is already free again would exceed its count.
                if (!_gateDisposed && gate.CurrentCount == 0) gate.Release();
            }
        }
    }

    public async Task<WledState?> ReadStateAsync(CancellationToken cancellationToken)
    {
        if (!Up) throw new WledUnavailableException(_host);
        lock (_gateLock) if (_disposed) throw new WledUnavailableException(_host);
        int seq;
        long version;
        int done;
        lock (_gateLock)
        {
            seq = _commandSeq;
            version = _stateVersion;
            done = _commandDone;
            // The cache counts only while the WebSocket is up, no command runs and its state message arrived
            // after the lockout that follows the last own command.
            if (State == WledConnectionState.ConnectedWebSocket && _sendGate?.CurrentCount == 1
                && _cachedState is not null && _cachedAt - _lastCommandAt >= _options.CacheLockout)
                return _cachedState;
        }
        // Its own limit: a device that does not answer within it is treated as not reachable, also when the
        // caller waits without a token (a flash reads before it flashes).
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.ReadTimeout);
        WledState? state;
        try { state = await _api.ReadStateAsync(deadline.Token); }
        catch (Exception e)
        {
            // A cancel of the caller passes on as it is; a limit of the read or a failed HTTP request is the
            // controller not answering.
            if (cancellationToken.IsCancellationRequested) throw;
            var unavailable = FromUnreachable(e);
            if (unavailable is not null) throw unavailable;
            throw;
        }
        ClearFailure();
        lock (_gateLock)
        {
            // Take the read only when nothing happened in between: no command started, none finished and none
            // still runs (the send gate is free), no newer state message arrived and no command waits for its
            // answer. Otherwise the answer may predate a command the read overlapped — also a long-running HTTP
            // POST — and caching it would keep a state from before that command.
            if (!_disposed && _sendGate?.CurrentCount == 1 && _commandSeq == seq && _commandDone == done
                && _stateVersion == version && _responseTimer is null && state is not null)
            {
                _cachedState = state;
                _cachedAt = DateTimeOffset.UtcNow;
            }
        }
        return state;
    }

    /// <summary>An HTTP failure of a send or a read: an error status of the controller stays as it is (a rule
    /// that failed is not a connection problem); a timeout or an error without a status code means the
    /// controller did not answer at all — it throws <see cref="WledUnavailableException"/> with the cause and
    /// drops the connection straight to <see cref="WledConnectionState.Disconnected"/> when the WebSocket is
    /// not up, so the next command fails at once instead of hitting its own timeout. Null for anything else.</summary>
    WledUnavailableException? FromUnreachable(Exception e)
    {
        if (e is HttpRequestException { StatusCode: not null }) return null;
        if (e is not (HttpRequestException or OperationCanceledException or TaskCanceledException or IOException or SocketException or WebSocketException)) return null;
        var timedOut = e is OperationCanceledException or TaskCanceledException;
        LogFailure(timedOut ? new TimeoutException($"WLED {_host} did not answer within {_options.ReadTimeout.TotalMilliseconds:0} ms.") : e);
        var unavailable = new WledUnavailableException(_host, e);
        if (State is WledConnectionState.ConnectedWebSocket or WledConnectionState.Connecting) return unavailable; // there the connection loop owns the state and probes HTTP itself
        SetState(WledConnectionState.Disconnected);
        _earlyRetry?.Cancel(); // the loop may start its next attempt now, without waiting out the backoff
        return unavailable;
    }

    /// <summary>A command or a read went through: the next failure is logged again (after a controller came back,
    /// a new problem must not stay silent behind an old one).</summary>
    void ClearFailure()
    {
        lock (_gateLock) _errorLogged = false;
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
            // An established connection that ended counts as lost, also when it was aborted; the probe below
            // decides between HTTP and disconnected.
            if (connectedAt is not null) SetState(WledConnectionState.Reconnecting);
            // The backoff resets only after the connection stayed up for a stable time.
            if (connectedAt is { } at && DateTimeOffset.UtcNow - at >= _options.StableConnectionTime)
                backoff = _options.InitialBackoff;
            // Probe HTTP before the next attempt: the connection keeps working over HTTP, or counts as disconnected.
            SetState(await ProbeAsync() ? WledConnectionState.ConnectedHttp : WledConnectionState.Disconnected);
            if (_disposed || _stopping.IsCancellationRequested) break;
            var wait = ComputeBackoffWait(backoff, _options.BackoffJitter, _jitter.NextDouble(), _options.MaxBackoff);
            _inBackoff = true; // Dispose must be able to end the wait; tests watch for it
            var retry = _earlyRetry = new CancellationTokenSource();
            using var waitDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, retry.Token);
            try { await Task.Delay(wait, waitDeadline.Token); }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { break; }
            // Otherwise the retry came early (a command found the controller not reachable): the attempt follows now.
            finally { _inBackoff = false; retry.Dispose(); if (ReferenceEquals(_earlyRetry, retry)) _earlyRetry = null; }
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
            lock (_gateLock)
            {
                _socket = null;
                StopResponseTimer();
            }
            socket.Dispose();
        }
        return connectedAt;
    }

    /// <summary>Receives one whole text message as JSON; null for binary messages and broken JSON. State messages of
    /// any size are accepted; only the outgoing limit applies to commands.</summary>
    async Task<JsonNode?> ReceiveMessageAsync(ClientWebSocket socket)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, _stopping.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new IOException($"WLED closed the WebSocket ({socket.CloseStatus}).");
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                // A binary message is dropped whole, at its own fragment boundary, never parsed half-built.
                while (!result.EndOfMessage) result = await socket.ReceiveAsync(buffer, _stopping.Token);
                continue;
            }
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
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
            // The deadline of the oldest pending command stands: further commands must not push it back, or a
            // stream of commands to a silent controller would keep a dead socket alive forever.
            if (_responseTimer is not null) return;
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
        bool changed;
        lock (_gateLock)
        {
            if (_state == next) return;
            var previous = _state;
            _state = next;
            changed = true;
            _log.LogInformation("WLED {Host}: {Previous} -> {Current}", _host, previous, next);
        }
        // Outside the lock: a listener may take its own lock (the UI hub does) and must not block the connection.
        if (changed) StateChanged?.Invoke(next);
    }

    /// <summary>Logs a failure; while the controller is not reachable one warning is enough, whatever text the
    /// failures carry (they alternate between timeouts and socket errors). After a command or read went through
    /// (<see cref="ClearFailure"/>) the next failure is logged again.</summary>
    void LogFailure(Exception error)
    {
        lock (_gateLock)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            _log.LogWarning(error, "WLED {Host}: {Message}", _host, error.Message);
        }
    }

    bool _gateDisposed;

    public async ValueTask DisposeAsync()
    {
        lock (_gateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _disposedReleasing = true; // SendAsync wakes the commands waiting on the gate while Dispose unwinds
            _responseTimer?.Cancel();
            _responseTimer = null;
            _socket?.Abort(); // ends the connect, the handshake send and the receive loop at once
        }
        _stopping.Cancel();
        try { await _loop; }
        catch (Exception) { } // the loop reports its own errors; Dispose never throws
        _disposedReleasing = false;
        // Commands still waiting on the gate were released while disposing and fail as not reachable; the
        // senders that already left the gate release it themselves (see SendAsync), so it is never disposed here.
        _stopping.Dispose();
    }
}