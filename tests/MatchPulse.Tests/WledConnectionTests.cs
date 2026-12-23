using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse.Tests;

/// <summary>Tests against a local fake controller with client timeouts: run them on their own, not next to other test classes.</summary>
[CollectionDefinition("WLED", DisableParallelization = true)]
public sealed class WledCollection;

// The WledConnection against a fake WLED controller on the loopback address, with a real HttpClient and ClientWebSocket.
[Collection("WLED")]
public sealed class WledConnectionTests
{
    /// <summary>Upper limit for an expected condition; only reached when the test fails, so it can be generous for slow CI runners.</summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    static WledConnectionOptions Fast(double backoffMs = 50) => new()
    {
        InitialBackoff = TimeSpan.FromMilliseconds(backoffMs),
        MaxBackoff = TimeSpan.FromMilliseconds(200),
        BackoffJitter = 0,
        StableConnectionTime = TimeSpan.FromMilliseconds(200),
        ConnectTimeout = TimeSpan.FromSeconds(2),
        KeepAliveInterval = TimeSpan.FromSeconds(1),
        KeepAliveTimeout = TimeSpan.FromSeconds(2),
        ResponseTimeout = TimeSpan.FromMilliseconds(300),
        SendTimeout = TimeSpan.FromMilliseconds(500),
        CacheLockout = TimeSpan.FromMilliseconds(100),
    };

    static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition(), "The condition did not come true in time.");
    }

    /// <summary>Dispose with a limit: a hung DisposeAsync fails the test instead of stalling it.</summary>
    static async Task DisposeWithLimit(IAsyncDisposable disposable)
    {
        var dispose = disposable.DisposeAsync().AsTask();
        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(Patience)));
        await dispose;
    }

    [Theory]
    [InlineData("192.168.1.50", "ws://192.168.1.50/ws")]
    [InlineData("http://192.168.1.50/", "ws://192.168.1.50/ws")]
    [InlineData("wled.local", "ws://wled.local/ws")]
    [InlineData("192.168.1.50:8080", "ws://192.168.1.50:8080/ws")]
    public void The_WebSocket_address_follows_the_http_address(string host, string expected) =>
        Assert.Equal(expected, WledConnection.WebSocketUrl(host));

    [Fact]
    public async Task Commands_run_over_the_WebSocket_fall_back_to_HTTP_and_return_to_the_socket()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0); // the fake records the command when it reads it
        var first = Assert.Single(fake.Commands);
        Assert.Equal("ws", first.Via);
        Assert.Equal(true, (bool?)first.Body["on"]);
        Assert.Equal(true, (bool?)first.Body["v"]); // the copy asks the controller for its state

        // The WebSocket dies: the connection keeps working over HTTP while it reconnects.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await Until(() => connection.State == WledConnectionState.ConnectedHttp);
        await connection.SendAsync(new JsonObject { ["on"] = false }, default);
        Assert.Equal("http", fake.Commands.Last().Via);

        // The WebSocket comes back on its own: the next command uses it again.
        fake.WebSocketEnabled = true;
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        await connection.SendAsync(new JsonObject { ["bri"] = 50 }, default);
        await Until(() => fake.Commands.Count == 3);
        Assert.Equal("ws", fake.Commands.Last().Via);
    }

    [Fact]
    public async Task A_device_without_a_WebSocket_runs_over_HTTP()
    {
        using var fake = new FakeWled { WebSocketEnabled = false };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());

        await Until(() => connection.State == WledConnectionState.ConnectedHttp);
        await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0);
        Assert.Equal("http", Assert.Single(fake.Commands).Via);

        var state = await connection.ReadStateAsync(default);
        Assert.Equal(128, state!.Brightness);
        Assert.Equal(1, fake.StateReads);
    }

    [Fact]
    public async Task External_changes_fill_the_cache_and_a_reconnect_reconciles_it()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // An external change arrives over the socket; once the connection has it, reads come from the cache.
        fake.ChangeState(new JsonObject { ["on"] = true, ["bri"] = 200 });
        await UntilCacheServes(connection, fake);

        // The socket dies and the device changes while it is down; the new session reconciles the state.
        fake.DropConnections();
        fake.ChangeState(new JsonObject { ["on"] = false, ["bri"] = 300 });
        await Until(() => fake.WsAttempts >= 2 && connection.State == WledConnectionState.ConnectedWebSocket);

        var reads = fake.StateReads;
        var state = await connection.ReadStateAsync(default);
        Assert.Equal((false, 300), (state!.On, state.Brightness));
        Assert.Equal(reads, fake.StateReads); // served from the reconciled cache, not read again
    }

    [Fact]
    public async Task Many_commands_during_an_outage_keep_one_connection_attempt_and_fail_without_catchup()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        fake.Outage = true; // every connection is dropped without an answer, the port stays bound
        fake.DropConnections();

        // Commands in the window before the connection notices the outage may still hand their bytes to the
        // dying socket; they fail or vanish, but none of them reaches the device.
        for (var i = 0; i < 50; i++)
            try { await connection.SendAsync(new JsonObject { ["on"] = true }, default); }
            catch (Exception) { }
        await Until(() => connection.State == WledConnectionState.Disconnected);
        for (var i = 0; i < 50; i++)
            await Assert.ThrowsAsync<WledUnavailableException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        await Until(() => fake.WsAttempts >= 3); // several reconnect attempts ran during the outage

        // Only the connection loop connects, so never more than one attempt runs at the same time,
        // and nothing that failed during the outage shows up later, also not over HTTP.
        Assert.Equal(1, fake.MaxConcurrentWsAttempts);
        Assert.Empty(fake.Commands);

        fake.Outage = false;
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        Assert.Empty(fake.Commands); // the failed commands were never caught up
    }

    [Fact]
    public async Task Commands_over_the_message_limit_go_over_HTTP()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var big = new JsonObject
        {
            ["seg"] = new JsonArray([.. Enumerable.Range(0, 40)
                .Select(_ => (JsonNode)new JsonObject { ["col"] = new JsonArray(new JsonArray(1, 2, 3), new JsonArray(4, 5, 6)) })]),
        };
        Assert.True(big.ToJsonString().Length > 1024);
        await connection.SendAsync(big, default);
        await Until(() => fake.Commands.Count > 0);
        Assert.Equal("http", Assert.Single(fake.Commands).Via);

        await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count == 2);
        Assert.Equal("ws", fake.Commands.Last().Via);
    }

    [Fact]
    public async Task Missing_answers_abort_the_socket_and_the_connection_rebuilds()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        fake.SilentAfterState = true; // the command goes out, but no answer ever arrives
        await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0);
        Assert.Equal("ws", Assert.Single(fake.Commands).Via);

        // The answer timer runs out: the socket is aborted and the WebSocket is rebuilt on its own.
        await Until(() => fake.WsAttempts >= 2 && connection.State == WledConnectionState.ConnectedWebSocket);
        Assert.Equal("ws", Assert.Single(fake.Commands).Via); // the command was sent, not repeated over HTTP
    }

    [Fact]
    public async Task ReadStateAsync_does_not_serve_the_cache_right_after_a_command()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // Wait until the cache holds a state that reads serve without HTTP (see the external-change test for the pattern).
        fake.ChangeState(new JsonObject { ["on"] = true, ["bri"] = 200 });
        await UntilCacheServes(connection, fake);

        await connection.SendAsync(new JsonObject { ["on"] = false }, default);
        var reads = fake.StateReads;
        var state = await connection.ReadStateAsync(default);

        // The state message answering the command is too fresh: the read goes over HTTP instead.
        Assert.True(fake.StateReads > reads);
        Assert.NotNull(state);

        // After the lockout the cache answers again without a new HTTP read.
        var settled = false;
        var deadline = DateTime.UtcNow + Patience;
        while (!settled && DateTime.UtcNow < deadline)
        {
            var before = fake.StateReads;
            await connection.ReadStateAsync(default);
            if (fake.StateReads == before) settled = true;
            else await Task.Delay(20);
        }
        Assert.True(settled);
    }

    [Fact]
    public async Task The_same_failure_is_logged_once_while_it_repeats()
    {
        using var fake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());

        await Until(() => connection.State == WledConnectionState.Disconnected);
        await Until(() => fake.WsAttempts >= 3); // the same failure comes again and again

        var warnings = log.Lines.Where(l => l.Level == LogLevel.Warning).Select(l => l.Message).ToList();
        Assert.NotEmpty(warnings);
        Assert.Equal(warnings.Count, warnings.Distinct().Count());
    }

    [Fact]
    public async Task Dispose_ends_the_loop_quickly_during_a_long_backoff()
    {
        using var fake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast(backoffMs: 30_000));
        await Until(() => fake.WsAttempts >= 1); // the first attempt failed; the loop now waits out a long backoff

        await DisposeWithLimit(connection);
        await DisposeWithLimit(connection); // DisposeAsync may be called several times

        // The loop is gone: no further attempt comes, and the caller's HttpClient still works.
        // (One ConnectAsync may reach the fake more than once when the peer drops the connection, so the count
        // at Dispose is the mark the loop must not pass.)
        var attempts = fake.WsAttempts;
        await Task.Delay(200);
        Assert.Equal(attempts, fake.WsAttempts);
        fake.Outage = false;
        using var response = await http.GetAsync($"http://{fake.Host}/json/info");
        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Dispose_ends_the_loop_during_a_handshake()
    {
        using var fake = new FakeWled { HandshakeDelay = TimeSpan.FromSeconds(30) };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => fake.WsAttempts >= 1); // the upgrade ran; the first state message is still delayed

        await DisposeWithLimit(connection);
    }

    /// <summary>Reads until one read is served from the cache (no HTTP read) with the pushed state.</summary>
    static async Task UntilCacheServes(WledConnection connection, FakeWled fake)
    {
        WledState? state = null;
        await Until(async () =>
        {
            var before = fake.StateReads;
            state = await connection.ReadStateAsync(default);
            return state?.Brightness == 200 && fake.StateReads == before;
        });
        Assert.NotNull(state);
    }

    /// <summary>An async condition poller: runs the condition until it is true or the patience runs out.</summary>
    static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(await condition(), "The condition did not come true in time.");
    }

    sealed class LogCollector : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
        }
    }
}
