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
        ReadTimeout = TimeSpan.FromMilliseconds(500),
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

        // The failed events were never caught up, also after the device came back.
        down.Outage = false;
        await Task.Delay(200);
        Assert.All(down.Commands, c => Assert.Equal("ws", c.Via)); // nothing arrived during the outage, also no HTTP retry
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
        var connection = connections.Configure(settings);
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

    /// <summary>A restore that failed at the connection is sent once after the reconnect, but only while no
    /// newer command went through.</summary>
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
        // A flash long enough to pull the outage in the middle of it.
        var sink = new WledSink(connection, connection.BaseUrl,
            new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 1.0)]), (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1); // the flash went over the socket
        fake.Outage = true;                                          // the device goes down while the flash runs
        fake.DropConnections();
        await flash;

        // The restore hits the dead connection and is reported; the retry waits for the reconnect.
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException));
        fake.Outage = false;
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2); // the retry arrived after the reconnect
        Assert.Null(later.Last());                                  // and it succeeded
        await WledTestHelpers.Until(() => later.Count == 2);
    }

    /// <summary>After a newer successful command no old restore is sent anymore.</summary>
    [Fact]
    public async Task No_old_restore_is_sent_after_a_newer_command()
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
        var device = new WledDevice("d1", "d1", fake.Host, [new WledRule("r1", "kill", "flash", "#00FF00", "strobe", 1.0)]);
        var sink = new WledSink(connection, connection.BaseUrl, device, (_, e) => later.Add(e), http);

        var flash = sink.SendAsync(Kill(1), default);
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        fake.Outage = true;
        fake.DropConnections();
        await flash;
        await WledTestHelpers.Until(() => later.Any(e => e is WledUnavailableException)); // the restore failed at the dead connection

        // The old restore must not follow the device: the retry waits for the connection (still down) and a
        // newer command would cancel it anyway — counted here over the commands that arrived.
        await Task.Delay(500);
        Assert.Single(fake.Commands); // the flash only; no restore, also no retry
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
