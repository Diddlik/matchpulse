using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatchPulse.Tests;

// The WLED rules against the kept connections and the fake controller: run them on their own.
[Collection("WLED")]
public sealed class WledIntegrationTests
{
    static WledConnectionOptions Fast() => new()
    {
        InitialBackoff = TimeSpan.FromMilliseconds(50),
        MaxBackoff = TimeSpan.FromMilliseconds(200),
        BackoffJitter = 0,
        StableConnectionTime = TimeSpan.FromMilliseconds(200),
        ConnectTimeout = TimeSpan.FromSeconds(30),
        KeepAliveInterval = TimeSpan.FromSeconds(1),
        KeepAliveTimeout = TimeSpan.FromSeconds(2),
        ResponseTimeout = TimeSpan.FromMilliseconds(300),
        SendTimeout = TimeSpan.FromMilliseconds(500),
        CacheLockout = TimeSpan.FromMilliseconds(100),
    };

    static GameEvent Kill(int sequence) => new("kill", "m", sequence, DateTimeOffset.Now, new Dictionary<string, string>());

    static WledDevice Device(string id, string host) => new(id, id, host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.2)]);

    static WledSettings Settings(params WledDevice[] devices) => new(true, devices);

    /// <summary>Rule commands of the sinks of a config go over the kept connection (WebSocket), after a WebSocket
    /// outage over HTTP; a replay (no connections) stays on plain HTTP.</summary>
    [Fact]
    public async Task Rule_commands_go_over_the_connection_and_fall_back_to_HTTP()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        connections.Configure(Settings(Device("d1", fake.Host)));
        var later = new List<Exception?>();
        var sinks = Program.Sinks(new Config([]) with { Wled = Settings(Device("d1", fake.Host)) }, http, wled: connections);
        var dispatcher = new EventDispatcher(sinks, NullLogger.Instance);

        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);
        dispatcher.Dispatch(Kill(1));
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2); // the flash and, 0.2 s later, its restore
        Assert.All(fake.Commands, c => Assert.Equal("ws", c.Via));

        // The WebSocket dies; HTTP keeps the connection working while it reconnects.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);
        var before = fake.Commands.Count;
        dispatcher.Dispatch(Kill(2));
        await WledTestHelpers.Until(() => fake.Commands.Count >= before + 2);
        Assert.All(fake.Commands.Skip(before), c => Assert.Equal("http", c.Via));
        await dispatcher.CompleteAsync();

        // A replay has no connections: its WLED rules go over plain HTTP.
        fake.Commands.Clear();
        var replay = Program.Sinks(new Config([]) with { Wled = Settings(Device("d1", fake.Host)) }, http);
        foreach (var sink in replay.OfType<WledSink>()) await sink.SendAsync(Kill(3), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2);
        Assert.All(fake.Commands, c => Assert.Equal("http", c.Via));
    }

    /// <summary>Rebuilding the sinks (a settings save) during a flash keeps the connection and the restore.</summary>
    [Fact]
    public async Task Rebuilding_the_sinks_during_a_flash_keeps_the_connection_and_the_restore()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var attempts = fake.WsAttempts;
        var later = new List<Exception?>();
        WledSink Sink() => Program.Sinks(new Config([]) with { Wled = settings }, http, (_, e) => later.Add(e), wled: connections).OfType<WledSink>().Single();

        await Sink().SendAsync(Kill(1), default);
        await Sink().SendAsync(Kill(2), default); // a settings save during the flash: new sinks, same connection
        await WledTestHelpers.Until(() => fake.Commands.Count >= 3); // two flashes and the restore of the newer one
        await WledTestHelpers.Until(() => later.Count >= 1);
        await Task.Delay(100);

        Assert.All(later, Assert.Null); // nothing failed; the replaced flash stays silent
        Assert.Same(connection, connections.For(fake.Host)); // the connection survived the rebuild
        Assert.Equal(attempts, fake.WsAttempts);              // it was never torn down
        Assert.Equal(3, fake.Commands.Count);                 // flash, flash, restore
        Assert.Equal(128, (int?)fake.Commands.Last().Body["bri"]); // the state from before the flash came back
    }

    /// <summary>A device that is off delays no other device and its events are dropped without a catch-up.</summary>
    [Fact]
    public async Task An_off_device_delays_no_other_device_and_is_not_caught_up_after_a_reconnect()
    {
        using var down = new FakeWled();
        using var up = new FakeWled();
        using var http = new HttpClient();
        down.Outage = true; // the device never answers, from the first attempt on
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var settings = Settings(Device("down", down.Host), Device("up", up.Host));
        connections.Configure(settings);
        var connection = connections.For(up.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var downConnection = connections.For(down.Host);
        Assert.NotNull(downConnection);
        await WledTestHelpers.Until(() => downConnection!.State == WledConnectionState.Disconnected);

        var dispatcher = new EventDispatcher(Program.Sinks(new Config([]) with { Wled = settings }, http, wled: connections), NullLogger.Instance);
        dispatcher.Dispatch(Kill(1));
        // The reachable device runs the event while the other one's connection is down.
        await WledTestHelpers.Until(() => up.Commands.Count >= 2);
        await dispatcher.CompleteAsync();

        // The failed events were never caught up, also after the device came back over WebSocket.
        down.Outage = false;
        await WledTestHelpers.Until(() => downConnection.State == WledConnectionState.ConnectedWebSocket);
        await Task.Delay(150);
        Assert.Empty(down.Commands);
    }

    /// <summary>Many events to an unreachable device log one warning, not one per event; every delivery still
    /// reaches the sink's listener.</summary>
    [Fact]
    public async Task Many_events_to_an_unreachable_device_log_one_warning_but_deliver_every_event()
    {
        using var fake = new FakeWled { Outage = true }; // unreachable from the first attempt on
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connections = new WledConnections(log, http, Fast());
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.Disconnected); // fails at once, not after a timeout

        // Each event must reach the sink and fail there; the dispatcher reports every result through Delivered.
        var delivered = new List<Exception?>();
        var dispatcher = new EventDispatcher(Program.Sinks(new Config([]) with { Wled = settings }, http, wled: connections), log);
        dispatcher.Delivered += (_, e) => { lock (delivered) delivered.Add(e); };
        for (var i = 1; i <= 10; i++) dispatcher.Dispatch(Kill(i));
        await dispatcher.CompleteAsync(); // waits for every sink worker to drain its queue

        lock (delivered)
        {
            Assert.Equal(10, delivered.Count); // one delivery result per event
            Assert.All(delivered, e => Assert.IsType<WledUnavailableException>(e));
        }
        var warnings = log.Lines.Count(l => l.Level == LogLevel.Warning);
        Assert.True(warnings <= 1, $"Expected at most one warning, got {warnings}.");
    }

    static JsonObject FlashState() => new()
    {
        ["on"] = true,
        ["bri"] = 255,
        ["seg"] = new JsonArray(new JsonObject { ["id"] = 0, ["col"] = new JsonArray(new JsonArray(0, 255, 0)), ["fx"] = 23 }),
    };

    /// <summary>A restore that failed at the connection is sent once after the reconnect when the device still
    /// shows the flash and no newer command went through.</summary>
    [Fact]
    public async Task A_restore_that_failed_at_the_connection_is_retried_once_after_the_reconnect()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl,
            new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.5)]), (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1); // the flash went over the socket
        fake.State = FlashState();
        fake.Outage = true;
        fake.DropConnections();
        await flash;

        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));
        fake.Outage = false;
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2); // the retry arrived after the reconnect
        await WledTestHelpers.Until(() => later.Count == 2);
        Assert.Null(later.Last());
        Assert.Equal(2, fake.Commands.Count);
        Assert.Equal(128, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>After a newer successful command no old restore is sent after reconnect, and the saved state is cleared.</summary>
    [Fact]
    public async Task No_old_restore_is_sent_after_a_newer_command()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast() with { SendTimeout = TimeSpan.FromSeconds(5) });
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.4),
            new WledRule("r2", "death", "off"),
        ]);
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.State = FlashState();
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));

        // Hold the retry's ReadStateAsync so a newer command succeeds after reconnect before the retry decides.
        var readsBefore = fake.StateReads;
        fake.WebSocketEnabled = false;
        fake.HttpGetDelay = TimeSpan.FromMilliseconds(500);
        fake.Outage = false;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);
        await WledTestHelpers.Until(() => fake.StateReads > readsBefore);
        await sink.RunAsync(device.Rules[1], default); // newer "off" command succeeds while ReadStateAsync is in flight
        await Task.Delay(700);

        Assert.Equal(2, fake.Commands.Count); // flash and "off" only; no old restore
        Assert.Equal(false, (bool?)fake.Commands[1].Body["on"]);

        // slot.Restore was cleared: a subsequent flash reads the device's new state instead of reusing the old one.
        fake.HttpGetDelay = TimeSpan.Zero;
        fake.State = new JsonObject { ["on"] = true, ["bri"] = 77 };
        var readsBeforeSecond = fake.StateReads;
        await sink.RunAsync(device.Rules[0], default);
        Assert.True(fake.StateReads > readsBeforeSecond);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 4);
        Assert.Equal(77, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>When the device no longer shows the flash after reconnect (e.g. rebooted), no restore is sent
    /// and the saved state is cleared.</summary>
    [Fact]
    public async Task No_restore_is_sent_after_reconnect_when_device_state_changed()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.4)]);
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));

        // Device rebooted to a different state (not the flash state).
        fake.State = new JsonObject { ["on"] = true, ["bri"] = 42 };
        fake.Outage = false;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        await Task.Delay(300);

        Assert.Single(fake.Commands); // flash only; no restore

        // slot.Restore was cleared: a subsequent flash reads the new state (42).
        await sink.RunAsync(device.Rules[0], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 3);
        Assert.Equal(42, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>A WebSocket loss within ResponseTimeout after sending the restore counts as failed and triggers
    /// the reconnect retry once.</summary>
    [Fact]
    public async Task A_WebSocket_loss_within_ResponseTimeout_after_restore_retries_after_reconnect()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast() with { ResponseTimeout = TimeSpan.FromMilliseconds(300) });
        var settings = Settings(Device("d1", fake.Host));
        connections.Configure(settings);
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.3)]);
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.State = FlashState();
        fake.SilentAfterState = true; // restore goes out on the dying socket, never gets an answer

        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));
        fake.SilentAfterState = false;
        await WledTestHelpers.Until(() => later.Count >= 2);
        Assert.Null(later.Last());
        Assert.Equal(128, (int?)fake.Commands.Last().Body["bri"]);
        Assert.Equal(3, fake.Commands.Count); // flash, failed WS restore, retried restore
    }

    /// <summary>Removing a device from settings during a flash restores the previous state once over HTTP.</summary>
    [Fact]
    public async Task Removing_a_device_during_a_flash_restores_over_HTTP()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = Device("d1", fake.Host);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl,
            new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.5)]), (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.State = FlashState();
        connections.Configure(new WledSettings(true, [])); // remove device while flash runs

        await WledTestHelpers.Until(() => fake.Commands.Count >= 2);
        Assert.Equal("http", fake.Commands[1].Via);
        Assert.Equal(128, (int?)fake.Commands[1].Body["bri"]);
        await WledTestHelpers.Until(() => later.Count == 1);
        Assert.Null(later[0]);
    }

    /// <summary>A restore that already waits for the reconnect goes over direct HTTP when the device is removed or
    /// WLED is disabled, but only while the controller still shows the flash: one that restarted with another
    /// preset keeps its new light.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Closing_a_waiting_restores_connection_checks_the_light_before_restoring(bool stillFlashing, bool disable)
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        // A long backoff: the connection does not come back by itself, so the restore is still waiting.
        await using var connections = new WledConnections(NullLogger.Instance, http,
            Fast() with { InitialBackoff = TimeSpan.FromSeconds(30), MaxBackoff = TimeSpan.FromSeconds(30) });
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.3)]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.Outage = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException)); // the restore waits now

        fake.State = stillFlashing
            ? FlashState()
            : new JsonObject { ["on"] = true, ["bri"] = 42, ["seg"] = new JsonArray(new JsonObject { ["id"] = 0, ["col"] = new JsonArray(new JsonArray(0, 0, 255)), ["fx"] = 0 }) };
        fake.Outage = false;
        var readsBefore = fake.StateReads;
        connections.Configure(disable ? new WledSettings(false, [device]) : new WledSettings(true, []));

        await WledTestHelpers.Until(() => fake.StateReads > readsBefore);
        await Task.Delay(300);

        if (stillFlashing)
        {
            Assert.Equal(2, fake.Commands.Count);
            Assert.Equal("http", fake.Commands[1].Via);
            Assert.Equal(128, (int?)fake.Commands[1].Body["bri"]);
            Assert.Null(later.Last());
        }
        else
        {
            Assert.Single(fake.Commands); // flash only; the preset after the restart stays
            Assert.Single(later);
        }
    }

    /// <summary>Disposing the manager ends a waiting restore cleanly without hanging or sending anything later.</summary>
    [Fact]
    public async Task Disposing_connections_ends_a_waiting_restore_without_hanging()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.3)]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));

        await WledTestHelpers.DisposeWithLimit(connections);
        fake.Outage = false;
        await Task.Delay(200);
        Assert.Single(fake.Commands); // flash only; nothing sent after Dispose
    }

    /// <summary>A second flash whose send fails during an outage must not overwrite the first flash's checked
    /// restore; once the controller returns still showing the first flash, its old state is restored once.</summary>
    [Fact]
    public async Task A_failed_second_flash_during_an_outage_keeps_the_first_flashs_checked_restore()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.5),
            new WledRule("r2", "death", "flash", "#FF0000", "blink", 0.2),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.State = FlashState();
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.Disconnected);
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));

        await Assert.ThrowsAsync<WledUnavailableException>(() => sink.RunAsync(device.Rules[1], default));

        fake.Outage = false;
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2);
        await WledTestHelpers.Until(() => later.Count == 2);
        Assert.Null(later.Last());
        Assert.Equal(2, fake.Commands.Count);
        Assert.Equal(128, (int?)fake.Commands.Last().Body["bri"]);

        // Wait past the failed second flash's duration too: no extra restore is ever sent.
        await Task.Delay(300);
        Assert.Equal(2, fake.Commands.Count);
    }

    /// <summary>A second flash that fails during an outage must not trigger an unchecked restore after reconnect
    /// when the device state changed in the meantime (e.g. rebooted).</summary>
    [Fact]
    public async Task A_failed_second_flash_during_an_outage_does_not_trigger_an_unchecked_restore_after_reconnect()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.5),
            new WledRule("r2", "death", "flash", "#FF0000", "blink", 0.3),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.Disconnected);

        await Assert.ThrowsAsync<WledUnavailableException>(() => sink.RunAsync(device.Rules[1], default));

        // Controller comes back rebooted to a different state before either flash timer expires.
        fake.State = new JsonObject { ["on"] = true, ["bri"] = 42 };
        fake.Outage = false;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        await Task.Delay(700);

        Assert.Single(fake.Commands); // neither flash restored blindly

        // slot.Restore was cleared: a subsequent flash reads and restores the new state (42).
        await sink.RunAsync(device.Rules[0], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 3);
        Assert.Equal(42, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>When a second flash failed during an outage and a newer command succeeds after reconnect,
    /// the old restore must still be suppressed.</summary>
    [Fact]
    public async Task A_newer_command_after_reconnect_suppresses_restore_after_a_failed_second_flash()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast() with { SendTimeout = TimeSpan.FromSeconds(5) });
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.4),
            new WledRule("r2", "plates_zero", "flash", "#FF0000", "blink", 0.2),
            new WledRule("r3", "death", "off"),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.State = FlashState();
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.Disconnected);
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));

        await Assert.ThrowsAsync<WledUnavailableException>(() => sink.RunAsync(device.Rules[1], default));

        // Hold the retry's ReadStateAsync so the newer "off" command succeeds before the retry decides.
        var readsBefore = fake.StateReads;
        fake.WebSocketEnabled = false;
        fake.HttpGetDelay = TimeSpan.FromMilliseconds(500);
        fake.Outage = false;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);
        await WledTestHelpers.Until(() => fake.StateReads > readsBefore);
        await sink.RunAsync(device.Rules[2], default);
        await Task.Delay(700);

        Assert.Equal(2, fake.Commands.Count); // flash and "off" only; no old restore
        Assert.Equal(false, (bool?)fake.Commands[1].Body["on"]);
    }

    /// <summary>When the WebSocket drops and falls back directly to HTTP with a different light state (never
    /// reporting Disconnected), no restore is sent and the saved state is cleared.</summary>
    [Fact]
    public async Task No_restore_is_sent_after_WebSocket_fallback_to_HTTP_when_device_state_changed()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.6)]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        var states = new List<WledConnectionState>();
        connection!.StateChanged += s => { lock (states) states.Add(s); };
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        var readsBefore = fake.StateReads;

        // WebSocket drops directly to HTTP with a different light state before the flash timer expires.
        fake.WebSocketEnabled = false;
        fake.State = new JsonObject { ["on"] = true, ["bri"] = 42 };
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);

        await WledTestHelpers.Until(() => fake.StateReads > readsBefore);
        await Task.Delay(200);

        lock (states) Assert.DoesNotContain(WledConnectionState.Disconnected, states);
        Assert.Single(fake.Commands); // flash only; no restore sent

        // slot.Restore was cleared: a subsequent flash reads and restores the new state (42).
        await sink.RunAsync(device.Rules[0], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 3);
        Assert.Equal(42, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>When the WebSocket drops and falls back directly to HTTP while the controller still shows the
    /// flash (never reporting Disconnected), the saved state is restored once over HTTP.</summary>
    [Fact]
    public async Task A_restore_after_WebSocket_fallback_to_HTTP_is_sent_once_when_device_still_shows_the_flash()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.6)]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        var states = new List<WledConnectionState>();
        connection!.StateChanged += s => { lock (states) states.Add(s); };
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);

        // WebSocket drops directly to HTTP while the controller still shows the flash state.
        fake.State = FlashState();
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);

        await WledTestHelpers.Until(() => fake.Commands.Count >= 2 && later.Count >= 1);
        await Task.Delay(200);

        lock (states) Assert.DoesNotContain(WledConnectionState.Disconnected, states);
        Assert.Equal(2, fake.Commands.Count);
        Assert.Equal("http", fake.Commands[1].Via);
        Assert.Equal(128, (int?)fake.Commands[1].Body["bri"]);
        Assert.Null(Assert.Single(later));
    }

    /// <summary>When the WebSocket drops and falls back directly to HTTP and a newer command succeeds before
    /// the flash timer expires, no old restore is sent.</summary>
    [Fact]
    public async Task No_restore_is_sent_after_WebSocket_fallback_to_HTTP_when_a_newer_command_succeeded()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.6),
            new WledRule("r2", "death", "off"),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        var states = new List<WledConnectionState>();
        connection!.StateChanged += s => { lock (states) states.Add(s); };
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);

        // WebSocket drops directly to HTTP while the controller still shows the flash state.
        fake.State = FlashState();
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);

        await sink.RunAsync(device.Rules[1], default);
        await Task.Delay(800);

        lock (states) Assert.DoesNotContain(WledConnectionState.Disconnected, states);
        Assert.Equal(2, fake.Commands.Count); // flash and "off" only; no old restore
        Assert.Equal(false, (bool?)fake.Commands[1].Body["on"]);
    }

    /// <summary>When the WebSocket drops directly to HTTP and the retry restore queues behind a delayed "off"
    /// command on the send gate, the restore must re-check validity once serialized and skip sending.</summary>
    [Fact]
    public async Task No_restore_is_sent_after_WebSocket_fallback_to_HTTP_when_restore_waits_behind_a_delayed_off()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast() with { SendTimeout = TimeSpan.FromSeconds(5) });
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.5),
            new WledRule("r2", "death", "off"),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        var states = new List<WledConnectionState>();
        connection!.StateChanged += s => { lock (states) states.Add(s); };
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);

        // WebSocket drops directly to HTTP while the controller still shows the flash state.
        fake.State = FlashState();
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedHttp);

        var readsBefore = fake.StateReads;
        fake.HttpPostDelay = TimeSpan.FromMilliseconds(1200);
        var off = sink.RunAsync(device.Rules[1], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2); // "off" reached FakeWled and holds _sendGate
        await WledTestHelpers.Until(() => fake.StateReads > readsBefore); // retry read FlashState()
        Assert.False(off.IsCompleted);
        await Task.Delay(100); // let the retry restore queue behind "off" on _sendGate
        Assert.False(off.IsCompleted);

        await off;
        await Task.Delay(250);

        lock (states) Assert.DoesNotContain(WledConnectionState.Disconnected, states);
        Assert.Equal(2, fake.Commands.Count); // flash and "off" only; no old restore
        Assert.Equal(false, (bool?)fake.Commands[1].Body["on"]);
        Assert.Empty(later);

        // slot.Restore was cleared: a subsequent flash reads the device's new state instead of reusing the old one.
        fake.HttpPostDelay = TimeSpan.Zero;
        fake.State = new JsonObject { ["on"] = true, ["bri"] = 77 };
        await sink.RunAsync(device.Rules[0], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 4);
        Assert.Equal(77, (int?)fake.Commands.Last().Body["bri"]);
    }

    /// <summary>When a normal restore queues behind a delayed "off" command on the send gate, the restore must
    /// re-check validity once serialized and skip sending.</summary>
    [Fact]
    public async Task No_restore_is_sent_when_normal_restore_waits_behind_a_delayed_off()
    {
        using var fake = new FakeWled { WebSocketEnabled = false };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast() with { SendTimeout = TimeSpan.FromSeconds(5) });
        var device = new WledDevice("d1", "d1", fake.Host,
        [
            new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 0.4),
            new WledRule("r2", "death", "off"),
        ]);
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host);
        Assert.NotNull(connection);
        await WledTestHelpers.Until(() => connection!.State == WledConnectionState.ConnectedHttp);

        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);

        fake.HttpPostDelay = TimeSpan.FromMilliseconds(1000);
        var off = sink.RunAsync(device.Rules[1], default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2);
        await Task.Delay(600); // past the 0.4s flash timer so the restore queues behind "off" on _sendGate
        Assert.False(off.IsCompleted);

        await off;
        await Task.Delay(250);

        Assert.Equal(2, fake.Commands.Count); // flash and "off" only; no old restore
        Assert.Equal(false, (bool?)fake.Commands[1].Body["on"]);
        Assert.Empty(later);
    }

    // ---------- The steady light over the kept connections ----------

    static JsonObject WarmState() => (JsonObject)JsonNode.Parse(
        """{"on":true,"bri":80,"seg":[{"id":0,"start":0,"stop":30,"col":[[255,160,40]],"fx":9,"sx":128,"pal":0}]}""")!;

    static WledDevice SteadyDevice(string host, string mode, params WledRule[] rules) => new("d1", "d1", host, rules,
        new SteadyLightSettings { Mode = mode, Sectors = mode == "sectors" ? [new("health", "health", 1, 10)] : [] });

    static GameEvent MatchStarted() => new("match_started", "m", 1, DateTimeOffset.Now, new Dictionary<string, string> { ["game"] = "redsec" });

    static int CountOf(FakeWled fake) { lock (fake.Commands) return fake.Commands.Count; }

    static async Task<(WledConnections Connections, WledConnection Connection)> Connect(FakeWled fake, HttpClient http, WledDevice device)
    {
        var connections = new WledConnections(NullLogger.Instance, http, Fast());
        connections.Configure(Settings(device));
        var connection = connections.For(fake.Host)!;
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.ConnectedWebSocket);
        return (connections, connection);
    }

    /// <summary>Removing the device or switching WLED off during a Match closes the connection before the replaced sink
    /// hands the lights back: they still come back, over direct HTTP.</summary>
    [Theory]
    [InlineData("spectrum", false)]
    [InlineData("spectrum", true)]
    [InlineData("sectors", false)]
    [InlineData("sectors", true)]
    public async Task Removing_a_device_during_a_Match_brings_the_lights_back_over_HTTP(string mode, bool disable)
    {
        using var fake = new FakeWled { State = WarmState() };
        using var http = new HttpClient();
        var device = SteadyDevice(fake.Host, mode);
        var (connections, _) = await Connect(fake, http, device);
        await using var _c = connections;
        var dispatcher = new EventDispatcher(Program.Sinks(new Config([]) with { Wled = Settings(device) }, http, wled: connections), NullLogger.Instance);

        dispatcher.Dispatch(MatchStarted());
        dispatcher.DispatchState(new PlayerState("m", 2, "full", false));
        // The colour of full health: #22C55E.
        await WledTestHelpers.Until(() => { lock (fake.Commands) return fake.Commands.Any(c => c.Body.ToJsonString().Contains("[34,197,94]")); });
        await WledTestHelpers.Until(() => CountOf(fake) >= (mode == "sectors" ? 3 : 1)); // the layout and its two segments
        var before = CountOf(fake);

        var after = disable ? new WledSettings(false, [device]) : new WledSettings(true, []);
        connections.Configure(after); // like the tray app: the connections first, then the sinks
        dispatcher.ReplaceSinks(Program.Sinks(new Config([]) with { Wled = after }, http, wled: connections));
        await dispatcher.CompleteAsync();

        var back = fake.Commands.Skip(before).ToList();
        Assert.All(back, c => Assert.Equal("http", c.Via));
        Assert.Equal((80, "[255,160,40]"), ((int)back[0].Body["bri"]!, back[0].Body["seg"]![0]!["col"]![0]!.ToJsonString()));
        Assert.Equal(mode == "sectors" ? 3 : 1, back.Count); // the lights, and in the sectors mode the two segments removed
        Assert.All(back.Skip(1), c => Assert.Equal(0, (int?)c.Body["seg"]!["stop"]));
    }

    /// <summary>A sector preview outside a Match is removed at its end, also when the device was removed meanwhile.</summary>
    [Fact]
    public async Task Removing_a_device_during_a_sector_preview_still_removes_the_temporary_segment()
    {
        using var fake = new FakeWled { State = WarmState() };
        using var http = new HttpClient();
        var device = SteadyDevice(fake.Host, "sectors", new WledRule("r1", "kill", "flash", "#00FF00", "solid", 0.3, Target: "health"));
        var (connections, connection) = await Connect(fake, http, device);
        await using var _c = connections;
        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(Kill(1), default);
        connections.Configure(new WledSettings(true, []));
        await WledTestHelpers.Until(() => later.Count == 1);

        Assert.Null(later[0]);
        Assert.Equal(2, CountOf(fake));
        Assert.Equal(("http", 1, 0), (fake.Commands[1].Via, (int)fake.Commands[1].Body["seg"]!["id"]!, (int)fake.Commands[1].Body["seg"]!["stop"]!));
    }

    /// <summary>The controller is gone when a flash of the Match ends: after the reconnect it shows the steady colour that
    /// is valid by then, not the one from the flash, and the end of the Match still brings the first lights back.</summary>
    [Fact]
    public async Task An_outage_during_a_flash_of_the_Match_ends_with_the_current_steady_colour()
    {
        using var fake = new FakeWled { State = WarmState() };
        using var http = new HttpClient();
        var device = SteadyDevice(fake.Host, "spectrum", new WledRule("r1", "kill", "flash", "#0000FF", "strobe", 0.5));
        var (connections, connection) = await Connect(fake, http, device);
        await using var _c = connections;
        var later = new List<Exception?>();
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        await sink.SendAsync(MatchStarted(), default);
        await WledSoundTests.Show(sink, 2, "full");
        await sink.SendAsync(Kill(2), default);
        await WledTestHelpers.Until(() => CountOf(fake) == 2);
        fake.Outage = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connection.State == WledConnectionState.Disconnected);
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException)); // the end of the flash did not arrive
        await Assert.ThrowsAsync<WledUnavailableException>(() => WledSoundTests.Show(sink, 0, "critical"));
        fake.Outage = false;

        await WledTestHelpers.Until(() => CountOf(fake) == 3);
        Assert.Equal("[122,16,16]", fake.Commands[2].Body["seg"]![0]!["col"]![0]!.ToJsonString());
        await sink.SendAsync(new GameEvent("match_ended", "m", 3, DateTimeOffset.Now, new Dictionary<string, string>()), default);
        await WledTestHelpers.Until(() => CountOf(fake) == 4);
        await Task.Delay(200);
        Assert.Equal(4, CountOf(fake)); // restored once
        Assert.Equal((80, "[255,160,40]"), ((int)fake.Commands[3].Body["bri"]!, fake.Commands[3].Body["seg"]![0]!["col"]![0]!.ToJsonString()));
    }

    /// <summary>Player states to an unreachable controller do not flood the log either, but every failure is reported.</summary>
    [Fact]
    public async Task Many_Player_states_to_an_unreachable_device_log_one_warning()
    {
        using var fake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        var log = new LogCollector();
        await using var connections = new WledConnections(log, http, Fast());
        var settings = Settings(SteadyDevice(fake.Host, "spectrum"));
        connections.Configure(settings);
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.Disconnected);
        var failures = 0;
        var dispatcher = new EventDispatcher(Program.Sinks(new Config([]) with { Wled = settings }, http, wled: connections), log);
        dispatcher.Delivered += (_, e) => { if (e is WledUnavailableException) Interlocked.Increment(ref failures); };

        for (var i = 0; i < 10; i++) dispatcher.DispatchState(new PlayerState("m", i % 3, "full", false));
        await dispatcher.CompleteAsync();

        Assert.Equal(10, failures);
        lock (log.Lines) Assert.InRange(log.Lines.Count(l => l.Level == LogLevel.Warning), 0, 1);
    }
}

public class EventDispatcherTests
{
    sealed class Recorder : IEventSink
    {
        public readonly List<int> Received = [];

        public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken); // slow enough that events are still queued when the sinks are replaced
            lock (Received) Received.Add(gameEvent.Sequence);
        }
    }

    [Fact]
    public async Task Replacing_the_Event_Sinks_drops_no_Game_Event()
    {
        var before = new Recorder();
        var after = new Recorder();
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        for (var i = 1; i <= 5; i++) dispatcher.Dispatch(Kill(i));
        dispatcher.ReplaceSinks([after]);
        for (var i = 6; i <= 8; i++) dispatcher.Dispatch(Kill(i));
        await dispatcher.CompleteAsync();

        Assert.Equal([1, 2, 3, 4, 5], before.Received);
        Assert.Equal([6, 7, 8], after.Received);
    }

    // The Player State travels in the same queue as the Game Events, but only to sinks that ask for it.
    sealed class StateRecorder : IEventSink, IPlayerStateSink
    {
        public readonly List<string> Received = [];

        public async Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            lock (Received) Received.Add($"event {gameEvent.Sequence}");
        }

        public async Task SendStateAsync(PlayerState state, CancellationToken cancellationToken)
        {
            await Task.Delay(20, cancellationToken);
            lock (Received) Received.Add(Line(state));
        }
    }

    sealed class PlainRecorder : IEventSink
    {
        public readonly List<int> Sequences = [];

        public Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            lock (Sequences) Sequences.Add(gameEvent.Sequence);
            return Task.CompletedTask;
        }
    }

    // Fails on the death, the state a light sink must not show: later states and events must still arrive.
    sealed class FailingStateSink : IEventSink, IPlayerStateSink
    {
        public readonly List<string> Received = [];

        public Task SendAsync(GameEvent gameEvent, CancellationToken cancellationToken)
        {
            lock (Received) Received.Add($"event {gameEvent.Sequence}");
            return Task.CompletedTask;
        }

        public Task SendStateAsync(PlayerState state, CancellationToken cancellationToken)
        {
            if (state.Dead) throw new InvalidOperationException("no light for a dead Player");
            lock (Received) Received.Add(Line(state));
            return Task.CompletedTask;
        }
    }

    static string Line(PlayerState state) => $"state {state.Plates?.ToString() ?? "-"} {state.Health ?? "-"} dead {state.Dead}";

    [Fact]
    public async Task States_and_events_reach_a_state_sink_in_the_order_they_were_set()
    {
        var sink = new StateRecorder();
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.DispatchState(State(1, "full", false));
        dispatcher.Dispatch(Kill(1));
        dispatcher.DispatchState(State(0, "middle", false));
        dispatcher.Dispatch(Kill(2));
        await dispatcher.CompleteAsync();

        Assert.Equal([Line(State(1, "full", false)), "event 1", Line(State(0, "middle", false)), "event 2"], sink.Received);
    }

    [Fact]
    public async Task A_sink_without_the_state_interface_gets_the_events_only()
    {
        var plain = new PlainRecorder();
        var stateful = new StateRecorder();
        var dispatcher = new EventDispatcher([plain, stateful], NullLogger.Instance);

        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.Dispatch(Kill(1));
        await dispatcher.CompleteAsync();

        Assert.Equal([1], plain.Sequences); // the plain sink has no way to take a state at all
        Assert.Equal([Line(State(2, "full", false)), "event 1"], stateful.Received);
    }

    [Fact]
    public async Task A_sink_taking_over_during_a_Match_gets_the_current_state_first()
    {
        var dispatcher = new EventDispatcher([new StateRecorder()], NullLogger.Instance);
        dispatcher.DispatchState(State(2, "full", false));
        var after = new StateRecorder();
        dispatcher.ReplaceSinks([after]);
        dispatcher.Dispatch(Kill(6));
        await dispatcher.CompleteAsync();

        // The state it was told on taking over comes before the event set afterwards.
        Assert.Equal([Line(State(2, "full", false)), "event 6"], after.Received);
    }

    [Fact]
    public async Task After_match_ended_a_new_sink_gets_no_old_state()
    {
        var dispatcher = new EventDispatcher([new StateRecorder()], NullLogger.Instance);
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.Dispatch(new GameEvent("match_ended", "m", 2, DateTimeOffset.Now, new Dictionary<string, string>()));
        var after = new StateRecorder();
        dispatcher.ReplaceSinks([after]);
        dispatcher.Dispatch(Kill(3));
        await dispatcher.CompleteAsync();

        Assert.Equal(["event 3"], after.Received);
    }

    [Fact]
    public async Task A_failing_state_is_reported_once_and_blocks_no_later_delivery()
    {
        var sink = new FailingStateSink();
        var failures = new List<Exception?>();
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);
        dispatcher.Delivered += (_, error) => failures.Add(error);

        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.DispatchState(State(0, "middle", true));
        dispatcher.DispatchState(State(0, "middle", false));
        dispatcher.Dispatch(Kill(1));
        await dispatcher.CompleteAsync();

        Assert.Equal([Line(State(2, "full", false)), Line(State(0, "middle", false)), "event 1"], sink.Received);
        // The failed state is reported once; the two successful states report nothing, only the event does (as always).
        Assert.Single(failures.Where(f => f is not null));
        Assert.Equal(1, failures.Count(f => f is null));
    }

    // ---------- WLED lights across a replacement of the Event Sinks ----------

    /// <summary>A WLED sink of a settings change: the controller answers, every POST is recorded. Sinks that take over
    /// can share the controller, so one test can watch all of them.</summary>
    static (WledSink Sink, WledSoundTests.Controller Controller) WledLight(string host, string mode = "spectrum", WledSoundTests.Controller? controller = null)
    {
        controller ??= new WledSoundTests.Controller(host);
        return (new WledSink(new HttpClient(controller), new WledDevice("d1", "Desk", host, [], new SteadyLightSettings { Mode = mode })), controller);
    }

    static GameEvent RedsecMatch(string type) => new(type, "m", 2, DateTimeOffset.Now, new Dictionary<string, string> { ["game"] = "redsec" });

    [Fact]
    public async Task A_WLED_sink_that_is_replaced_without_a_successor_returns_the_lights()
    {
        var host = WledSoundTests.NewHost();
        var (sink, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([]); // the plugin goes off
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_WLED_sink_keeps_the_lights_when_another_sink_serves_the_same_controller()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var (after, _) = WledLight(host, controller: controller);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after]);
        await dispatcher.CompleteAsync();

        // The sink that takes over is told the state and shows it again; the light is not brought back in between.
        Assert.Equal([("[34,197,94]", 255, 0), ("[34,197,94]", 255, 0)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Turning_the_steady_light_off_returns_the_lights()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([WledLight(host, "off").Sink]); // the same device, the steady light off
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_device_that_moved_to_another_address_returns_the_lights_of_the_old_one()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([WledLight(WledSoundTests.NewHost()).Sink]); // the device now has another address
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), ("[255,160,40]", 80, 9)], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task A_settings_change_that_keeps_the_steady_light_brings_the_lights_back_not()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var (after, _) = WledLight(host, controller: controller);
        var dispatcher = new EventDispatcher([before, new PlainRecorder()], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after, new PlainRecorder()]); // a changed Kill Marker colour, say
        await dispatcher.CompleteAsync();

        Assert.DoesNotContain(Warm, controller.Posted.Select(Light));
    }

    // ---------- The Hue steady light across a replacement of the Event Sinks ----------

    /// <summary>A Hue sink of a settings change: the bridge answers, every command is recorded. Sinks that take over can
    /// share the bridge, so one test can watch all of them.</summary>
    static (HueSink Sink, HueTests.FakeBridge Bridge) HueLight(string host, string mode = "spectrum", HueTests.FakeBridge? bridge = null)
    {
        bridge ??= new HueTests.FakeBridge(host);
        return (new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", host, "key", [], new SteadyLightSettings { Mode = mode })), bridge);
    }

    [Fact]
    public async Task A_Hue_sink_that_is_replaced_without_a_successor_returns_the_lights()
    {
        var host = HueTests.NewHost();
        var (sink, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([sink], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([]); // the plugin goes off
        await dispatcher.CompleteAsync();

        Assert.Contains(HueSteady("#22C55E"), bridge.Put.Select(p => HueSent(p)));
        Assert.Equal(["lights/1/state", "lights/2/state", "lights/3/state"], bridge.Put.Skip(1).Select(p => p.Path));
    }

    [Fact]
    public async Task A_Hue_sink_keeps_the_lights_when_another_sink_serves_the_same_bridge()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var (after, _) = HueLight(host, bridge: bridge);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([after]);
        await dispatcher.CompleteAsync();

        // The sink that takes over is told the state and shows it again; the lights are not brought back in between.
        Assert.Equal(2, bridge.Put.Count);
        Assert.All(bridge.Put, p => Assert.Equal("groups/0/action", p.Path));
        Assert.Equal(HueSteady("#22C55E"), HueSent(bridge.Put[0]));
        Assert.Equal(HueSent(bridge.Put[0]), HueSent(bridge.Put[1]));
    }

    [Fact]
    public async Task Turning_the_Hue_steady_light_off_returns_the_lights()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([HueLight(host, "off").Sink]); // the same bridge, the steady light off
        await dispatcher.CompleteAsync();

        Assert.Equal([HueSteady("#22C55E"), HueBring("1"), HueBring("2"), HueBring("3")], bridge.Put.Select(HueSent));
    }

    [Fact]
    public async Task A_bridge_that_moved_to_another_address_returns_the_lights_of_the_old_one()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.ReplaceSinks([HueLight(HueTests.NewHost()).Sink]); // the bridge now has another address
        await dispatcher.CompleteAsync();

        Assert.Equal([HueSteady("#22C55E"), HueBring("1"), HueBring("2"), HueBring("3")], bridge.Put.Select(HueSent));
    }

    [Fact]
    public async Task Replacing_a_WLED_sink_after_withdrawal_sends_no_extra_write()
    {
        var host = WledSoundTests.NewHost();
        var (before, controller) = WledLight(host);
        var (after, _) = WledLight(host, controller: controller);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.DispatchState(new PlayerState("m", null, null, false));
        dispatcher.ReplaceSinks([after]);
        dispatcher.DispatchState(State(1, "middle", false));
        dispatcher.Dispatch(RedsecMatch("match_ended"));
        await dispatcher.CompleteAsync();

        Assert.Equal([("[34,197,94]", 255, 0), Warm, ("[179,143,0]", 255, 0), Warm], controller.Posted.Select(Light));
    }

    [Fact]
    public async Task Replacing_a_Hue_sink_after_withdrawal_sends_no_extra_write()
    {
        var host = HueTests.NewHost();
        var (before, bridge) = HueLight(host);
        var (after, _) = HueLight(host, bridge: bridge);
        var dispatcher = new EventDispatcher([before], NullLogger.Instance);

        dispatcher.Dispatch(RedsecMatch("match_started"));
        dispatcher.DispatchState(State(2, "full", false));
        dispatcher.DispatchState(new PlayerState("m", null, null, false));
        dispatcher.ReplaceSinks([after]);
        dispatcher.DispatchState(State(1, "middle", false));
        dispatcher.Dispatch(RedsecMatch("match_ended"));
        await dispatcher.CompleteAsync();

        Assert.Equal(
            [HueSteady("#22C55E"), HueBring("1"), HueBring("2"), HueBring("3"),
             HueSteady("#B38F00"), HueBring("1"), HueBring("2"), HueBring("3")],
            bridge.Put.Select(HueSent));
    }

    /// <summary>The command the steady light shows a colour with, as the sink sends it.</summary>
    static string HueSteady(string hex) => $"groups/0/action {HueSink.Colour(hex, "solid", 255).ToJsonString()}";

    /// <summary>The command that brings a light back the way the test bridge had it.</summary>
    static string HueBring(string id) => $"lights/{id}/state " + (id switch
    {
        "1" => """{"transitiontime":0,"alert":"none","on":true,"bri":120,"ct":366}""",
        "2" => """{"transitiontime":0,"alert":"none","on":false,"bri":254,"xy":[0.3,0.3]}""",
        _ => """{"transitiontime":0,"alert":"none","on":true,"bri":1,"xy":[0.5,0.5]}""",
    });

    static string HueSent((string Path, JsonNode Body) put) => $"{put.Path} {put.Body.ToJsonString()}";

    static (string Col, int Bri, int Fx) Light(JsonNode post) =>
        (post["seg"]![0]!["col"]![0]!.ToJsonString(), (int)post["bri"]!, (int)post["seg"]![0]!["fx"]!);

    /// <summary>The warm white the test controller starts with.</summary>
    static readonly (string Col, int Bri, int Fx) Warm = ("[255,160,40]", 80, 9);

    static PlayerState State(int? plates, string health, bool dead) => new("m", plates, health, dead);

    static GameEvent Kill(int sequence) => new("kill", "m", sequence, DateTimeOffset.Now, new Dictionary<string, string>());
}
