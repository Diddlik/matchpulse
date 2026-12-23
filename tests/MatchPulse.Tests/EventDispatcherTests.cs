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

    static GameEvent Kill(int sequence) => new("kill", "m", sequence, DateTimeOffset.Now, new Dictionary<string, string>());
}
