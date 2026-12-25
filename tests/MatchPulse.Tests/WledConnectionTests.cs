using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MatchPulse.Tests;

/// <summary>Tests against a local fake controller with client timeouts: run them on their own, not next to other test classes.</summary>
[CollectionDefinition("WLED", DisableParallelization = true)]
public sealed class WledCollection;

// @@WLEDTESTHELPERS@@

// The WLED tests run against a fake WLED controller on the loopback address, with a real HttpClient and ClientWebSocket.
[Collection("WLED")]
public sealed class WledConnectionTests
{
    static WledConnectionOptions Fast(double backoffMs = 50) => new()
    {
        InitialBackoff = TimeSpan.FromMilliseconds(backoffMs),
        MaxBackoff = TimeSpan.FromMilliseconds(200),
        BackoffJitter = 0,
        StableConnectionTime = TimeSpan.FromMilliseconds(200),
        // Long: a connection held open by a delayed handshake must stay open while a test works, not time out.
        ConnectTimeout = TimeSpan.FromSeconds(30),
        KeepAliveInterval = TimeSpan.FromSeconds(1),
        KeepAliveTimeout = TimeSpan.FromSeconds(2),
        ResponseTimeout = TimeSpan.FromMilliseconds(300),
        SendTimeout = TimeSpan.FromMilliseconds(500),
        CacheLockout = TimeSpan.FromMilliseconds(100),
    };

    static Task Until(Func<bool> condition) => WledTestHelpers.Until(condition);

    /// <summary>Dispose with a limit: a hung DisposeAsync fails the test instead of stalling it.</summary>
    static Task DisposeWithLimit(IAsyncDisposable disposable) => WledTestHelpers.DisposeWithLimit(disposable);

    [Theory]
    [InlineData("192.168.1.50", "ws://192.168.1.50/ws")]
    [InlineData("http://192.168.1.50/", "ws://192.168.1.50/ws")]
    [InlineData("wled.local", "ws://wled.local/ws")]
    [InlineData("192.168.1.50:8080", "ws://192.168.1.50:8080/ws")]
    public void The_WebSocket_address_follows_the_http_address(string host, string expected) =>
        Assert.Equal(expected, WledConnection.WebSocketUrl(host));

    [Fact]
    public void Default_keep_alive_options_tolerate_slow_controllers()
    {
        var options = new WledConnectionOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), options.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(20), options.KeepAliveTimeout);
    }

    [Fact]
    public async Task Commands_run_over_the_WebSocket_fall_back_to_HTTP_and_return_to_the_socket()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0); // the fake records the command when it reads it
        var first = Assert.Single(fake.Commands);
        Assert.Equal("ws", first.Via);
        Assert.Equal(true, (bool?)first.Body["on"]);
        Assert.Equal(true, (bool?)first.Body["v"]); // the copy asks the controller for its state

        // The WebSocket dies: the loss of the established session shows as Reconnecting, then HTTP keeps the
        // connection working while it reconnects.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await Until(() => connection.State == WledConnectionState.ConnectedHttp);
        Assert.Contains(log.Lines, l => l.Message.Contains("-> Reconnecting"));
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
        await UntilCacheServes(connection, fake, 200);

        // The socket dies and the device changes while it is down; the new session reconciles the state with a
        // message larger than the outgoing limit, which the connection must still accept.
        fake.DropConnections();
        fake.ChangeState(new JsonObject { ["on"] = false, ["bri"] = 300, ["note"] = new string('x', 2048) });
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

        // A reconnect attempt held open (the handshake stalls) while many commands run at the same time: the
        // attempt stays open through the whole burst, only the loop ever connects, and every command runs.
        var attemptsBefore = fake.WsAttempts;
        fake.HandshakeDelay = TimeSpan.FromSeconds(30);
        fake.DropConnections();
        // A new attempt arrived and is held open without an answer.
        await Until(() => fake.WsAttempts > attemptsBefore && fake.WsInFlight == 1);
        await Task.WhenAll([.. Enumerable.Range(0, 30)
            .Select(i => Task.Run(() => connection.SendAsync(new JsonObject { ["bri"] = i }, default)))]);
        Assert.Equal(1, fake.WsInFlight); // the held attempt was never overlapped or replaced by another
        Assert.Equal(1, fake.MaxConcurrentWsAttempts);
        await Until(() => fake.Commands.Count >= 30);
        Assert.All(fake.Commands, c => Assert.Equal("http", c.Via)); // the WebSocket never carried a command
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
        // The answer limit is generous enough that all commands are surely sent before it runs out.
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { ResponseTimeout = TimeSpan.FromSeconds(2) });
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        fake.SilentAfterState = true; // the commands go out, but no answer ever arrives
        for (var i = 0; i < 3; i++)
            await connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count >= 3);

        // The deadline of the first command runs out even though two more commands followed: the socket is
        // aborted and the WebSocket is rebuilt on its own, without pushing the deadline back.
        await Until(() => fake.WsAttempts >= 2 && connection.State == WledConnectionState.ConnectedWebSocket);
        Assert.Equal(3, fake.Commands.Count);
        Assert.All(fake.Commands, c => Assert.Equal("ws", c.Via)); // all sent over the socket, none repeated over HTTP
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
        await UntilCacheServes(connection, fake, 200);

        await connection.SendAsync(new JsonObject { ["on"] = false }, default);
        var reads = fake.StateReads;
        var state = await connection.ReadStateAsync(default);

        // The state message answering the command is too fresh: the read goes over HTTP instead.
        Assert.True(fake.StateReads > reads);
        Assert.NotNull(state);

        // After the lockout the cache answers again without a new HTTP read.
        var settled = false;
        var deadline = DateTime.UtcNow + WledTestHelpers.Patience;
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
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { InitialBackoff = TimeSpan.FromSeconds(30), MaxBackoff = TimeSpan.FromSeconds(30) });
        // The first attempt failed and the long backoff has provably begun before Dispose is called.
        await Until(() => fake.WsAttempts >= 1 && connection.InBackoff && connection.State == WledConnectionState.Disconnected);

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

    [Fact]
    public async Task The_connect_timeout_ends_an_open_silent_socket_too()
    {
        // The upgrade succeeds but no state message ever comes: the connect limit must bound the blocking
        // receive as well, and HTTP stays reachable next to it.
        using var fake = new FakeWled { HandshakeDelay = TimeSpan.FromSeconds(30) };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { ConnectTimeout = TimeSpan.FromMilliseconds(500) });

        await Until(() => fake.WsAttempts >= 2); // the first attempt hit the limit and was retried
        Assert.NotEqual(WledConnectionState.ConnectedWebSocket, connection.State);
        await Until(() => connection.State == WledConnectionState.ConnectedHttp); // the HTTP probe keeps answering
    }

    [Fact]
    public async Task Queued_HTTP_commands_all_run_serialized_and_none_is_overtaken()
    {
        using var fake = new FakeWled { WebSocketEnabled = false }; // every command goes over HTTP
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedHttp);

        // Many callers at once: each waits for its turn and runs, also when newer commands already wait.
        await Task.WhenAll([.. Enumerable.Range(0, 10)
            .Select(i => Task.Run(() => connection.SendAsync(new JsonObject { ["bri"] = i }, default)))]);

        await Until(() => fake.Commands.Count >= 10);
        Assert.Equal(10, fake.Commands.Count);
        Assert.All(fake.Commands, c => Assert.Equal("http", c.Via));
        Assert.Equal([.. Enumerable.Range(0, 10)], fake.Commands.Select(c => (int?)c.Body["bri"]).Order());
    }

    [Fact]
    public async Task An_HTTP_read_overlapping_a_command_does_not_fill_the_cache_with_the_old_state()
    {
        using var fake = new FakeWled { WsReplyDelay = TimeSpan.FromSeconds(3) };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { ResponseTimeout = TimeSpan.FromSeconds(10), CacheLockout = TimeSpan.FromMilliseconds(50) });
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // The command goes over the socket; its answer (still the old state) arrives three seconds later.
        await connection.SendAsync(new JsonObject { ["on"] = true }, default);

        // The read runs while the command waits for its answer, so its result may predate the command.
        var state = await connection.ReadStateAsync(default);
        Assert.Equal(128, state!.Brightness);

        // Once the cache lockout passed, a serving cache would answer without HTTP; the read above must not
        // have filled it, so the next read goes over HTTP again.
        await Task.Delay(200);
        var reads = fake.StateReads;
        await connection.ReadStateAsync(default);
        Assert.True(fake.StateReads > reads);
    }

    [Fact]
    public async Task An_HTTP_read_during_a_running_command_does_not_fill_the_cache_with_the_old_state()
    {
        using var fake = new FakeWled
        {
            HttpPostDelay = TimeSpan.FromSeconds(2),
            StateAfterPost = new JsonObject { ["on"] = true, ["bri"] = 300 },
        };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { SendTimeout = TimeSpan.FromSeconds(10), CacheLockout = TimeSpan.FromMilliseconds(200) });
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // The cache warms up with a pushed state, so an old cache has something to serve.
        fake.ChangeState(new JsonObject { ["on"] = true, ["bri"] = 200 });
        await UntilCacheServes(connection, fake, 200);

        // A command over the limit runs as HTTP POST; the device applies it slowly, so /json/state keeps
        // reporting the pre-command state while the POST is open.
        var big = new JsonObject
        {
            ["seg"] = new JsonArray([.. Enumerable.Range(0, 40)
                .Select(_ => (JsonNode)new JsonObject { ["col"] = new JsonArray(new JsonArray(1, 2, 3), new JsonArray(4, 5, 6)) })]),
        };
        var send = Task.Run(() => connection.SendAsync(big, default));
        await Until(() => fake.Commands.Count > 0); // the POST arrived at the device, its answer is still delayed

        // Past the cache lockout, so a cache filled now would be served to the next read.
        await Task.Delay(400);
        var during = await connection.ReadStateAsync(default);
        Assert.Equal(200, during!.Brightness); // the device still reports the state before the command

        await send; // the POST answer arrives and the device switches to bri 300

        // The read above overlapped the running command, so it must not have filled the cache: the next read
        // goes over HTTP again and sees the applied state, not the old one from the cache.
        var reads = fake.StateReads;
        var after = await connection.ReadStateAsync(default);
        Assert.True(fake.StateReads > reads);
        Assert.Equal(300, after!.Brightness);
    }

    [Fact]
    public async Task A_command_that_sets_v_false_still_asks_for_the_state()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        await connection.SendAsync(new JsonObject { ["on"] = true, ["v"] = false }, default);
        await Until(() => fake.Commands.Count > 0);
        var command = Assert.Single(fake.Commands);
        Assert.Equal("ws", command.Via);
        Assert.Equal(true, (bool?)command.Body["v"]); // the copy forces "v" true, whatever the command said
    }

    [Fact]
    public async Task A_timing_out_HTTP_send_is_logged_once_while_it_repeats()
    {
        // Commands over the message limit run as HTTP POST; the fake never answers within the send limit, so
        // the caller gets an exception and the connection must log the timeout — but only once while the
        // same failure repeats.
        using var fake = new FakeWled { HttpPostDelay = TimeSpan.FromSeconds(5) };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log,
            Fast() with { SendTimeout = TimeSpan.FromMilliseconds(300) });
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var big = new JsonObject
        {
            ["seg"] = new JsonArray([.. Enumerable.Range(0, 40)
                .Select(_ => (JsonNode)new JsonObject { ["col"] = new JsonArray(new JsonArray(1, 2, 3), new JsonArray(4, 5, 6)) })]),
        };
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAnyAsync<Exception>(() => connection.SendAsync(big, default));

        var warnings = log.Lines.Where(l => l.Level == LogLevel.Warning).Select(l => l.Message).ToList();
        var timeouts = warnings.Where(m => m.Contains("timed out")).ToList();
        Assert.NotEmpty(timeouts); // the failing HTTP send is reported
        Assert.Single(timeouts);   // the same timeout is not reported again while it repeats
        Assert.Equal(warnings.Count, warnings.Distinct().Count());
    }

    [Fact]
    public void Backoff_waits_grow_but_never_pass_the_maximum()
    {
        var max = TimeSpan.FromSeconds(30);
        for (var backoff = TimeSpan.FromMilliseconds(1); backoff <= max; backoff *= 2)
            foreach (var sample in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
            {
                var wait = WledConnection.ComputeBackoffWait(backoff, 0.25, sample, max);
                Assert.True(wait > TimeSpan.Zero && wait <= max, $"{backoff} at {sample} waited {wait}.");
            }
        // Without a spread the wait is exactly the backoff, and the maximum cuts even a huge one.
        Assert.Equal(TimeSpan.FromSeconds(5), WledConnection.ComputeBackoffWait(TimeSpan.FromSeconds(5), 0.25, 0.5, max));
        Assert.Equal(max, WledConnection.ComputeBackoffWait(TimeSpan.FromDays(1), 0.25, 1.0, max));
    }

    [Fact]
    public async Task After_Dispose_commands_fail_as_not_reachable()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        await DisposeWithLimit(connection);
        await Assert.ThrowsAsync<WledUnavailableException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        await Assert.ThrowsAsync<WledUnavailableException>(() => connection.ReadStateAsync(default));
    }

    [Fact]
    public async Task A_command_waiting_for_the_gate_fails_when_the_connection_is_disposed()
    {
        using var fake = new FakeWled { HttpPostDelay = TimeSpan.FromSeconds(5) };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(),
            Fast() with { SendTimeout = TimeSpan.FromSeconds(10) });
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // Commands over the message limit run as HTTP POST; the first holds the gate while its answer is delayed.
        var big = new JsonObject
        {
            ["seg"] = new JsonArray([.. Enumerable.Range(0, 40)
                .Select(_ => (JsonNode)new JsonObject { ["col"] = new JsonArray(new JsonArray(1, 2, 3), new JsonArray(4, 5, 6)) })]),
        };
        var first = Task.Run(() => connection.SendAsync(big, default));
        await Until(() => fake.Commands.Count > 0); // the POST arrived, its answer is still delayed
        var waiting = Task.Run(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        await Task.Delay(100); // the second command now waits for the gate

        await DisposeWithLimit(connection); // releases the gate: the waiting command must not hang or throw ObjectDisposedException
        await Assert.ThrowsAsync<WledUnavailableException>(() => waiting);
        await first; // the running POST ran to its end when Dispose did not abort it
    }

    [Fact]
    public async Task The_read_limit_makes_a_silent_device_not_reachable()
    {
        // The device accepts HTTP but does not answer /json/state within SendTimeout: the read fails as
        // WledUnavailableException and a caller cancellation still propagates as OperationCanceledException.
        using var fake = new FakeWled { WebSocketEnabled = false, HttpGetDelay = TimeSpan.FromSeconds(5) };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log,
            Fast() with { SendTimeout = TimeSpan.FromMilliseconds(200) });
        await Until(() => connection.State == WledConnectionState.ConnectedHttp && connection.InBackoff);

        // Caller cancellation propagates unchanged.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.ReadStateAsync(cts.Token));

        // Connection timeout becomes WledUnavailableException and switches immediately to Disconnected.
        var readsBefore = fake.StateReads;
        var readTask = connection.ReadStateAsync(default);
        await Until(() => fake.StateReads > readsBefore);
        fake.Outage = true;
        var ex = await Assert.ThrowsAsync<WledUnavailableException>(() => readTask);
        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(WledConnectionState.Disconnected, connection.State);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task HTTP_send_timeout_switches_to_Disconnected_and_subsequent_commands_fail_immediately()
    {
        using var fake = new FakeWled { WebSocketEnabled = false, HttpPostDelay = TimeSpan.FromSeconds(5) };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log,
            Fast() with { InitialBackoff = TimeSpan.FromSeconds(30), MaxBackoff = TimeSpan.FromSeconds(30), SendTimeout = TimeSpan.FromMilliseconds(200) });
        await Until(() => connection.State == WledConnectionState.ConnectedHttp && connection.InBackoff);

        var attemptsBefore = fake.WsAttempts;
        var firstTask = connection.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0);
        fake.Outage = true;
        var first = await Assert.ThrowsAsync<WledUnavailableException>(() => firstTask);
        Assert.IsType<TimeoutException>(first.InnerException);
        Assert.Equal(WledConnectionState.Disconnected, connection.State);

        // Subsequent commands fail immediately instead of waiting for SendTimeout.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<WledUnavailableException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(150), $"Expected immediate failure, took {sw.Elapsed}.");

        // Early retry runs without waiting 30s.
        await Until(() => fake.WsAttempts > attemptsBefore);
    }

    [Fact]
    public async Task HTTP_status_error_is_preserved_and_does_not_disconnect()
    {
        using var fake = new FakeWled { WebSocketEnabled = false, HttpPostStatus = System.Net.HttpStatusCode.BadRequest };
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        await Until(() => connection.State == WledConnectionState.ConnectedHttp);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal(WledConnectionState.ConnectedHttp, connection.State);
    }

    [Fact]
    public async Task Alternating_failures_log_once_per_outage_and_reset_after_reconnect()
    {
        using var fake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());

        await Until(() => connection.State == WledConnectionState.Disconnected);
        await Until(() => fake.WsAttempts >= 3);
        int warningsFirstOutage;
        lock (log.Lines) warningsFirstOutage = log.Lines.Count(l => l.Level == LogLevel.Warning);
        Assert.Equal(1, warningsFirstOutage);

        // Recover: warning limit resets on reconnect.
        fake.Outage = false;
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        // A second outage logs one warning again.
        fake.Outage = true;
        fake.DropConnections();
        await Until(() => connection.State == WledConnectionState.Disconnected);
        await Until(() => fake.WsAttempts >= 5);
        int warningsSecondOutage;
        lock (log.Lines) warningsSecondOutage = log.Lines.Count(l => l.Level == LogLevel.Warning);
        Assert.Equal(2, warningsSecondOutage);
    }

    /// <summary>Holds every <c>GET /json/info</c> of the fake open from now on; returns how many arrived since.</summary>
    static Func<int> HoldProbes(FakeWled fake)
    {
        var probes = 0;
        fake.OnInfoRequest = () =>
        {
            Interlocked.Increment(ref probes);
            return Task.Delay(Timeout.Infinite);
        };
        return () => Volatile.Read(ref probes);
    }

    static List<string> Warnings(LogCollector log)
    {
        lock (log.Lines) return [.. log.Lines.Where(l => l.Level == LogLevel.Warning).Select(l => l.Message)];
    }

    static bool IsProbeTimeout(string message) => message.Contains("/json/info") && message.Contains("timed out");

    [Fact]
    public async Task A_timed_out_HTTP_probe_is_logged_once_next_to_the_WebSocket_failure()
    {
        using var fake = new FakeWled { WebSocketEnabled = false };
        var probes = HoldProbes(fake);
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());

        await Until(() => probes() >= 3); // the third probe started, so two have timed out
        Assert.Equal(WledConnectionState.Disconnected, connection.State);

        var warnings = Warnings(log);
        Assert.Equal(2, warnings.Count);
        Assert.False(IsProbeTimeout(warnings[0])); // the refused WebSocket came first and did not hide the timeout
        Assert.True(IsProbeTimeout(warnings[1]));
        Assert.Contains(fake.Host, warnings[1]);
        Assert.Contains("300 ms", warnings[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_probe_timeout_is_logged_again_after_the_connection_recovered(bool overWebSocket)
    {
        using var fake = new FakeWled { WebSocketEnabled = false };
        var probes = HoldProbes(fake);
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());
        await Until(() => probes() >= 3);
        Assert.Single(Warnings(log), IsProbeTimeout);

        if (overWebSocket) fake.WebSocketEnabled = true;
        else fake.OnInfoRequest = null;
        var recovered = overWebSocket ? WledConnectionState.ConnectedWebSocket : WledConnectionState.ConnectedHttp;
        await Until(() => connection.State == recovered);

        // The second outage logs its first timeout and suppresses the repeated one again.
        probes = HoldProbes(fake);
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await Until(() => probes() >= 3);
        Assert.Equal(2, Warnings(log).Count(IsProbeTimeout));
    }

    [Fact]
    public async Task Dispose_during_a_probe_logs_no_timeout()
    {
        using var fake = new FakeWled { WebSocketEnabled = false };
        var probes = HoldProbes(fake);
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log,
            Fast() with { ResponseTimeout = TimeSpan.FromMinutes(5) });
        await Until(() => probes() == 1); // the probe is open and far from its limit

        await DisposeWithLimit(connection);
        Assert.DoesNotContain(Warnings(log), IsProbeTimeout);
    }

    [Fact]
    public async Task An_error_status_of_the_probe_adds_no_warning()
    {
        using var fake = new FakeWled { WebSocketEnabled = false, InfoStatus = System.Net.HttpStatusCode.InternalServerError };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connection = new WledConnection(http, fake.Host, log, Fast());

        await Until(() => fake.WsAttempts >= 3);
        Assert.Equal(WledConnectionState.Disconnected, connection.State);
        Assert.DoesNotContain("/json/info", Assert.Single(Warnings(log))); // only the refused WebSocket
    }

    // ---------- the manager of the kept connections ----------

    static WledSettings Settings(params (string Host, bool Enabled)[] devices) =>
        new(true, [.. devices.Select((d, i) => new WledDevice($"d{i}", $"Desk {i}", d.Host))]);

    [Fact]
    public async Task Devices_of_the_same_address_share_one_connection_and_Configure_keeps_it()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(new LogCollector(), http, Fast());

        var settings = new WledSettings(true,
        [
            new WledDevice("d1", "Desk", fake.Host),
            new WledDevice("d2", "Living", $"http://{fake.Host.ToUpperInvariant()}/"), // the same address in another spelling
        ]);
        connections.Configure(settings);
        var first = connections.For(fake.Host);
        connections.Configure(settings);
        var second = connections.For(fake.Host);
        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(first, connections.For($"HTTP://{fake.Host}/json"));
        await Until(() => first!.State == WledConnectionState.ConnectedWebSocket);
        Assert.Equal(1, fake.WsAttempts); // one connection, so one connect attempt

        // Configuring again with the same addresses keeps the instance: no new connection, no new attempt.
        connections.Configure(settings);
        Assert.Same(first, connections.For(fake.Host));
        Assert.Equal(1, fake.WsAttempts);
        Assert.Equal(WledConnectionState.ConnectedWebSocket, connections.StateOf(fake.Host));
    }

    [Fact]
    public async Task Removing_a_device_or_switching_the_plugin_off_closes_its_connection_without_waiting()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(new LogCollector(), http, Fast());

        connections.Configure(Settings((fake.Host, true)));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        // Configure returns at once even while the connection is still closing in the background.
        var start = DateTime.UtcNow;
        connections.Configure(new WledSettings(true, []));
        Assert.True(DateTime.UtcNow - start < TimeSpan.FromSeconds(5), "Configure waited for the closing connection.");
        Assert.Null(connections.For(fake.Host));
        Assert.True(connection!.ClosedByConfigure);
        await DisposeWithLimit(connection);
        await Assert.ThrowsAsync<WledUnavailableException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));

        // Disabled: no connections at all.
        connections.Configure(Settings((fake.Host, true)));
        connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        connections.Configure(new WledSettings(false, [new WledDevice("d1", "Desk", fake.Host)]));
        Assert.Null(connections.For(fake.Host));
        Assert.True(connection!.ClosedByConfigure);
        await DisposeWithLimit(connection);
    }

    [Fact]
    public async Task DisposeAsync_waits_for_background_closes_started_by_Configure()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        var connections = new WledConnections(new LogCollector(), http, Fast());

        connections.Configure(Settings((fake.Host, true)));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        connections.Configure(new WledSettings(true, []));
        Assert.Null(connections.For(fake.Host));
        await DisposeWithLimit(connections);

        // After DisposeAsync returns, the background-closed connection must already reject commands.
        await Assert.ThrowsAsync<WledUnavailableException>(() => connection!.SendAsync(new JsonObject { ["on"] = true }, default));
    }

    [Fact]
    public async Task An_invalid_host_is_skipped_and_the_other_devices_still_connect()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connections = new WledConnections(log, http, Fast());

        // "not a host" normalizes to an address no Uri accepts.
        connections.Configure(new WledSettings(true,
        [
            new WledDevice("bad", "Broken", "not a host"),
            new WledDevice("good", "Desk", fake.Host),
        ]));
        Assert.NotNull(connections.For(fake.Host));
        Assert.Null(connections.For("not a host"));
        await WledTestHelpers.Until(() => { lock (log.Lines) return log.Lines.Any(l => l.Level == LogLevel.Warning && l.Message.Contains("not a valid address")); });

        // The valid device connects and commands run over it.
        await Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        var connection = connections.For(fake.Host);
        await connection!.SendAsync(new JsonObject { ["on"] = true }, default);
        await Until(() => fake.Commands.Count > 0);
    }

    [Fact]
    public async Task LastContactAt_and_ContactChanged_update_on_ws_http_probe_read_send_and_error_status()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(new LogCollector(), http, Fast());
        var contacts = new List<(WledConnection Conn, DateTimeOffset At)>();
        connections.ContactChanged += (conn, at) => { lock (contacts) contacts.Add((conn, at)); };

        connections.Configure(Settings((fake.Host, true)));
        var connection = connections.For(fake.Host)!;

        // First WebSocket state message sets LastContactAt and raises ContactChanged via WledConnections.
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        Assert.NotNull(connection.LastContactAt);
        var afterConnect = connection.LastContactAt!.Value;
        await Until(() => { lock (contacts) return contacts.Count >= 1 && contacts[0].Conn == connection; });

        // External WebSocket state push advances LastContactAt.
        await Task.Delay(25);
        fake.ChangeState(new JsonObject { ["on"] = true, ["bri"] = 180 });
        await Until(() => connection.LastContactAt > afterConnect);
        var afterPush = connection.LastContactAt!.Value;

        // HTTP probe advances LastContactAt when falling back to HTTP.
        await Task.Delay(25);
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await Until(() => connection.State == WledConnectionState.ConnectedHttp);
        await Until(() => connection.LastContactAt > afterPush);
        var afterProbe = connection.LastContactAt!.Value;

        // HTTP read advances LastContactAt.
        await Task.Delay(25);
        _ = await connection.ReadStateAsync(default);
        Assert.True(connection.LastContactAt > afterProbe);
        var afterRead = connection.LastContactAt!.Value;

        // HTTP send 200 advances LastContactAt.
        await Task.Delay(25);
        await connection.SendAsync(new JsonObject { ["on"] = false }, default);
        Assert.True(connection.LastContactAt > afterRead);
        var afterSend = connection.LastContactAt!.Value;

        // HTTP send with error status (400) still counts as contact with the controller.
        await Task.Delay(25);
        fake.HttpPostStatus = System.Net.HttpStatusCode.BadRequest;
        await Assert.ThrowsAsync<HttpRequestException>(() => connection.SendAsync(new JsonObject { ["on"] = true }, default));
        Assert.True(connection.LastContactAt > afterSend);
    }

    [Fact]
    public async Task Sector_reads_of_raw_state_and_info_count_as_contact_also_with_an_error_status()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connection = new WledConnection(http, fake.Host, new LogCollector(), Fast());
        // The WebSocket stays up and quiet, so only the reads below can be a contact.
        await Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        async Task IsContact(Func<Task> read)
        {
            var before = connection.LastContactAt;
            await Task.Delay(25);
            Assert.Equal(before, connection.LastContactAt);
            await read();
            Assert.True(connection.LastContactAt > before);
        }

        await IsContact(() => connection.ReadRawStateAsync(default));
        await IsContact(() => connection.ReadInfoAsync(default));
        fake.InfoStatus = System.Net.HttpStatusCode.InternalServerError;
        await IsContact(() => Assert.ThrowsAsync<HttpRequestException>(() => connection.ReadInfoAsync(default)));
    }

    [Fact]
    public async Task Connection_learns_LedCount_and_MaxSegments_from_ws_info_and_http_probe()
    {
        using var wsFake = new FakeWled
        {
            InitialWsText = """{"state":{"on":true,"bri":100,"seg":[{"id":0,"col":[[255,0,0]],"fx":0,"sx":128,"pal":0}]},"info":{"leds":{"count":332,"maxseg":16}}}""",
        };
        using var http = new HttpClient();
        var wsInfoEvents = 0;
        await using (var conn = new WledConnection(http, wsFake.Host, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Fast()))
        {
            conn.InfoChanged += () => Interlocked.Increment(ref wsInfoEvents);
            await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedWebSocket && conn.LedCount == 332);
            Assert.Equal(332, conn.LedCount);
            Assert.Equal(16, conn.MaxSegments);
            Assert.True(wsInfoEvents >= 1);
        }

        using var httpFake = new FakeWled
        {
            WebSocketEnabled = false,
            InfoJson = """{"name":"HttpStrip","ver":"16.0.1","leds":{"count":144,"maxseg":12}}""",
        };
        await using (var conn = new WledConnection(http, httpFake.Host, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Fast()))
        {
            await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedHttp && conn.LedCount == 144);
            Assert.Equal(144, conn.LedCount);
            Assert.Equal(12, conn.MaxSegments);
        }
    }

    /// <summary>Reads until one read is served from the cache (no HTTP read) with the pushed brightness.</summary>
    static Task UntilCacheServes(WledConnection connection, FakeWled fake, int brightness) =>
        WledTestHelpers.UntilCacheServes(connection, fake, brightness);

    static Task Until(Func<Task<bool>> condition) => WledTestHelpers.UntilAsync(condition);
}

/// <summary>The helpers the WLED tests share (also used by <see cref="WledConnectionsTests"/> and
/// <see cref="WledIntegrationTests"/>): short, real-time limits and waiting for conditions instead of fixed pauses.</summary>
static class WledTestHelpers
{
    /// <summary>Upper limit for an expected condition; only reached when the test fails, so it can be generous for slow CI runners.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition(), "The condition did not come true in time.");
    }

    /// <summary>An async condition poller: runs the condition until it is true or the patience runs out.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(await condition(), "The condition did not come true in time.");
    }

    /// <summary>Dispose with a limit: a hung DisposeAsync fails the test instead of stalling it.</summary>
    public static async Task DisposeWithLimit(IAsyncDisposable disposable)
    {
        var dispose = disposable.DisposeAsync().AsTask();
        Assert.Same(dispose, await Task.WhenAny(dispose, Task.Delay(Patience)));
        await dispose;
    }

    /// <summary>Reads until one read is served from the cache (no HTTP read) with the pushed brightness.</summary>
    public static async Task UntilCacheServes(WledConnection connection, FakeWled fake, int brightness)
    {
        WledState? state = null;
        await UntilAsync(async () =>
        {
            var before = fake.StateReads;
            state = await connection.ReadStateAsync(default);
            return state?.Brightness == brightness && fake.StateReads == before;
        });
        Assert.NotNull(state);
    }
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
