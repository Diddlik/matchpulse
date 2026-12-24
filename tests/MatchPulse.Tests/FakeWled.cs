using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

/// <summary>
/// A fake WLED controller on the loopback address: the HTTP API (<c>/json/state</c>, <c>/json/info</c>) and the
/// WebSocket <c>/ws</c> on one port (bound with port 0, like <c>FakeObs</c>). It can refuse the WebSocket (a device
/// without <c>/ws</c>), simulate an outage while the port stays bound, answer commands silently, delay the first
/// state message, push external state changes and counts commands per path plus concurrent and total WebSocket
/// connection attempts.
/// </summary>
sealed class FakeWled : IDisposable
{
    const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    // Port 0: the OS hands out a free port while binding, so no other process can take it in between.
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly List<TcpClient> _clients = [];
    readonly ConcurrentDictionary<WebSocket, byte> _webSockets = new();
    volatile bool _disposed;

    public FakeWled()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }
    public string Host => $"127.0.0.1:{Port}";

    /// <summary>The state the controller reports; every answer to a command or <c>{"v":true}</c> carries it.</summary>
    public JsonObject State { get; set; } = new() { ["on"] = true, ["bri"] = 128 };

    /// <summary>False answers 404 to <c>/ws</c>, like a device without a WebSocket endpoint.</summary>
    public bool WebSocketEnabled { get; set; } = true;

    /// <summary>True drops every incoming connection without an answer while the port stays bound: the device is down.</summary>
    public bool Outage { get; set; }

    /// <summary>Kills every open connection, like a cable pull: the next attempts still reach the bound port.</summary>
    public void DropConnections()
    {
        lock (_clients)
        {
            foreach (var client in _clients) client.Dispose();
        }
    }

    /// <summary>True sends the state once per WebSocket and then ignores every command: answers never arrive.</summary>
    public bool SilentAfterState { get; set; }

    /// <summary>False suppresses WLED state messages on connect and on <c>{"v":true}</c> requests.</summary>
    public bool SendWsState { get; set; } = true;

    /// <summary>Optional raw text frame sent right after the WebSocket upgrades (before any state message).</summary>
    public string? InitialWsText { get; set; }

    /// <summary>Optional hook awaited on every <c>GET /json/info</c> request before answering.</summary>
    public Func<Task>? OnInfoRequest { get; set; }

    /// <summary>When set, <c>GET /json/info</c> answers with this HTTP status instead of 200 OK.</summary>
    public HttpStatusCode? InfoStatus { get; set; }

    /// <summary>The body <c>GET /json/info</c> answers with 200 OK.</summary>
    public string InfoJson { get; set; } = """{"name":"Fake","ver":"test","leds":{"count":30,"maxseg":16}}""";

    /// <summary>Optional hook awaited on every metadata request (<c>/json/effects</c>, <c>/json/palettes</c>, <c>/presets.json</c>) before answering.</summary>
    public Func<string, Task>? OnMetadataRequest { get; set; }

    /// <summary>Delays the first state message of every WebSocket by this long, to hold a handshake open.</summary>
    public TimeSpan HandshakeDelay { get; set; }

    /// <summary>Delays every answer after the first state message by this long, so a command waits for its reply
    /// while other traffic (like an HTTP read) happens in between.</summary>
    public TimeSpan WsReplyDelay { get; set; }

    /// <summary>Delays the answer to <c>POST /json/state</c> by this long, holding a command open while other
    /// traffic (like an HTTP read) happens in between; the request itself is recorded immediately.</summary>
    public TimeSpan HttpPostDelay { get; set; }

    /// <summary>Delays the answer to <c>GET /json/state</c> by this long, after incrementing <see cref="StateReads"/>.</summary>
    public TimeSpan HttpGetDelay { get; set; }

    /// <summary>When set, <c>POST /json/state</c> answers with this HTTP status instead of 200 OK.</summary>
    public HttpStatusCode? HttpPostStatus { get; set; }

    /// <summary>When set, the state the controller switches to when the delayed POST answer finally arrives,
    /// like a device applying a command slowly.</summary>
    public JsonObject? StateAfterPost { get; set; }

    /// <summary>Metadata responses served by <c>/json/effects</c>, <c>/json/palettes</c> and <c>/presets.json</c>.</summary>
    public string EffectsJson { get; set; } = """["Solid","Blink","Strobe"]""";
    public string PalettesJson { get; set; } = """["Default","Rainbow"]""";
    public string PresetsJson { get; set; } = """{"0":{},"1":{"n":"Warm White"},"3":{"n":"Rainbow Pulse"}}""";

    /// <summary>Optional HTTP error statuses for metadata endpoints (defaults to 200 OK).</summary>
    public HttpStatusCode? EffectsStatus { get; set; }
    public HttpStatusCode? PalettesStatus { get; set; }
    public HttpStatusCode? PresetsStatus { get; set; }

    /// <summary>Delays each metadata response so concurrency and ordering tests can observe overlap.</summary>
    public TimeSpan MetadataDelay { get; set; }

    /// <summary>Counts of metadata requests, their order, and max concurrent metadata requests.</summary>
    public int EffectsReads;
    public int PalettesReads;
    public int PresetsReads;
    public List<string> MetadataOrder { get; } = [];
    public int MaxConcurrentMetadataReads;
    int _metadataInFlight;

    /// <summary>Commands recorded with the path they arrived on ("ws" or "http"); <c>{"v":true}</c> alone is no command.</summary>
    public List<(string Via, JsonObject Body)> Commands { get; } = [];

    /// <summary>Counts of <c>GET /json/state</c> and <c>GET /json/info</c> answers.</summary>
    public int StateReads;
    public int InfoReads;

    /// <summary>WebSocket connection attempts: total and the most that ran at the same time.</summary>
    public int WsAttempts;
    public int MaxConcurrentWsAttempts;
    int _wsInFlight;

    /// <summary>WebSocket attempts running right now, also while they are held open without an answer.</summary>
    public int WsInFlight => Volatile.Read(ref _wsInFlight);

    /// <summary>Changes the state and pushes it to every open WebSocket, like a change made on the device itself.</summary>
    public void ChangeState(JsonObject state)
    {
        State = state;
        foreach (var ws in _webSockets.Keys)
            _ = SendAsync(ws, new JsonObject { ["success"] = true, ["state"] = state.DeepClone() });
    }

    async Task AcceptAsync()
    {
        while (!_disposed)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); } catch (Exception) { return; } // stopped by Dispose
            lock (_clients)
            {
                if (_disposed) { client.Dispose(); return; }
                _clients.Add(client);
            }
            _ = ServeAsync(client);
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var (method, path, body, headers) = await ReadRequestAsync(stream);
            if (path is null) return;
            if (path == "/ws")
            {
                // Every WebSocket connection attempt is counted, also during an outage, where it is dropped without an answer.
                Interlocked.Increment(ref WsAttempts);
                var current = Interlocked.Increment(ref _wsInFlight);
                // The most attempts that ran at the same time; only the connection loop may connect, so this stays 1.
                lock (Commands) if (current > MaxConcurrentWsAttempts) MaxConcurrentWsAttempts = current;
                try
                {
                    if (!Outage) await ServeWebSocketAsync(stream, headers!);
                }
                finally { Interlocked.Decrement(ref _wsInFlight); }
                return;
            }
            if (Outage) return; // the device is down: HTTP is dropped without an answer too, the port stays bound
            await ServeHttpAsync(stream, method!, path, body!);
        }
        catch (Exception) when (_disposed)
        {
            // The test ended and closed the connection under it.
        }
        catch (Exception e) when (e is IOException or WebSocketException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
            // The client dropped the connection, e.g. after a timeout or an abort of its own.
        }
        finally
        {
            lock (_clients) _clients.Remove(client);
            client.Dispose();
        }
    }

    /// <summary>Reads request line, headers and body; returns method, path, body text and the raw headers.</summary>
    static async Task<(string? Method, string? Path, string? Body, string? Headers)> ReadRequestAsync(NetworkStream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        // Byte by byte up to the blank line, so a request without a body does not block on the body.
        while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one) == 0) return (null, null, null, null);
            head.Add(one[0]);
        }
        var lines = Encoding.UTF8.GetString([.. head]).Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length < 2) return (null, null, null, null);
        // A POST carries its body after the headers; read it by Content-Length so nothing is left in the stream.
        var contentLength = lines.Skip(1)
            .Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(p => int.TryParse(p[1].Trim(), out var n) ? n : 0)
            .DefaultIfEmpty(0).First();
        var body = string.Empty;
        if (contentLength > 0)
        {
            var bytes = new byte[contentLength];
            await stream.ReadExactlyAsync(bytes);
            body = Encoding.UTF8.GetString(bytes);
        }
        return (request[0], request[1], body, string.Join("\r\n", lines.Skip(1)));
    }

    async Task ServeHttpAsync(NetworkStream stream, string method, string path, string body)
    {
        string answer;
        if (method == "GET" && path == "/json/info")
        {
            if (OnInfoRequest is { } onInfo) await onInfo();
            if (Outage) return;
            InfoReads++;
            if (InfoStatus is { } infoStatus)
            {
                await WriteAsync(stream, $"HTTP/1.1 {(int)infoStatus} {infoStatus}\r\nContent-Type: application/json\r\nConnection: close\r\n", """{"error":"info"}""");
                return;
            }
            answer = InfoJson;
        }
        else if (method == "GET" && path is "/json/effects" or "/json/palettes" or "/presets.json")
        {
            var current = Interlocked.Increment(ref _metadataInFlight);
            lock (MetadataOrder)
            {
                MetadataOrder.Add(path);
                if (current > MaxConcurrentMetadataReads) MaxConcurrentMetadataReads = current;
                if (path == "/json/effects") EffectsReads++;
                else if (path == "/json/palettes") PalettesReads++;
                else PresetsReads++;
            }
            try
            {
                if (OnMetadataRequest is { } onMeta) await onMeta(path);
                if (Outage) return;
                if (MetadataDelay > TimeSpan.Zero) await Task.Delay(MetadataDelay);
                var (status, payload) = path switch
                {
                    "/json/effects" => (EffectsStatus, EffectsJson),
                    "/json/palettes" => (PalettesStatus, PalettesJson),
                    _ => (PresetsStatus, PresetsJson),
                };
                if (status is { } code)
                {
                    await WriteAsync(stream, $"HTTP/1.1 {(int)code} {code}\r\nContent-Type: application/json\r\nConnection: close\r\n", """{"error":"metadata"}""");
                    return;
                }
                answer = payload;
            }
            finally
            {
                Interlocked.Decrement(ref _metadataInFlight);
            }
        }
        else if (method == "GET" && path == "/json/state")
        {
            lock (Commands) StateReads++;
            if (HttpGetDelay > TimeSpan.Zero) await Task.Delay(HttpGetDelay);
            answer = State.ToJsonString(); // the bare state, like a controller; only the WebSocket wraps it
        }
        else if (method == "POST" && path == "/json/state")
        {
            if (HttpPostStatus is { } status)
            {
                await WriteAsync(stream, $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\nConnection: close\r\n", """{"error":"bad request"}""");
                return;
            }
            if (JsonNode.Parse(body) is JsonObject command) lock (Commands) Commands.Add(("http", command));
            if (HttpPostDelay > TimeSpan.Zero) await Task.Delay(HttpPostDelay);
            if (StateAfterPost is { } applied) State = (JsonObject)applied.DeepClone()!;
            answer = """{"success":true}""";
        }
        else { await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\n", string.Empty); return; }
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\n", answer);
    }

    async Task WriteAsync(NetworkStream stream, string head, string body)
    {
        var bytes = Encoding.UTF8.GetBytes($"{head}Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    async Task ServeWebSocketAsync(NetworkStream stream, string headers)
    {
        if (!WebSocketEnabled)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return;
        }
        if (await UpgradeAsync(stream, headers) is not { } ws) return;
        _webSockets[ws] = 0;
        try
        {
            if (HandshakeDelay > TimeSpan.Zero) await Task.Delay(HandshakeDelay);
            if (InitialWsText is { } initialText) await SendTextAsync(ws, initialText);
            if (SendWsState) await SendAsync(ws, FullState()); // the first state lets the handshake finish, even when answers stay silent
            while (await ReceiveAsync(ws) is { } message)
            {
                // A message with only "v" asks for the state (handshake or a command copy); anything else is a command.
                if (message is JsonObject { } obj && obj.AsObject().All(p => p.Key == "v"))
                {
                    if (!SilentAfterState && SendWsState) // answers may stay silent
                    {
                        if (WsReplyDelay > TimeSpan.Zero) await Task.Delay(WsReplyDelay);
                        await SendAsync(ws, FullState());
                    }
                    continue;
                }
                if (message is not JsonObject command) continue;
                lock (Commands) Commands.Add(("ws", (JsonObject)command.DeepClone()!));
                if (!SilentAfterState)
                {
                    if (WsReplyDelay > TimeSpan.Zero) await Task.Delay(WsReplyDelay);
                    await SendAsync(ws, new JsonObject { ["success"] = true });
                }
            }
        }
        finally { _webSockets.TryRemove(ws, out _); }
    }

    JsonObject FullState() => new()
    {
        ["success"] = true,
        ["state"] = (JsonObject)State.DeepClone()!,
        ["info"] = new JsonObject { ["name"] = "Fake", ["ver"] = "test" },
    };

    /// <summary>The HTTP/1.1 WebSocket upgrade (RFC 6455) without a subprotocol, from the headers already read.</summary>
    static async Task<WebSocket?> UpgradeAsync(NetworkStream stream, string headers)
    {
        var key = headers.Split("\r\n")
            .Select(l => l.Split(':', 2))
            .Where(p => p.Length == 2 && p[0].Trim().Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1].Trim())
            .FirstOrDefault();
        if (key is null) return null;
        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + WebSocketGuid)));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
        return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: Timeout.InfiniteTimeSpan);
    }

    static Task SendAsync(WebSocket ws, JsonNode message) =>
        SendTextAsync(ws, message.ToJsonString());

    static Task SendTextAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    static async Task<JsonNode?> ReceiveAsync(WebSocket ws)
    {
        var message = new MemoryStream();
        var buffer = new byte[65536];
        while (true)
        {
            WebSocketReceiveResult result;
            try { result = await ws.ReceiveAsync(buffer, CancellationToken.None); }
            catch (WebSocketException) { return null; } // the client aborted the socket
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            return JsonNode.Parse(message.ToArray());
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _listener.Stop();
        lock (_clients)
        {
            foreach (var client in _clients) client.Dispose();
            _clients.Clear();
        }
    }
}
