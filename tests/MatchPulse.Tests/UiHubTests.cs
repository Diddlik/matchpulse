using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatchPulse.Tests;

// The WLED plugin's status from the kept connections: run them on their own, like the other WLED tests.
[Collection("WLED")]
public sealed class WledHubTests : IDisposable
{
    readonly string _data = Path.Combine(Path.GetTempPath(), "mp-wledhub-" + Guid.NewGuid().ToString("N"));
    readonly List<(string Type, JsonNode? Payload)> _posted = [];
    Config _config = new([]);
    readonly UiHub _hub;

    public WledHubTests()
    {
        _hub = new UiHub(() => _config, c => _config = c, c => [], _data);
        _hub.Post += (type, payload) => { lock (_posted) _posted.Add((type, payload)); };
    }

    public void Dispose()
    {
        if (Directory.Exists(_data)) Directory.Delete(_data, true);
    }

    static WledSettings Settings(params WledDevice[] devices) => new(true, devices);

    static string? DeviceStatus(UiHub hub, string id)
    {
        var wled = hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!;
        return (string?)wled["devices"]!.AsArray().First(d => (string?)d!["id"] == id)!["status"];
    }

    static string? PluginStatus(UiHub hub) =>
        (string?)hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!["status"];

    static WledConnectionOptions Fast() => new()
    {
        InitialBackoff = TimeSpan.FromMilliseconds(50), MaxBackoff = TimeSpan.FromMilliseconds(200), BackoffJitter = 0,
        StableConnectionTime = TimeSpan.FromMilliseconds(200), ConnectTimeout = TimeSpan.FromSeconds(30),
        KeepAliveInterval = TimeSpan.FromSeconds(1), KeepAliveTimeout = TimeSpan.FromSeconds(2),
        ResponseTimeout = TimeSpan.FromMilliseconds(300), SendTimeout = TimeSpan.FromMilliseconds(500),
    };

    [Fact]
    public async Task Attaching_Wled_before_config_is_loaded_does_not_throw()
    {
        Config? config = null;
        var hub = new UiHub(() => config!, c => config = c, c => [], _data);
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());

        hub.Wled = connections;

        config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        connections.Configure(config.Wled);

        await WledTestHelpers.Until(() => DeviceStatus(hub, "d1") == "connected");
    }

    [Fact]
    public async Task The_connection_state_reports_connected_and_error_and_only_real_changes()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        // The window's list of plugins only shows the devices the settings have.
        var devices = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!["devices"]!;
        Assert.Single(devices.AsArray());

        // Connecting changes nothing; the first WebSocket state reports "connected".
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");
        await WledTestHelpers.Until(() => PluginStatus(_hub) == "connected");
        int statusesBeforeSwitch;
        lock (_posted) statusesBeforeSwitch = _posted.Count(p => p.Type == "pluginStatus");

        // Switching WebSocket -> HTTP -> WebSocket sends no extra pluginStatus messages.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedHttp);
        fake.WebSocketEnabled = true;
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        lock (_posted) Assert.Equal(statusesBeforeSwitch, _posted.Count(p => p.Type == "pluginStatus"));

        // Down: the WebSocket attempts drop without an answer until the connection counts it disconnected.
        fake.Outage = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "error");
        Assert.Equal("error", PluginStatus(_hub));

        // Back up: the connection reports "connected" on its own, the device and the plugin follow.
        fake.Outage = false;
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");
        Assert.Equal("connected", PluginStatus(_hub));
    }

    [Fact]
    public async Task Two_devices_of_the_same_address_share_one_status()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with { Wled = Settings(
            new WledDevice("d1", "Desk", fake.Host),
            new WledDevice("d2", "Living", $"http://{fake.Host.ToUpperInvariant()}/")) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected" && DeviceStatus(_hub, "d2") == "connected");
        Assert.Same(connections.For(fake.Host), connections.For($"HTTP://{fake.Host.ToUpperInvariant()}/"));
    }

    [Fact]
    public async Task Configure_syncs_new_changed_and_removed_devices()
    {
        using var up = new FakeWled();
        using var down = new FakeWled { Outage = true };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", up.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");

        // Adding a second device on the already-connected host immediately sets it connected.
        _config = new Config([]) with { Wled = Settings(
            new WledDevice("d1", "Desk", up.Host),
            new WledDevice("d2", "Shelf", up.Host)) };
        connections.Configure(_config.Wled);
        Assert.Equal("connected", DeviceStatus(_hub, "d2"));

        // Changing d2's host to an unreachable controller transitions it to error.
        _config = new Config([]) with { Wled = Settings(
            new WledDevice("d1", "Desk", up.Host),
            new WledDevice("d2", "Shelf", down.Host)) };
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d2") == "error");
        Assert.Equal("error", PluginStatus(_hub));

        // Removing the unreachable device brings the plugin back to connected.
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", up.Host)) };
        connections.Configure(_config.Wled);
        Assert.Equal("connected", PluginStatus(_hub));
    }

    [Fact]
    public async Task Rule_failed_stays_visible_across_WebSocket_HTTP_transitions_and_Configure()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host);
        _config = new Config([]) with { Wled = Settings(device) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");

        var conn = connections.For(fake.Host)!;
        var sink = new WledSink(conn, conn.BaseUrl, device);
        _hub.Delivered(sink, new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));

        // Transition WebSocket -> HTTP -> WebSocket: ruleFailed stays intact with its error message.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedHttp);
        fake.WebSocketEnabled = true;
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedWebSocket);
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));

        // Re-configuring with the same host also keeps ruleFailed.
        connections.Configure(_config.Wled);
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));
        var err = (string?)_hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!["devices"]![0]!["lastError"];
        Assert.Contains("400 Bad Request", err);
    }

    static WledSink Device() => new(new WledHttpClient(new HttpClient(), "wled.local"),
        "http://wled.local/json", new WledDevice("d1", "Desk", "wled.local"));

    [Fact]
    public void A_rule_that_failed_is_not_a_connection_failure()
    {
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", "wled.local")) };
        _hub.Delivered(Device(), new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));
    }

    [Fact]
    public void A_sector_that_does_not_fit_the_strip_is_a_failed_rule_not_a_connection_failure()
    {
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", "wled.local")) };
        _hub.Delivered(Device(), new InvalidDataException("The WLED sector 'p2' reaches LED 30, but the controller has 20."));
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));
    }

    [Fact]
    public async Task A_command_the_connection_overtook_is_no_error_while_the_connection_is_up()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host);
        _config = new Config([]) with { Wled = Settings(device) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");

        var problems = new List<string>();
        _hub.Problem += (key, _) => problems.Add(key);
        var conn = connections.For(fake.Host)!;
        var sink = new WledSink(conn, conn.BaseUrl, device);

        // Overtaken command throws WledUnavailableException while connected: stays "connected", no problem raised.
        _hub.Delivered(sink, new WledUnavailableException(fake.Host));
        Assert.Equal("connected", DeviceStatus(_hub, "d1"));
        Assert.Empty(problems);

        // Same when already ruleFailed: stays "ruleFailed".
        _hub.Delivered(sink, new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));
        _hub.Delivered(sink, new WledUnavailableException(fake.Host));
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));

        // Without a manager (replay mode, plain HTTP): "not reachable" yields "error".
        _hub.Wled = null;
        _hub.Delivered(sink, new WledUnavailableException(fake.Host));
        Assert.Equal("error", DeviceStatus(_hub, "d1"));
    }

    [Fact]
    public async Task Background_WLED_disconnect_flapping_does_not_raise_a_tray_problem()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host);
        _config = new Config([]) with { Wled = Settings(device) };
        _hub.Wled = connections;

        var problems = new List<string>();
        _hub.Problem += (key, _) => problems.Add(key);

        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");

        fake.Outage = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "error");

        fake.Outage = false;
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "connected");

        fake.Outage = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => DeviceStatus(_hub, "d1") == "error");

        Assert.Empty(problems);
    }

    [Fact]
    public void Repeated_rule_failure_raises_a_problem_only_once_until_recovery()
    {
        var problems = new List<string>();
        _hub.Problem += (key, _) => problems.Add(key);
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", "wled.local")) };
        var sink = Device();

        _hub.Delivered(sink, new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        _hub.Delivered(sink, new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        Assert.Equal(["WledFailed"], problems);

        _hub.Delivered(sink, null);
        _hub.Delivered(sink, new HttpRequestException("WLED answered 400 Bad Request.", null, System.Net.HttpStatusCode.BadRequest));
        Assert.Equal(["WledFailed", "WledFailed"], problems);
    }

    [Fact]
    public void Problem_notify_throttle_rate_limits_per_key()
    {
        var throttle = new ProblemNotifyThrottle(TimeSpan.FromMinutes(5));
        var t0 = new DateTimeOffset(2026, 12, 25, 20, 0, 0, TimeSpan.Zero);

        Assert.True(throttle.TryAllow("WledFailed", t0));
        Assert.False(throttle.TryAllow("WledFailed", t0.AddMinutes(4).AddSeconds(59)));
        Assert.True(throttle.TryAllow("HueFailed", t0.AddMinutes(1)));
        Assert.True(throttle.TryAllow("WledFailed", t0.AddMinutes(5)));
    }

    [Fact]
    public async Task Play_button_uses_WebSocket_when_enabled_and_HTTP_when_disabled()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host, [new WledRule("r1", "kill", "on")]);
        _config = new Config([]) with { Wled = new WledSettings(true, [device]) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);

        _hub.Receive("""{"type":"testRule","payload":{"id":"wled","ruleId":"r1"}}""");
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);
        Assert.Equal("ws", fake.Commands[0].Via);

        // Disabled plugin: connection is removed, Play falls back to plain HTTP.
        _config = new Config([]) with { Wled = new WledSettings(false, [device]) };
        connections.Configure(_config.Wled);
        _hub.Receive("""{"type":"testRule","payload":{"id":"wled","ruleId":"r1"}}""");
        await WledTestHelpers.Until(() => fake.Commands.Count >= 2);
        Assert.Equal("http", fake.Commands[1].Via);
    }

    [Fact]
    public async Task TestRule_sends_testResult_for_sound_wled_and_hue_and_reports_errors()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with
        {
            Wled = new WledSettings(true, [new WledDevice("d1", "Desk", fake.Host, [new WledRule("w1", "kill", "on")])]),
            Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.local", "", [new HueRule("h1", "kill", "on", "1")])]),
            Sound = new SoundSettings(true, [new SoundRule("s1", "kill", Path.Combine(_data, "missing.wav"), 50)]),
        };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);

        // WLED success
        _hub.Receive("""{"type":"testRule","payload":{"id":"wled","ruleId":"w1"}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "w1"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "w1").Payload!;
            Assert.True((bool)r["ok"]!);
            Assert.Equal("rule", (string?)r["kind"]);
        }

        // Hue unpaired error
        _hub.Receive("""{"type":"testRule","payload":{"id":"hue","ruleId":"h1"}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "h1"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "h1").Payload!;
            Assert.False((bool)r["ok"]!);
            Assert.Contains("Not paired", (string?)r["error"]);
        }

        // Sound missing file error
        _hub.Receive("""{"type":"testRule","payload":{"id":"sound","ruleId":"s1"}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "s1"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["ruleId"] == "s1").Payload!;
            Assert.False((bool)r["ok"]!);
        }
    }

    [Fact]
    public async Task TestSteady_previews_on_wled_and_hue_and_reports_errors_when_off_or_unpaired()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.SteadyPreviewDuration = TimeSpan.FromMilliseconds(150);
        _config = new Config([]) with
        {
            Wled = new WledSettings(true,
            [
                new WledDevice("d1", "Desk", fake.Host, [], new SteadyLightSettings { Mode = "spectrum" }),
                new WledDevice("d2", "Off", fake.Host, [], new SteadyLightSettings { Mode = "off" }),
            ]),
            Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.local", "", [], new SteadyLightSettings { Mode = "spectrum" })]),
        };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);

        // WLED steady preview success
        _hub.Receive("""{"type":"testSteady","payload":{"id":"wled","device":"d1","health":"critical","plates":0,"dead":false}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "d1"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "d1").Payload!;
            Assert.True((bool)r["ok"]!);
            Assert.Equal("steady", (string?)r["kind"]);
        }

        // WLED steady off error
        _hub.Receive("""{"type":"testSteady","payload":{"id":"wled","device":"d2","health":"full","plates":2,"dead":false}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "d2"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "d2").Payload!;
            Assert.False((bool)r["ok"]!);
            Assert.Contains("turned off", (string?)r["error"]);
        }

        // Hue unpaired error
        _hub.Receive("""{"type":"testSteady","payload":{"id":"hue","device":"b1","health":"full","plates":2,"dead":false}}""");
        await WledTestHelpers.Until(() => { lock (_posted) return _posted.Any(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "b1"); });
        lock (_posted)
        {
            var r = _posted.Last(p => p.Type == "testResult" && (string?)p.Payload!["device"] == "b1").Payload!;
            Assert.False((bool)r["ok"]!);
            Assert.Contains("Not paired", (string?)r["error"]);
        }
    }

    static JsonObject WledDeviceJson(UiHub hub, string id) =>
        hub.Snapshot()["plugins"]!.AsArray()
            .First(p => (string?)p!["id"] == "wled")!["devices"]!.AsArray()
            .First(d => (string?)d!["id"] == id)!.AsObject();

    [Fact]
    public async Task Snapshot_includes_connection_protocol_lastContactAt_and_presets_while_Hue_stays_unchanged()
    {
        using var wsFake = new FakeWled();
        using var httpFake = new FakeWled { WebSocketEnabled = false };
        using var downFake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with
        {
            Wled = Settings(
                new WledDevice("d-ws", "WS", wsFake.Host),
                new WledDevice("d-http", "HTTP", httpFake.Host),
                new WledDevice("d-down", "Down", downFake.Host)),
            Hue = new HueSettings(false, [new HueBridge("h1", "Bridge", "192.168.1.60", "")]),
        };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        await WledTestHelpers.Until(() =>
            (string?)WledDeviceJson(_hub, "d-ws")["connection"] == "websocket"
            && (string?)WledDeviceJson(_hub, "d-http")["connection"] == "http"
            && (string?)WledDeviceJson(_hub, "d-down")["connection"] == "disconnected"
            && WledDeviceJson(_hub, "d-ws")["presets"] is JsonObject);

        var wsDev = WledDeviceJson(_hub, "d-ws");
        Assert.Equal(("websocket", "websocket"), ((string?)wsDev["connection"], (string?)wsDev["protocol"]));
        Assert.NotNull(wsDev["lastContactAt"]);
        Assert.Equal("Rainbow Pulse", (string?)wsDev["presets"]!["3"]);

        var httpDev = WledDeviceJson(_hub, "d-http");
        Assert.Equal(("http", "http"), ((string?)httpDev["connection"], (string?)httpDev["protocol"]));
        Assert.NotNull(httpDev["lastContactAt"]);

        var downDev = WledDeviceJson(_hub, "d-down");
        Assert.Equal("disconnected", (string?)downDev["connection"]);
        Assert.Null(downDev["protocol"]);

        // Disabled plugin: no active connection -> connection/protocol/lastContactAt are null.
        _config = _config with { Wled = new WledSettings(false, _config.Wled.Devices) };
        connections.Configure(_config.Wled);
        var offDev = WledDeviceJson(_hub, "d-ws");
        Assert.Null(offDev["connection"]);
        Assert.Null(offDev["protocol"]);
        Assert.Null(offDev["lastContactAt"]);

        // Hue devices must not gain any WLED runtime fields.
        var hueDev = _hub.Snapshot()["plugins"]!.AsArray()
            .First(p => (string?)p!["id"] == "hue")!["devices"]!.AsArray()
            .First(d => (string?)d!["id"] == "h1")!.AsObject();
        Assert.False(hueDev.ContainsKey("connection"));
        Assert.False(hueDev.ContainsKey("protocol"));
        Assert.False(hueDev.ContainsKey("lastContactAt"));
        Assert.False(hueDev.ContainsKey("testProtocol"));
        Assert.False(hueDev.ContainsKey("presets"));
    }

    [Fact]
    public async Task State_changes_send_wledConnection_immediately_without_extra_pluginStatus_and_contacts_are_throttled()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.WledContactInterval = TimeSpan.FromMilliseconds(350);
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        // Wait for websocket connection and presets to arrive.
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["connection"] == "websocket"
            && WledDeviceJson(_hub, "d1")["presets"] is JsonObject);

        List<JsonObject> WledConnMessages()
        {
            lock (_posted)
                return [.. _posted.Where(p => p.Type == "wledConnection").Select(p => p.Payload!["devices"]!["d1"]!.AsObject())];
        }

        // Configure sent connecting immediately; then websocket.
        var afterConnect = WledConnMessages();
        Assert.Contains(afterConnect, m => (string?)m["connection"] == "connecting");
        Assert.Contains(afterConnect, m => (string?)m["connection"] == "websocket" && (string?)m["protocol"] == "websocket");

        int statusCountBeforeSwitch;
        lock (_posted) statusCountBeforeSwitch = _posted.Count(p => p.Type == "pluginStatus");

        // Switch websocket -> http -> websocket: wledConnection emits immediately, pluginStatus does not.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => WledConnMessages().Any(m => (string?)m["connection"] == "http"));
        Assert.Contains(WledConnMessages(), m => (string?)m["connection"] == "reconnecting" && m["protocol"] is null);
        fake.WebSocketEnabled = true;
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        lock (_posted) Assert.Equal(statusCountBeforeSwitch, _posted.Count(p => p.Type == "pluginStatus"));

        // Burst of contact-only updates is throttled and the trailing update carries the latest lastContactAt.
        await Task.Delay(400); // ensure throttle window is open
        int connCountBeforeBurst = WledConnMessages().Count;
        var conn = connections.For(fake.Host)!;
        for (var i = 0; i < 6; i++)
        {
            fake.ChangeState(new JsonObject { ["on"] = true, ["bri"] = 100 + i });
            await Task.Delay(15);
        }
        await Task.Delay(50);
        var duringBurst = WledConnMessages().Skip(connCountBeforeBurst).ToList();
        Assert.True(duringBurst.Count <= 2, $"Expected throttled contact updates, got {duringBurst.Count}.");

        // Trailing flush catches up with the latest contact time and omits unchanged presets.
        await Task.Delay(450);
        var afterBurst = WledConnMessages().Skip(connCountBeforeBurst).ToList();
        Assert.True(afterBurst.Count >= 1);
        Assert.True(afterBurst.Count <= 3, $"Expected at most 3 throttled updates for burst, got {afterBurst.Count}.");
        Assert.Equal(conn.LastContactAt, (DateTimeOffset?)afterBurst.Last()["lastContactAt"]);
        Assert.All(afterBurst, m => Assert.False(m.ContainsKey("presets")));
    }

    [Fact]
    public async Task Test_button_reports_websocket_reuse_ws_probe_http_only_and_failure()
    {
        using var wsFake = new FakeWled();
        using var httpFake = new FakeWled { WebSocketEnabled = false };
        using var downFake = new FakeWled { Outage = true };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.WledTestWebSocketTimeout = TimeSpan.FromMilliseconds(500);
        _config = new Config([]) with
        {
            Wled = Settings(
                new WledDevice("d-ws", "WS", wsFake.Host),
                new WledDevice("d-http", "HTTP", httpFake.Host),
                new WledDevice("d-down", "Down", downFake.Host)),
        };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        await WledTestHelpers.Until(() => connections.StateOf(wsFake.Host) == WledConnectionState.ConnectedWebSocket);
        await WledTestHelpers.Until(() => connections.StateOf(httpFake.Host) == WledConnectionState.ConnectedHttp);

        // 1. Open WebSocket is reused without opening a second socket.
        var wsAttemptsBefore = wsFake.WsAttempts;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-ws"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-ws")["testProtocol"] == "websocket");
        Assert.Equal(wsAttemptsBefore, wsFake.WsAttempts);
        Assert.Equal("connected", DeviceStatus(_hub, "d-ws"));
        lock (_posted) Assert.Contains(_posted, p => p.Type == "log" && ((string?)p.Payload![0]!["message"])?.Contains("(WebSocket)") == true);

        // 2. HTTP-only device still succeeds with testProtocol = "http".
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-http"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-http")["testProtocol"] == "http");
        Assert.Equal("connected", DeviceStatus(_hub, "d-http"));
        lock (_posted) Assert.Contains(_posted, p => p.Type == "log" && ((string?)p.Payload![0]!["message"])?.Contains("(HTTP)") == true);

        // 3. Unreachable device fails and sets testProtocol to null.
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-down"}}""");
        await WledTestHelpers.Until(() =>
        {
            lock (_posted) return _posted.Any(p => p.Type == "wledConnection"
                && p.Payload?["devices"]?["d-down"] is JsonObject obj
                && obj.ContainsKey("testProtocol") && obj["testProtocol"] is null);
        });
        Assert.Equal("error", DeviceStatus(_hub, "d-down"));
        Assert.Null(WledDeviceJson(_hub, "d-down")["testProtocol"]);

        // 4. When the plugin is disabled (no kept connection), Test probes WebSocket itself.
        _config = _config with { Wled = new WledSettings(false, [new WledDevice("d-ws", "WS", wsFake.Host)]) };
        connections.Configure(_config.Wled);
        wsAttemptsBefore = wsFake.WsAttempts;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-ws"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-ws")["testProtocol"] == "websocket");
        Assert.True(wsFake.WsAttempts > wsAttemptsBefore);
    }

    [Fact]
    public async Task Metadata_loads_sequentially_once_isolates_errors_and_retries_only_missing_parts()
    {
        using var fake = new FakeWled
        {
            MetadataDelay = TimeSpan.FromMilliseconds(40),
            PalettesJson = "{broken json",
            PresetsStatus = System.Net.HttpStatusCode.NotFound,
        };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host, [new WledRule("r1", "kill", "on")]);
        _config = new Config([]) with { Wled = Settings(device) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        // Wait until first pass tried all three endpoints in strict sequential order.
        await WledTestHelpers.Until(() => fake.PresetsReads >= 1);
        await Task.Delay(100);
        Assert.Equal(1, fake.MaxConcurrentMetadataReads);
        Assert.Equal(["/json/effects", "/json/palettes", "/presets.json"], fake.MetadataOrder);
        Assert.Equal(WledConnectionState.ConnectedWebSocket, connections.StateOf(fake.Host));
        Assert.Equal("connected", DeviceStatus(_hub, "d1"));
        Assert.NotNull(connections.MetadataFor(fake.Host)?.Effects);
        Assert.Null(connections.MetadataFor(fake.Host)?.Palettes);
        Assert.Null(connections.MetadataFor(fake.Host)?.Presets);

        // Commands still work despite metadata failures.
        _hub.Receive("""{"type":"testRule","payload":{"id":"wled","ruleId":"r1"}}""");
        await WledTestHelpers.Until(() => fake.Commands.Count >= 1);

        // Fix broken endpoints and reconnect: only missing parts (palettes and presets) are retried.
        fake.PalettesJson = """["Default","Rainbow"]""";
        fake.PresetsStatus = null;
        fake.DropConnections();
        await WledTestHelpers.Until(() =>
            connections.MetadataFor(fake.Host)?.Palettes is not null
            && connections.MetadataFor(fake.Host)?.Presets is not null);
        Assert.Equal(1, fake.EffectsReads);
        Assert.Equal(2, fake.PalettesReads);
        Assert.Equal(2, fake.PresetsReads);
        Assert.Equal(1, fake.MaxConcurrentMetadataReads);

        // Presets now appear in wledConnection and snapshot.
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["presets"]?["3"] == "Rainbow Pulse");
        lock (_posted)
            Assert.Contains(_posted, p => p.Type == "wledConnection"
                && (string?)p.Payload?["devices"]?["d1"]?["presets"]?["3"] == "Rainbow Pulse");

        // Another reconnect does not re-fetch any already cached metadata.
        fake.DropConnections();
        await WledTestHelpers.Until(() => fake.WsAttempts >= 3 && connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        await Task.Delay(150);
        Assert.Equal((1, 2, 2), (fake.EffectsReads, fake.PalettesReads, fake.PresetsReads));
    }

    [Fact]
    public async Task Saving_snapshot_WLED_plugin_keeps_devices_rules_and_presets_without_runtime_fields()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var device = new WledDevice("d1", "Desk", fake.Host,
        [
            new WledRule("r1", "match_ended", "preset", Preset: 3),
            new WledRule("r2", "kill", "flash", "#FF0000", "blink", 1.5),
        ]);
        _config = new Config([]) with { Wled = Settings(device) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        await WledTestHelpers.Until(() =>
            (string?)WledDeviceJson(_hub, "d1")["connection"] == "websocket"
            && WledDeviceJson(_hub, "d1")["presets"] is JsonObject);

        var snapshotPlugin = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!.DeepClone().AsObject();
        _hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = snapshotPlugin }.ToJsonString());

        var savedDevice = Assert.Single(_config.Wled.Devices);
        Assert.Equal(("d1", "Desk", fake.Host), (savedDevice.Id, savedDevice.Name, savedDevice.Host));
        Assert.Equal(2, savedDevice.Rules.Count);
        Assert.Equal(3, savedDevice.Rules[0].Preset);

        Directory.CreateDirectory(_data);
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);
        var savedJson = JsonNode.Parse(File.ReadAllText(path))!["wled"]!["devices"]![0]!.AsObject();
        Assert.False(savedJson.ContainsKey("connection"));
        Assert.False(savedJson.ContainsKey("protocol"));
        Assert.False(savedJson.ContainsKey("lastContactAt"));
        Assert.False(savedJson.ContainsKey("testProtocol"));
        Assert.False(savedJson.ContainsKey("presets"));
    }

    [Fact]
    public async Task Address_change_resets_testProtocol_in_snapshot_and_sends_null_via_wledConnection()
    {
        using var wsFake = new FakeWled();
        using var httpFake = new FakeWled { WebSocketEnabled = false };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", wsFake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => connections.StateOf(wsFake.Host) == WledConnectionState.ConnectedWebSocket);

        // First test establishes testProtocol = "websocket".
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["testProtocol"] == "websocket");

        int postedBefore;
        lock (_posted) postedBefore = _posted.Count;

        // Change address via Configure: snapshot resets to null and wledConnection sends explicit testProtocol: null.
        _config = _config with { Wled = Settings(new WledDevice("d1", "Desk", httpFake.Host)) };
        connections.Configure(_config.Wled);
        Assert.Null(WledDeviceJson(_hub, "d1")["testProtocol"]);
        lock (_posted)
        {
            Assert.Contains(_posted.Skip(postedBefore), p => p.Type == "wledConnection"
                && p.Payload?["devices"]?["d1"] is JsonObject obj
                && obj.ContainsKey("testProtocol") && obj["testProtocol"] is null);
        }

        // Also test via savePlugin without a kept connection (Wled == null).
        _hub.Wled = null;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["testProtocol"] == "http");

        lock (_posted) postedBefore = _posted.Count;
        var savePayload = new JsonObject
        {
            ["id"] = "wled",
            ["enabled"] = true,
            ["devices"] = new JsonArray(new JsonObject
            {
                ["id"] = "d1",
                ["name"] = "Desk",
                ["host"] = wsFake.Host,
                ["rules"] = new JsonArray(),
            }),
        };
        _hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = savePayload }.ToJsonString());
        Assert.Null(WledDeviceJson(_hub, "d1")["testProtocol"]);
        lock (_posted)
        {
            Assert.Contains(_posted.Skip(postedBefore), p => p.Type == "wledConnection"
                && p.Payload?["devices"]?["d1"] is JsonObject obj
                && obj.ContainsKey("testProtocol") && obj["testProtocol"] is null);
        }
    }

    [Theory]
    [InlineData(true, "127.0.0.1:{0}", "http://127.0.0.1:{0}/")]
    [InlineData(false, "127.0.0.1:{0}", "http://127.0.0.1:{0}/")]
    [InlineData(true, "localhost:{0}", "LOCALHOST:{0}")]
    [InlineData(false, "localhost:{0}", "LOCALHOST:{0}")]
    public async Task Another_spelling_of_the_same_address_keeps_testProtocol(bool keptConnection, string saved, string respelled)
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var host = string.Format(saved, fake.Port);
        respelled = string.Format(respelled, fake.Port);
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", host)) };
        var posted = new List<(string Type, JsonNode? Payload)>();
        // Like the app: applying the settings configures the kept connections before the hub compares the results.
        var hub = new UiHub(() => _config, c => { _config = c; if (keptConnection) connections.Configure(c.Wled); }, _ => [], _data)
        {
            Wled = keptConnection ? connections : null,
            WledTestWebSocketTimeout = TimeSpan.FromSeconds(5),
        };
        hub.Post += (type, payload) => { lock (posted) posted.Add((type, payload?.DeepClone())); };
        if (keptConnection)
        {
            connections.Configure(_config.Wled);
            await WledTestHelpers.Until(() => connections.StateOf(host) == WledConnectionState.ConnectedWebSocket);
        }
        hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => { lock (posted) return posted.Any(p => p.Type == "wledConnection" && (string?)p.Payload?["devices"]?["d1"]?["testProtocol"] == "websocket"); });

        foreach (var next in new[] { respelled, host, respelled }) // there, back and there again
        {
            lock (posted) posted.Clear();
            var plugin = hub.Snapshot()["plugins"]!.AsArray().Single(p => (string?)p!["id"] == "wled")!.DeepClone();
            plugin["devices"]![0]!["host"] = next;
            hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = plugin }.ToJsonString());

            Assert.Equal(next, _config.Wled.Devices[0].Host);
            Assert.Equal("websocket", (string?)WledDeviceJson(hub, "d1")["testProtocol"]);
            lock (posted)
                Assert.DoesNotContain(posted, p => p.Type == "wledConnection"
                    && p.Payload?["devices"]?["d1"] is JsonObject obj && obj.ContainsKey("testProtocol"));
        }
    }

    [Fact]
    public async Task Refused_save_sends_the_saved_steady_light_with_the_connection_data_and_a_valid_save_keeps_both()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        var steady = SteadyLightSettings.Default with
        {
            Mode = "sectors",
            Sectors = [new SteadySector("a", "health", 1, 10, []), new SteadySector("b", "plate1", 11, 20, [])],
        };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host, [new WledRule("r1", "kill", "flash", Target: "b")], steady)) };
        var refuse = true;
        var posted = new List<(string Type, JsonNode? Payload)>();
        var hub = new UiHub(() => _config, c => { if (refuse) throw new InvalidDataException("refused"); _config = c; }, _ => [], _data) { Wled = connections };
        hub.Post += (type, payload) => { lock (posted) posted.Add((type, payload?.DeepClone())); };
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() => WledDeviceJson(hub, "d1")["presets"] is not null && (string?)WledDeviceJson(hub, "d1")["connection"] == "websocket");
        hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(hub, "d1")["testProtocol"] == "websocket");

        JsonNode Saved() => hub.Snapshot()["plugins"]!.AsArray().Single(p => (string?)p!["id"] == "wled")!.DeepClone();
        void Save(JsonNode plugin) => hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = plugin }.ToJsonString());

        for (var i = 0; i < 2; i++) // refusing again gives the same answer
        {
            lock (posted) posted.Clear();
            var edited = Saved();
            edited["devices"]![0]!["host"] = "other.invalid";
            Save(edited);
            JsonNode sent;
            lock (posted) sent = Assert.Single(posted, p => p.Type == "plugin").Payload!;
            Assert.Equal("refused", (string?)sent["error"]);
            var device = sent["devices"]![0]!;
            Assert.Equal((fake.Host, "websocket", "websocket", "websocket"),
                ((string?)device["host"], (string?)device["connection"], (string?)device["protocol"], (string?)device["testProtocol"]));
            Assert.Equal("Warm White", (string?)device["presets"]!["1"]);
            Assert.Equal("sectors", (string?)device["steady"]!["mode"]);
            Assert.Equal("b", (string?)device["rules"]![0]!["target"]);
        }

        refuse = false;
        lock (posted) posted.Clear();
        Save(Saved());
        lock (posted) Assert.DoesNotContain(posted, p => p.Type == "plugin");
        var after = _config.Wled.Devices[0];
        Assert.Equal(("sectors", 2, "b"), (after.Steady.Mode, after.Steady.Sectors.Count, after.Rules[0].Target));
        Assert.Equal("websocket", (string?)WledDeviceJson(hub, "d1")["testProtocol"]);
    }

    [Fact]
    public async Task In_flight_WLED_test_is_discarded_when_address_changes_before_completion()
    {
        var oldInfoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldInfo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var oldFake = new FakeWled
        {
            OnInfoRequest = async () =>
            {
                oldInfoEntered.TrySetResult();
                await releaseOldInfo.Task;
            },
        };
        using var newFake = new FakeWled { WebSocketEnabled = false };
        _hub.WledTestWebSocketTimeout = TimeSpan.FromMilliseconds(300);

        // Case 1: Late success from the old address must not overwrite testProtocol or status.
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", oldFake.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await oldInfoEntered.Task;

        var saveNewJson = new JsonObject
        {
            ["type"] = "savePlugin",
            ["payload"] = new JsonObject
            {
                ["id"] = "wled",
                ["enabled"] = true,
                ["devices"] = new JsonArray(new JsonObject
                {
                    ["id"] = "d1",
                    ["name"] = "Desk",
                    ["host"] = newFake.Host,
                    ["rules"] = new JsonArray(),
                }),
            },
        }.ToJsonString();
        int postedAfterChange;
        _hub.Receive(saveNewJson);
        lock (_posted) postedAfterChange = _posted.Count;

        releaseOldInfo.TrySetResult();
        await Task.Delay(250);
        Assert.Null(WledDeviceJson(_hub, "d1")["testProtocol"]);
        Assert.Equal("disconnected", DeviceStatus(_hub, "d1"));
        lock (_posted)
        {
            Assert.DoesNotContain(_posted.Skip(postedAfterChange), p => p.Type == "pluginStatus" || p.Type == "wledConnection");
        }

        // Test the new address so it has testProtocol = "http" and status = "connected".
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["testProtocol"] == "http" && DeviceStatus(_hub, "d1") == "connected");

        // Case 2: Late failure from an old address must not mark the new address as error or clear its testProtocol.
        var oldFailEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOldFail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failingOld = new FakeWled
        {
            OnInfoRequest = async () =>
            {
                oldFailEntered.TrySetResult();
                await releaseOldFail.Task;
            },
        };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", failingOld.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await oldFailEntered.Task;

        _hub.Receive(saveNewJson);
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d1")["testProtocol"] == "http" && DeviceStatus(_hub, "d1") == "connected");

        lock (_posted) postedAfterChange = _posted.Count;
        failingOld.Outage = true;
        releaseOldFail.TrySetResult();
        await Task.Delay(250);

        Assert.Equal("connected", DeviceStatus(_hub, "d1"));
        Assert.Equal("http", (string?)WledDeviceJson(_hub, "d1")["testProtocol"]);
        lock (_posted)
        {
            Assert.DoesNotContain(_posted.Skip(postedAfterChange), p => p.Type == "pluginStatus" || p.Type == "wledConnection");
        }
    }

    [Fact]
    public async Task Separate_WebSocket_probe_requires_a_valid_WLED_state_message_within_timeout()
    {
        _hub.WledTestWebSocketTimeout = TimeSpan.FromMilliseconds(350);

        // 1. Upgrades (101) but sends no state within timeout -> succeeds with HTTP.
        using var silentFake = new FakeWled { SendWsState = false };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d-silent", "Silent", silentFake.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-silent"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-silent")["testProtocol"] == "http");
        Assert.Equal("connected", DeviceStatus(_hub, "d-silent"));

        // 2. Upgrades (101) and sends non-state JSON without a state message -> succeeds with HTTP.
        using var nonStateFake = new FakeWled { SendWsState = false, InitialWsText = """{"success":true}""" };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d-nonstate", "NonState", nonStateFake.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-nonstate"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-nonstate")["testProtocol"] == "http");
        Assert.Equal("connected", DeviceStatus(_hub, "d-nonstate"));

        // 3. Upgrades (101) and sends malformed JSON without a state message -> succeeds with HTTP.
        using var brokenFake = new FakeWled { SendWsState = false, InitialWsText = "{broken json" };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d-broken", "Broken", brokenFake.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-broken"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-broken")["testProtocol"] == "http");
        Assert.Equal("connected", DeviceStatus(_hub, "d-broken"));

        // 4. Upgrades (101), sends a non-state message first, then a valid state message -> succeeds with WebSocket.
        using var validAfterNoiseFake = new FakeWled { SendWsState = true, InitialWsText = """{"success":true}""" };
        _config = new Config([]) with { Wled = Settings(new WledDevice("d-valid", "Valid", validAfterNoiseFake.Host)) };
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d-valid"}}""");
        await WledTestHelpers.Until(() => (string?)WledDeviceJson(_hub, "d-valid")["testProtocol"] == "websocket");
        Assert.Equal("connected", DeviceStatus(_hub, "d-valid"));
    }

    [Fact]
    public async Task Manual_test_updates_lastContactAt_on_quiet_controller_and_preserves_throttling_and_stale_guards()
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.WledTestWebSocketTimeout = TimeSpan.FromMilliseconds(500);
        _hub.WledContactInterval = TimeSpan.FromMilliseconds(400);
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        // Wait until WebSocket is connected and initial metadata finished loading.
        await WledTestHelpers.Until(() =>
            connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket
            && connections.MetadataFor(fake.Host)?.Presets is not null);
        await Task.Delay(50);

        var conn = connections.For(fake.Host)!;
        var beforeTest = conn.LastContactAt!.Value;
        int postedBefore;
        lock (_posted) postedBefore = _posted.Count;

        // 1. Quiet ConnectedWebSocket controller: Test advances LastContactAt in connection, snapshot and wledConnection.
        await Task.Delay(30);
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() =>
        {
            lock (_posted) return _posted.Skip(postedBefore).Any(p => p.Type == "wledConnection"
                && (string?)p.Payload?["devices"]?["d1"]?["testProtocol"] == "websocket");
        });
        var afterWsTest = conn.LastContactAt!.Value;
        Assert.True(afterWsTest > beforeTest);
        Assert.Equal(afterWsTest, (DateTimeOffset?)WledDeviceJson(_hub, "d1")["lastContactAt"]);
        lock (_posted)
        {
            var msg = _posted.Skip(postedBefore).Last(p => p.Type == "wledConnection"
                && (string?)p.Payload?["devices"]?["d1"]?["testProtocol"] == "websocket").Payload!["devices"]!["d1"]!;
            Assert.Equal(afterWsTest, (DateTimeOffset?)msg["lastContactAt"]);
        }

        // 2. ConnectedHttp controller: Test hits /json/info and WS probe; both advance LastContactAt.
        fake.WebSocketEnabled = false;
        fake.DropConnections();
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedHttp);
        await Task.Delay(30);
        var beforeHttpTest = conn.LastContactAt!.Value;
        DateTimeOffset? afterInfoBeforeWs = null;
        fake.WebSocketEnabled = true;
        fake.SendWsState = false;
        fake.InitialWsText = """{"success":true}""";
        fake.OnInfoRequest = null;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => conn.LastContactAt > beforeHttpTest);
        afterInfoBeforeWs = conn.LastContactAt!.Value;
        await WledTestHelpers.Until(() =>
        {
            var tp = (string?)WledDeviceJson(_hub, "d1")["testProtocol"];
            return tp == "http";
        });
        // Wait for test completion with HTTP (non-state WS frame was received during probe).
        var afterHttpProbeTest = conn.LastContactAt!.Value;
        Assert.True(afterHttpProbeTest >= afterInfoBeforeWs.Value);
        Assert.True(afterHttpProbeTest > beforeHttpTest);

        // Restore quiet ConnectedWebSocket so no background /json/info probes race with steps 3-5.
        fake.SendWsState = true;
        fake.InitialWsText = null;
        fake.WebSocketEnabled = true;
        fake.DropConnections();
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedWebSocket);
        await Task.Delay(30);

        // 3. HTTP 500 response on /json/info still advances LastContactAt while failing the test with testProtocol = null.
        fake.InfoStatus = System.Net.HttpStatusCode.InternalServerError;
        var beforeErrorStatus = conn.LastContactAt!.Value;
        int postedBeforeError;
        lock (_posted) postedBeforeError = _posted.Count;
        await Task.Delay(30);
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() =>
        {
            lock (_posted) return _posted.Skip(postedBeforeError).Any(p => p.Type == "wledConnection"
                && p.Payload?["devices"]?["d1"] is JsonObject obj
                && obj.ContainsKey("testProtocol") && obj["testProtocol"] is null);
        });
        // The controller answered, so this is "ruleFailed" as for any HTTP error status, not the connection problem "error".
        Assert.Equal("ruleFailed", DeviceStatus(_hub, "d1"));
        Assert.Null(WledDeviceJson(_hub, "d1")["testProtocol"]);
        var afterErrorStatus = conn.LastContactAt!.Value;
        Assert.True(afterErrorStatus > beforeErrorStatus);

        // 4. Outage (no HTTP response) does NOT advance LastContactAt.
        fake.InfoStatus = null;
        fake.Outage = true;
        fake.OnInfoRequest = null;
        var beforeOutageTest = conn.LastContactAt!.Value;
        int postedBeforeOutage;
        lock (_posted) postedBeforeOutage = _posted.Count;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() =>
        {
            lock (_posted) return _posted.Skip(postedBeforeOutage).Any(p => p.Type == "wledConnection"
                && p.Payload?["devices"]?["d1"] is JsonObject obj
                && obj.ContainsKey("testProtocol") && obj["testProtocol"] is null);
        });
        Assert.Equal("error", DeviceStatus(_hub, "d1")); // no answer at all: a connection problem
        Assert.Equal(beforeOutageTest, conn.LastContactAt!.Value);

        // 5. In-flight test whose device address changes before /json/info completes must not update either controller.
        fake.Outage = false;
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.ConnectedWebSocket);
        var infoEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInfo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.OnInfoRequest = async () =>
        {
            infoEntered.TrySetResult();
            await releaseInfo.Task;
        };
        var oldBeforeStale = conn.LastContactAt!.Value;
        var infoReadsBefore = fake.InfoReads;
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await infoEntered.Task;

        // Change device host to otherFake before oldFake responds.
        using var otherFake = new FakeWled();
        _config = _config with { Wled = Settings(new WledDevice("d1", "Desk", otherFake.Host)) };
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() =>
            connections.StateOf(otherFake.Host) == WledConnectionState.ConnectedWebSocket
            && connections.MetadataFor(otherFake.Host)?.Presets is not null);
        var newConn = connections.For(otherFake.Host)!;
        var newBeforeRelease = newConn.LastContactAt!.Value;

        releaseInfo.TrySetResult();
        await WledTestHelpers.Until(() => fake.InfoReads > infoReadsBefore);
        await Task.Delay(100);
        Assert.Equal(oldBeforeStale, conn.LastContactAt!.Value);
        Assert.Equal(newBeforeRelease, newConn.LastContactAt!.Value);
    }

    [Theory]
    [InlineData("""{"name":123}""")]
    [InlineData("""{"name":"Desk","ver":{}}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task Manual_test_counts_an_unusable_info_answer_as_contact_but_still_fails(string infoJson)
    {
        using var fake = new FakeWled();
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.WledContactInterval = TimeSpan.FromMinutes(1); // no contact-only message may come through during the test
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);
        await WledTestHelpers.Until(() =>
            connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket
            && connections.MetadataFor(fake.Host)?.Presets is not null);
        await Task.Delay(50);

        var conn = connections.For(fake.Host)!;
        fake.InfoJson = infoJson;
        for (var run = 0; run < 2; run++) // every repeated test counts again
        {
            var before = conn.LastContactAt!.Value;
            int postedBefore;
            lock (_posted) postedBefore = _posted.Count;
            await Task.Delay(30);
            _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
            await WledTestHelpers.Until(() =>
            {
                lock (_posted) return _posted.Skip(postedBefore).Any(p => p.Type == "wledConnection");
            });

            var after = conn.LastContactAt!.Value;
            Assert.True(after > before);
            Assert.Equal(after, (DateTimeOffset?)WledDeviceJson(_hub, "d1")["lastContactAt"]);
            lock (_posted)
            {
                var result = Assert.Single(_posted.Skip(postedBefore), p => p.Type == "wledConnection").Payload!["devices"]!["d1"]!.AsObject();
                Assert.True(result.ContainsKey("testProtocol")); // the test result, not a contact-only message
                Assert.Null(result["testProtocol"]);
                Assert.Equal(after, (DateTimeOffset?)result["lastContactAt"]);
                var status = Assert.Single(_posted.Skip(postedBefore), p => p.Type == "pluginStatus").Payload!;
                Assert.NotNull((string?)status["lastError"]);
            }
            Assert.Equal(WledConnectionState.ConnectedWebSocket, conn.State);
        }
    }

    [Fact]
    public async Task Metadata_http_responses_update_lastContactAt_without_bypassing_throttling_or_outage_rules()
    {
        var gateEffects = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatePalettes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatePresets = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var effectsHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var palettesHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var presetsHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var fake = new FakeWled
        {
            PalettesJson = "{broken json",
            PresetsStatus = System.Net.HttpStatusCode.NotFound,
            OnMetadataRequest = async path =>
            {
                if (path == "/json/effects") { effectsHit.TrySetResult(); await gateEffects.Task; }
                else if (path == "/json/palettes") { palettesHit.TrySetResult(); await gatePalettes.Task; }
                else if (path == "/presets.json") { presetsHit.TrySetResult(); await gatePresets.Task; }
            },
        };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _hub.WledContactInterval = TimeSpan.FromMilliseconds(450);
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        // Wait for initial ConnectedWebSocket and first metadata request to be paused at gate.
        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedWebSocket);
        await effectsHit.Task;

        var conn = connections.For(fake.Host)!;
        var afterConnect = conn.LastContactAt!.Value;
        int wledConnBeforeMeta;
        lock (_posted) wledConnBeforeMeta = _posted.Count(p => p.Type == "wledConnection");

        // Release /json/effects (200 OK).
        await Task.Delay(30);
        gateEffects.TrySetResult();
        await palettesHit.Task;
        await WledTestHelpers.Until(() => conn.LastContactAt > afterConnect);
        var afterEffects = conn.LastContactAt!.Value;
        Assert.Equal(WledConnectionState.ConnectedWebSocket, conn.State);

        // Release /json/palettes (malformed JSON -> JsonException, still an HTTP response).
        await Task.Delay(30);
        gatePalettes.TrySetResult();
        await presetsHit.Task;
        await WledTestHelpers.Until(() => conn.LastContactAt > afterEffects);
        var afterPalettes = conn.LastContactAt!.Value;
        Assert.Equal(WledConnectionState.ConnectedWebSocket, conn.State);

        // Release /presets.json (404 Not Found -> HttpRequestException with StatusCode, still an HTTP response).
        await Task.Delay(30);
        gatePresets.TrySetResult();
        await WledTestHelpers.Until(() => conn.LastContactAt > afterPalettes);
        var afterPresets = conn.LastContactAt!.Value;
        Assert.Equal(WledConnectionState.ConnectedWebSocket, conn.State);

        // Contact-only wledConnection messages stayed throttled during the burst and trailing flush has latest timestamp.
        int duringBurst;
        lock (_posted) duringBurst = _posted.Count(p => p.Type == "wledConnection") - wledConnBeforeMeta;
        Assert.True(duringBurst <= 2, $"Expected throttled wledConnection messages during metadata responses, got {duringBurst}.");

        await Task.Delay(550);
        JsonObject lastMsg;
        lock (_posted) lastMsg = _posted.Last(p => p.Type == "wledConnection").Payload!["devices"]!["d1"]!.AsObject();
        Assert.Equal(afterPresets, (DateTimeOffset?)lastMsg["lastContactAt"]);

        // Metadata outage (no HTTP response) does NOT advance LastContactAt.
        var outagePresetsHit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.OnMetadataRequest = path =>
        {
            if (path == "/json/palettes") outagePresetsHit.TrySetResult();
            return Task.CompletedTask;
        };
        fake.Outage = true;
        var beforeOutageMeta = conn.LastContactAt!.Value;
        fake.DropConnections();
        await WledTestHelpers.Until(() => conn.State == WledConnectionState.Disconnected);
        Assert.Equal(beforeOutageMeta, conn.LastContactAt!.Value);
    }

    [Fact]
    public async Task Snapshot_and_wledConnection_include_ledCount_and_maxSegments_and_clear_on_host_change()
    {
        using var fake = new FakeWled
        {
            WebSocketEnabled = false,
            InfoJson = """{"name":"Strip","ver":"16.0.1","leds":{"count":240,"maxseg":16}}""",
        };
        using var http = new HttpClient();
        await using var connections = new WledConnections(NullLogger.Instance, http, Fast());
        _config = new Config([]) with { Wled = Settings(new WledDevice("d1", "Desk", fake.Host)) };
        _hub.Wled = connections;
        connections.Configure(_config.Wled);

        await WledTestHelpers.Until(() => connections.StateOf(fake.Host) == WledConnectionState.ConnectedHttp && connections.For(fake.Host)?.LedCount == 240);
        var dev = WledDeviceJson(_hub, "d1");
        Assert.Equal(240, (int?)dev["ledCount"]);
        Assert.Equal(16, (int?)dev["maxSegments"]);

        // Manual test also records LED limits when disabled.
        _config = new Config([]) with { Wled = new WledSettings(false, [new WledDevice("d1", "Desk", fake.Host)]) };
        connections.Configure(_config.Wled);
        _hub.Receive("""{"type":"testPlugin","payload":{"id":"wled","device":"d1"}}""");
        await WledTestHelpers.Until(() => (int?)WledDeviceJson(_hub, "d1")["ledCount"] == 240);
        Assert.Equal(16, (int?)WledDeviceJson(_hub, "d1")["maxSegments"]);

        // Changing host clears stale LED limits.
        _config = new Config([]) with { Wled = new WledSettings(false, [new WledDevice("d1", "Desk", "192.0.2.1")]) };
        connections.Configure(_config.Wled);
        var changed = WledDeviceJson(_hub, "d1");
        Assert.Null(changed["ledCount"]);
        Assert.Null(changed["maxSegments"]);
    }
}

// The main window's host side: messages in, state and messages out. No WebView2 involved.
public sealed class UiHubTests : IDisposable
{
    static readonly DateTimeOffset Start = new(2026, 11, 23, 20, 0, 0, TimeSpan.FromHours(1));
    readonly string _data = Path.Combine(Path.GetTempPath(), "mp-data-" + Guid.NewGuid().ToString("N"));
    string _diagnostics => Path.Combine(_data, "diagnostics");
    readonly List<(string Type, JsonNode? Payload)> _posted = [];
    Config _config = new([new Uri("http://localhost:8080/bf6")], Scripts: ["record.cmd"]);
    readonly UiHub _hub;

    public UiHubTests()
    {
        _hub = new UiHub(() => _config, c => { c.Save(Path.Combine(_data, "config.json")); _config = c; }, c => [], _data);
        _hub.Post += (type, payload) => { lock (_posted) _posted.Add((type, payload)); };
        _hub.DownloadFfmpeg = () => throw new HttpRequestException("offline"); // never the real download in tests
    }

    public void Dispose()
    {
        if (Directory.Exists(_data)) Directory.Delete(_data, true);
    }

    [Fact]
    public void Ready_is_answered_with_a_snapshot_of_settings_and_sinks()
    {
        _hub.Receive("""{"type":"ready","payload":null}""");

        var (type, snapshot) = Assert.Single(_posted);
        Assert.Equal("snapshot", type);
        Assert.Equal("off", (string?)snapshot!["appState"]);
        Assert.Equal(["webhook:http://localhost:8080/bf6", "script:record.cmd"], snapshot["sinks"]!.AsArray().Select(s => (string?)s!["id"]));
        Assert.Equal("#FF0000", (string?)snapshot["settings"]!["killMarkerColor"]);
        Assert.Equal(120, (double?)snapshot["settings"]!["matchEndWithoutHudSeconds"]);
    }

    [Fact]
    public void Match_started_and_kill_are_recorded_and_the_state_follows_the_Match()
    {
        _hub.SetGameRunning(true);
        _hub.SendAsync(new GameEvent("match_started", "m1", 1, Start, new Dictionary<string, string>()), default);
        _hub.SendAsync(new GameEvent("kill", "m1", 2, Start.AddMinutes(3), new Dictionary<string, string>()), default);

        var snapshot = _hub.Snapshot();
        Assert.Equal("match", (string?)snapshot["appState"]);
        Assert.Equal("m1", (string?)snapshot["match"]!["matchId"]);
        Assert.Equal(["match_started", "kill"], snapshot["events"]!.AsArray().Select(e => (string?)e!["type"]));
        Assert.Contains(_posted, p => p.Type == "gameEvent" && (string?)p.Payload!["type"] == "kill");

        _hub.SetGameRunning(false);
        Assert.Equal("off", (string?)_hub.Snapshot()["appState"]);
    }

    [Fact]
    public void Failed_delivery_shows_on_the_sink_and_raises_a_problem_once()
    {
        var problems = new List<string>();
        _hub.Problem += (key, _) => problems.Add(key);
        var webhook = new WebhookSink(new HttpClient(), new Uri("http://localhost:8080/bf6"));

        _hub.Delivered(webhook, new TaskCanceledException("timed out"));
        _hub.Delivered(webhook, new TaskCanceledException("timed out"));

        var sink = _hub.Snapshot()["sinks"]![0]!;
        Assert.Equal("timeout", (string?)sink["lastError"]!["code"]);
        Assert.NotNull(sink["lastFailureAt"]);
        Assert.Equal(["SinkFailed"], problems);

        _hub.Delivered(webhook, null);
        Assert.Null(_hub.Snapshot()["sinks"]![0]!["lastError"]);
    }

    [Fact]
    public void Plugin_reached_but_a_rule_failed_is_not_a_connection_failure()
    {
        _hub.Delivered(new ObsSink(new ObsSettings()), new ObsException("The replay buffer was off.", 501));
        var obs = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!;
        Assert.Equal(("ruleFailed", "The replay buffer was off."), ((string?)obs["status"], (string?)obs["lastError"]));

        _hub.Delivered(new ObsSink(new ObsSettings()), new System.Net.WebSockets.WebSocketException("refused"));
        obs = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!;
        Assert.Equal(("error", "OBS is not reachable."), ((string?)obs["status"], (string?)obs["lastError"]));
    }

    [Fact]
    public void OBS_file_that_could_not_be_deleted_is_not_a_connection_failure_but_a_rejected_password_is()
    {
        string? Status() => (string?)_hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!["status"];

        _hub.Delivered(new ObsSink(new ObsSettings()), new IOException("locked"));
        Assert.Equal("ruleFailed", Status());

        _hub.Delivered(new ObsSink(new ObsSettings()), new ObsException("OBS rejected the password.", connection: true));
        Assert.Equal("error", Status());
    }

    [Fact]
    public void Saved_sinks_become_the_webhooks_and_scripts_of_the_config()
    {
        _hub.Receive("""{"type":"saveSinks","payload":[{"id":"x","kind":"script","target":" obs.cmd "},{"id":"y","kind":"webhook","target":"https://example.net/hook"}]}""");

        Assert.Equal([new Uri("https://example.net/hook")], _config.Webhooks);
        Assert.Equal(["obs.cmd"], _config.Scripts);
    }

    [Fact]
    public void Invalid_settings_are_not_applied_and_the_settings_in_force_are_sent_back()
    {
        _hub.Receive("""{"type":"saveSettings","payload":{"gameLanguage":"fr","killMarkerColor":"#00FF00"}}""");

        Assert.Equal("de", _config.GameLanguage);
        Assert.Contains(_posted, p => p.Type == "log" && (string?)p.Payload![0]!["level"] == "ERROR");
        Assert.Contains(_posted, p => p.Type == "settings" && (string?)p.Payload!["gameLanguage"] == "de");
    }

    [Fact]
    public void Corrected_Match_Names_are_saved_trimmed_without_blanks_or_duplicates()
    {
        _hub.Receive("""{"type":"saveSettings","payload":{"matchNames":[" RAPID ROYALE – TRIOS ","","MIRAK-TAL: FLUSSUFER","RAPID ROYALE – TRIOS"]}}""");

        Assert.Equal(["RAPID ROYALE – TRIOS", "MIRAK-TAL: FLUSSUFER"], _config.MatchNames);
    }

    [Fact]
    public void Saved_settings_map_to_the_config()
    {
        _hub.Receive("""{"type":"saveSettings","payload":{"gameLanguage":"en","uiLanguage":"de","theme":"dark","killMarkerColor":"#00FF00","checksPerSecond":7,"matchEndWithoutHudSeconds":90,"diagnosticMode":true,"notifyOnProblems":false,"liveMonitor":false}}""");

        Assert.Equal(("en", "de", "dark", "#00FF00", 7.0, 90.0, true, false),
            (_config.GameLanguage, _config.UiLanguage, _config.Theme, _config.KillMarkerColor, _config.ChecksPerSecond, _config.HudLostAfterSeconds, _config.Diagnostics, _config.NotifyOnProblems));
    }

    [Fact]
    public void Copy_log_hands_the_last_lines_of_the_log_file_to_the_clipboard()
    {
        Directory.CreateDirectory(_data);
        File.WriteAllLines(Path.Combine(_data, "matchpulse.log"), Enumerable.Range(1, 1005).Select(i => $"line {i}"));
        string? copied = null;
        _hub.CopyRequested += text => copied = text;

        _hub.Receive("""{"type":"copyLog","payload":null}""");

        var lines = copied!.Split(Environment.NewLine);
        Assert.Equal(1000, lines.Length);
        Assert.Equal(("line 6", "line 1005"), (lines[0], lines[^1]));
    }

    [Fact]
    public void Saved_picture_source_maps_to_the_config()
    {
        _hub.Receive("""{"type":"saveSettings","payload":{"captureSource":"obsVirtualCamera"}}""");

        Assert.Equal("obsVirtualCamera", _config.CaptureSource);
    }

    [Fact]
    public void Saved_auto_switch_to_the_OBS_Virtual_Camera_maps_to_the_config()
    {
        _hub.Receive("""{"type":"saveSettings","payload":{"autoSwitchToObsCamera":true}}""");
        var on = _config.AutoSwitchToObsCamera;

        _hub.Receive("""{"type":"saveSettings","payload":{"autoSwitchToObsCamera":false}}""");

        Assert.True(on);
        Assert.False(_config.AutoSwitchToObsCamera);
    }

    [Fact]
    public void Partial_save_of_other_settings_after_an_auto_switch_keeps_the_OBS_Virtual_Camera()
    {
        Assert.Equal("windows", _config.CaptureSource);
        Assert.Equal(10, _config.ChecksPerSecond);

        _config = _config with { CaptureSource = "obsVirtualCamera" };
        _hub.SettingsChanged();
        Assert.Equal("obsVirtualCamera", (string?)_posted.Last(p => p.Type == "settings").Payload!["captureSource"]);

        _hub.Receive("""{"type":"saveSettings","payload":{"checksPerSecond":7,"notifyOnProblems":false}}""");

        Assert.Equal("obsVirtualCamera", _config.CaptureSource);
        Assert.Equal(7, _config.ChecksPerSecond);
        Assert.False(_config.NotifyOnProblems);

        var persisted = Config.Load(Path.Combine(_data, "config.json"));
        Assert.Equal("obsVirtualCamera", persisted.CaptureSource);
        Assert.Equal(7, persisted.ChecksPerSecond);
        Assert.False(persisted.NotifyOnProblems);

        var echoed = _posted.Last(p => p.Type == "settings").Payload!;
        Assert.Equal("obsVirtualCamera", (string?)echoed["captureSource"]);
        Assert.Equal(7, (double?)echoed["checksPerSecond"]);
    }

    [Fact]
    public void Diagnostic_snapshots_are_listed_newest_first_and_cleared()
    {
        Directory.CreateDirectory(_diagnostics);
        File.WriteAllText(Path.Combine(_diagnostics, "2026-11-23_12-36-03.184_kill_badge_without_kill_marker.jpg"), "");
        File.WriteAllText(Path.Combine(_diagnostics, "2026-11-23_12-41-05.333_kill_marker_without_kill_badge.jpg"), "");

        var list = _hub.Diagnostics();

        Assert.Equal(["marker_without_skull", "skull_without_marker"], list.Select(d => (string?)d!["kind"]));
        Assert.Equal(new DateTimeOffset(new DateTime(2026, 11, 23, 12, 41, 5, 333, DateTimeKind.Local)), (DateTimeOffset)list[0]!["capturedAt"]!);
        Assert.StartsWith("https://matchpulse.local/diagnostics/2026-11-23_12-41-05.333_", (string?)list[0]!["imageUrl"]);

        _hub.Receive("""{"type":"clearDiagnostics","payload":null}""");
        Assert.Empty(_hub.Diagnostics());
    }

    [Fact]
    public void Live_monitor_switch_saves_the_setting_and_kill_pictures_become_highlights()
    {
        _hub.Receive("""{"type":"setLiveMonitor","payload":{"enabled":true}}""");
        Assert.True(_config.LiveMonitor);

        var kill = new GameEvent("kill", "m1", 2, Start, new Dictionary<string, string>());
        var path = Path.Combine(_data, "kills", KillPictures.FileName(kill, Start.AddSeconds(0.1)));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        _hub.KillPicture(kill, path);

        var posted = _posted.Last(p => p.Type == "killHighlight").Payload!;
        Assert.Equal(("m1", 2), ((string?)posted["matchId"], (int)posted["sequence"]!));
        Assert.StartsWith("https://matchpulse.local/kills/", (string?)posted["imageUrl"]);
        Assert.Equal(posted.ToJsonString(), Assert.Single(_hub.Snapshot()["highlights"]!.AsArray())!.ToJsonString());
    }

    [Fact]
    public void Open_live_window_is_passed_on()
    {
        string? page = null;
        _hub.WindowRequested += p => page = p;

        _hub.Receive("""{"type":"openLiveWindow","payload":null}""");

        Assert.Equal("live", page);
    }

    [Fact]
    public void Log_lines_are_classified_and_capture_failures_become_a_host_problem()
    {
        _hub.Logged(Start, LogLevel.Information, "Game Event {\"type\":\"kill\"}");
        _hub.Logged(Start, LogLevel.Warning, "Capture of monitor 1 failed; retrying");

        var snapshot = _hub.Snapshot();
        Assert.Equal(["EVENT", "WARN"], snapshot["log"]!.AsArray().Select(l => (string?)l!["level"]));
        Assert.Equal(["capture_failed"], snapshot["hostProblems"]!.AsArray().Select(p => (string?)p));
    }

    [Fact]
    public void Match_Note_is_listed_after_the_stream_overlay_with_the_connected_monitors()
    {
        _hub.Monitors = () => [new NoteMonitor("DISPLAY1", new System.Drawing.Rectangle(0, 0, 2560, 1440), true), new NoteMonitor("DISPLAY2", new System.Drawing.Rectangle(2560, 0, 1920, 1080), false)];

        var plugins = _hub.Snapshot()["plugins"]!.AsArray();
        var note = plugins[^1]!;

        Assert.Equal("overlay", (string?)plugins[^2]!["id"]);
        Assert.Equal("matchnote", (string?)note["id"]);
        Assert.False((bool?)note["enabled"]);
        Assert.Equal(("auto", 280, 14, 0.9), ((string?)note["config"]!["monitor"], (int?)note["config"]!["width"], (int?)note["config"]!["fontSize"], (double?)note["config"]!["opacity"]));
        Assert.Equal(["DISPLAY1", "DISPLAY2"], note["monitors"]!.AsArray().Select(m => (string?)m!["id"]));
        Assert.Equal((2, 1920, 1080, false), ((int?)note["monitors"]![1]!["number"], (int?)note["monitors"]![1]!["width"], (int?)note["monitors"]![1]!["height"], (bool?)note["monitors"]![1]!["primary"]));
    }

    [Fact]
    public void Delete_replays_option_goes_to_the_UI_and_is_saved_from_it()
    {
        var defaults = _config.Obs;
        _config = _config with { Obs = defaults with
        {
            Outcomes = [.. defaults.Outcomes.Select(o => o with { Replays = new("delete") })],
        } };
        var obs = () => _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!;
        Assert.False((bool?)obs()["config"]!["deleteReplaysAfterExport"]);

        _hub.Receive("""{"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"","highlightReel":true,"deleteReplaysAfterExport":true},"rules":[]}}""");

        Assert.True(_config.Obs.DeleteReplays);
        Assert.True((bool?)obs()["config"]!["deleteReplaysAfterExport"]);
    }

    [Fact]
    public void Match_Recording_and_its_Outcomes_go_to_the_UI_and_are_saved_from_it()
    {
        var obs = () => _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!["config"]!;
        Assert.Equal((false, "both", 5), ((bool?)obs()["recordMatches"], (string?)obs()["recordGames"], (int?)obs()["killThreshold"]));
        Assert.Equal(("matchpulse", "keep", "", ""), ((string?)obs()["victory"]!["handler"], (string?)obs()["victory"]!["fileAction"], (string?)obs()["victory"]!["folder"], (string?)obs()["victory"]!["shortcut"]));

        _hub.Receive("""
            {"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"",
            "recordMatches":true,"recordGames":"redsec","killThreshold":3,"victorySeconds":30,
            "victory":{"handler":"matchpulse","fileAction":"move","folder":" Wins/{date} ","shortcut":""},
            "kills":{"handler":"obs","fileAction":"keep","folder":"","shortcut":" Ctrl+Alt+F9 "},
            "otherwise":{"handler":"matchpulse","fileAction":"delete","folder":"","shortcut":"","deleteRecording":false,"deleteReplays":true,"deleteHighlight":true}},"rules":[]}}
            """);

        var saved = _config.Obs;
        Assert.Equal((true, "redsec", 3), (saved.RecordMatches, saved.RecordGames, saved.KillThreshold));
        Assert.Equal((30, 30), (saved.VictorySeconds, (int?)obs()["victorySeconds"]));
        Assert.Equal(new ObsOutcome("matchpulse", "move", "Wins/{date}"), saved.Victory);
        Assert.Equal(new ObsOutcome("obs", Shortcut: "Ctrl+Alt+F9"), saved.Kills);
        Assert.Equal(new ObsOutcome("matchpulse", "delete", DeleteRecording: false, DeleteReplays: true, DeleteHighlight: true), saved.Otherwise);
        Assert.Equal((false, true, true), ((bool?)obs()["otherwise"]!["deleteRecording"], (bool?)obs()["otherwise"]!["deleteReplays"], (bool?)obs()["otherwise"]!["deleteHighlight"]));
        Assert.Equal("Ctrl+Alt+F9", (string?)obs()["kills"]!["shortcut"]);
    }

    JsonNode ObsPlugin() => _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "obs")!;

    [Fact]
    public void OBS_settings_in_the_new_schema_go_to_the_UI_and_are_saved_from_it()
    {
        _hub.Receive("""
            {"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"",
            "recording":{"enabled":true,"games":"multiplayer"},"replays":{"enabled":true,"games":"both"},"highlight":{"enabled":true,"games":"redsec"},
            "deleteReplaysAfterExport":false,
            "outcomes":[{"condition":"victory","priority":2,"recording":{"action":"move","folder":"Wins"}},
              {"condition":"defeat","priority":1,"recording":{"action":"delete"},"highlight":{"action":"delete"}},
              {"condition":"otherwise","priority":4,"shortcut":"Ctrl+Alt+F9"},{"condition":"no_end","priority":5},{"condition":"kills","priority":6}],
            "replayTriggers":[{"id":"t1","event":"kill","delaySeconds":1,"fileName":"{kills}"}]},
            "rules":[{"id":"r1","event":"match_started","action":"start_recording"}]}}
            """);

        var saved = _config.Obs;
        Assert.Equal((new ObsMedia(true, "multiplayer"), new ObsMedia(true), new ObsMedia(true, "redsec")), (saved.Recording, saved.Replays, saved.Highlight));
        Assert.Equal(new ObsOutcomeRule("defeat", 1, new("delete"), null, new("delete")), saved.OutcomeRule("defeat"));
        Assert.Equal([new ReplayTrigger("t1", "kill", 1, "{kills}")], saved.ReplayTriggers);
        Assert.Equal("r1", Assert.Single(saved.ActionRules).Id);

        var config = ObsPlugin()["config"]!;
        // Outcomes are merged by condition into the saved ones (kills is not removed by leaving it out, so the payload moves it).
        Assert.Equal(["victory", "kills", "full_match", "defeat", "otherwise", "no_end"], config["outcomes"]!.AsArray().Select(o => (string?)o!["condition"]));
        Assert.Equal(6, saved.OutcomeRule("kills")!.Priority);
        Assert.Equal(("delete", "Ctrl+Alt+F9"), ((string?)config["outcomes"]![3]!["recording"]!["action"], (string?)config["outcomes"]![4]!["shortcut"]));
        // A shortcut alone means OBS ends the recording: ObsSink presses it.
        Assert.Equal(new ObsOutcome("obs", Shortcut: "Ctrl+Alt+F9"), saved.Otherwise);
        Assert.Equal("obs", (string?)config["otherwise"]!["handler"]);
        Assert.Equal(("multiplayer", "{kills}"), ((string?)config["recording"]!["games"], (string?)config["replayTriggers"]![0]!["fileName"]));
        // The legacy keys for the settings window of before, from the new ones.
        Assert.Equal((true, "move", "Wins"), ((bool?)config["recordMatches"], (string?)config["victory"]!["fileAction"], (string?)config["victory"]!["folder"]));
        Assert.Equal("start_recording", (string?)Assert.Single(ObsPlugin()["rules"]!.AsArray())!["action"]);
        Assert.Equal(["save_replay", "start_recording"], ObsPlugin()["legacyRules"]!.AsArray().Select(r => (string?)r!["action"]));
    }

    [Fact]
    public void Game_choice_and_per_game_kill_thresholds_go_to_the_UI_and_are_saved_from_it()
    {
        // A UI patch: the two kill thresholds and the game of one outcome row (a row the saved config does not have is added with a
        // free priority, a row it has is patched by condition).
        _hub.Receive("""
            {"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"",
            "killThresholdRedsec":7,"killThresholdMultiplayer":9,
            "outcomes":[{"condition":"full_match","game":"redsec"}]},"rules":[]}}
            """);

        var saved = _config.Obs;
        Assert.Equal((7, 9), (saved.KillThresholdRedsec, saved.KillThresholdMultiplayer));
        Assert.Equal("redsec", saved.OutcomeRule("full_match")!.Game);

        var config = ObsPlugin()["config"]!;
        Assert.Equal((7, 9), ((int?)config["killThresholdRedsec"], (int?)config["killThresholdMultiplayer"]));
        Assert.Equal("redsec", (string?)config["outcomes"]!.AsArray().First(o => (string?)o!["condition"] == "full_match")!["game"]);

        // The rules-tab save of the kills row sends the whole plugin (editLegacyObs with legacyBase) including both thresholds: they stay.
        var plugin = ObsPlugin().AsObject();
        plugin.Remove("status");
        plugin.Remove("lastError");
        plugin["config"]!["killThresholdRedsec"] = 8;
        _hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = plugin.DeepClone(), ["editLegacyObs"] = true,
            ["legacyBase"] = new JsonObject { ["config"] = new JsonObject { ["host"] = "localhost" } } }.ToJsonString());
        Assert.Equal((8, 9), (_config.Obs.KillThresholdRedsec, _config.Obs.KillThresholdMultiplayer));

        // A patch without the two keys keeps them, like every other key a patch leaves out.
        _hub.Receive("""{"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"killThreshold":6},"rules":[]}}""");
        config = ObsPlugin()["config"]!;
        Assert.Equal((6, 8, 9), ((int?)config["killThreshold"], (int?)config["killThresholdRedsec"], (int?)config["killThresholdMultiplayer"]));
        Assert.Equal("redsec", (string?)config["outcomes"]!.AsArray().First(o => (string?)o!["condition"] == "full_match")!["game"]);
    }

    [Fact]
    public void Old_settings_window_changing_a_legacy_key_keeps_what_only_the_new_schema_says()
    {
        _config = _config with { Obs = new ObsSettings() with { Outcomes = new ObsSettings().WithOutcome(new("defeat", 4, new("delete"))) } };
        var plugin = ObsPlugin().AsObject();
        plugin.Remove("status");
        plugin.Remove("lastError");
        plugin["config"]!["recordMatches"] = true;
        plugin["config"]!["otherwise"]!["fileAction"] = "delete";

        _hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = plugin.DeepClone() }.ToJsonString());

        Assert.True(_config.Obs.RecordMatches);
        Assert.Equal("delete", _config.Obs.OutcomeRule("defeat")!.Recording.Action);
        Assert.Equal(new ObsOutcome(FileAction: "delete"), _config.Obs.Otherwise);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Editing_the_legacy_recording_folder_keeps_the_other_media_moves(bool editLegacyObs)
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            RecordMatches = true,
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Recordings"), new("move", "Replays"), new("move", "Highlights"))),
        } };
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = editLegacyObs;
        plugin["config"]!["otherwise"]!["folder"] = "New recordings";

        SaveObs(plugin);

        var saved = _config.Obs.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "New recordings"), saved.Recording);
        Assert.Equal(new ObsMediaAction("move", "Replays"), saved.Replays);
        Assert.Equal(new ObsMediaAction("move", "Highlights"), saved.Highlight);
    }

    [Fact]
    public void Unchecking_a_legacy_delete_target_keeps_the_other_media_actions()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Recordings"), new("delete"), new("delete"))),
        } };
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = true;
        plugin["config"]!["otherwise"]!["deleteReplays"] = false;

        SaveObs(plugin);

        var saved = _config.Obs.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "Recordings"), saved.Recording);
        Assert.Equal(new ObsMediaAction("keep"), saved.Replays);
        Assert.Equal(new ObsMediaAction("delete"), saved.Highlight);
    }

    /// <summary>What app.js's editPlug sends for OBS: the edited copy, with the copy as it was before the edit as legacyBase.</summary>
    static JsonObject WebEdit(JsonObject shown, Action<JsonNode> edit)
    {
        var plugin = shown.DeepClone().AsObject();
        if (plugin["legacyRules"] is { } legacyRules) plugin["rules"] = legacyRules.DeepClone();
        edit(plugin["config"]!);
        plugin["editLegacyObs"] = true;
        plugin["legacyBase"] = new JsonObject { ["config"] = shown["config"]!.DeepClone(), ["rules"] = plugin["rules"]!.DeepClone() };
        return plugin;
    }

    static JsonObject WithoutWebKeys(JsonObject plugin)
    {
        var copy = plugin.DeepClone().AsObject();
        foreach (var key in new[] { "editLegacyObs", "legacyBase", "status", "lastError" }) copy.Remove(key);
        return copy;
    }

    [Theory]
    [InlineData(false)] // the window keeps its own edited copy (no echo received yet)
    [InlineData(true)]  // the window took the plugin echoed after the first save
    public void Unchecking_a_legacy_replay_delete_then_changing_the_host_keeps_the_recording_move(bool useEcho)
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            // The replay folder is not shown by the old window: unchecking the delete must not lose it.
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Aufnahmen"), new("delete", "Replay-Archiv"))),
        } };
        var shown = ObsSnapshotPayload();

        var first = WebEdit(shown, c => c["otherwise"]!["deleteReplays"] = false);
        SaveObs(first.DeepClone().AsObject());

        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), _config.Obs.OutcomeRule("otherwise")!.Recording);
        Assert.Equal(new ObsMediaAction("keep", "Replay-Archiv"), _config.Obs.OutcomeRule("otherwise")!.Replays);
        var echo = _posted.Last(p => p.Type == "plugin").Payload!.AsObject();
        Assert.Equal("move", (string?)echo["config"]!["otherwise"]!["fileAction"]);
        var nextShown = useEcho ? WithoutWebKeys(echo) : WithoutWebKeys(first);

        SaveObs(WebEdit(nextShown, c => c["host"] = "obs-pc"));

        var saved = _config.Obs;
        Assert.Equal("obs-pc", saved.Host);
        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), saved.OutcomeRule("otherwise")!.Recording);
        Assert.Equal(new ObsMediaAction("keep", "Replay-Archiv"), saved.OutcomeRule("otherwise")!.Replays);
        Assert.Equal(new ObsMediaAction("keep"), saved.OutcomeRule("otherwise")!.Highlight);
    }

    [Fact]
    public void Web_switching_the_recording_to_delete_and_back_to_move_keeps_its_folder()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with { Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Aufnahmen"))) } };
        var shown = WithoutWebKeys(ObsSnapshotPayload());

        foreach (var edit in new Action<JsonNode>[] { c => c["otherwise"]!["fileAction"] = "delete", c => c["otherwise"]!["fileAction"] = "move" })
        {
            var plugin = WebEdit(shown, edit);
            SaveObs(plugin.DeepClone().AsObject());
            shown = WithoutWebKeys(plugin);
            Assert.Equal("Aufnahmen", _config.Obs.OutcomeRule("otherwise")!.Recording.Folder);
        }

        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), _config.Obs.OutcomeRule("otherwise")!.Recording);
    }

    [Fact]
    public void Successive_partial_payloads_change_only_what_each_one_sends()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Enabled = true, Host = "localhost", Port = 4455, Password = "secret", ClipSeconds = 12, ReelFolder = "Reels", KillThreshold = 7, VictorySeconds = 20,
            Recording = new(true, "redsec"), Replays = new(true, "both"), Highlight = new(true, "multiplayer"),
            Rules = [new("r1", "kill", "start_replay_buffer"), new("r2", "kill", "save_replay", "{kills}")],
            Outcomes = obs.WithOutcome(new("victory", 1, new("move", "Siege"), new("keep", "Replay-Archiv"), new("keep", "Highlights"), "")),
        } };
        var before = _config.Obs;

        // Each save sends one setting only, without reloading in between.
        foreach (var config in new[]
        {
            """{"outcomes":[{"condition":"victory","replays":{"action":"move","folder":"Replays/{date}"}}]}""",
            """{"outcomes":[{"condition":"victory","highlight":{"folder":"Best"}}]}""",
            """{"outcomes":[{"condition":"victory","recording":{"action":"delete"}}]}""",
            """{"highlight":{"games":"both"}}""",
            """{"host":"obs-pc"}""",
        })
            SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse(config) });

        var saved = _config.Obs;
        Assert.DoesNotContain(_posted, p => p.Type == "log" && ((string?)p.Payload![0]!["message"])?.StartsWith("Settings not saved") == true);
        Assert.Equal("obs-pc", saved.Host);
        Assert.Equal((true, 4455, "secret", 12d, "Reels", 7, 20), (saved.Enabled, saved.Port, saved.Password, saved.ClipSeconds, saved.ReelFolder, saved.KillThreshold, saved.VictorySeconds));
        Assert.Equal((new ObsMedia(true, "redsec"), new ObsMedia(true, "both"), new ObsMedia(true, "both")), (saved.Recording, saved.Replays, saved.Highlight));
        Assert.Equal(before.ReplayTriggers, saved.ReplayTriggers);
        Assert.Equal(before.ActionRules, saved.ActionRules);
        Assert.Equal(before.Rules.Select(r => r.Id), saved.Rules.Select(r => r.Id));
        var victory = saved.OutcomeRule("victory")!;
        Assert.Equal(new ObsMediaAction("delete", "Siege"), victory.Recording);
        Assert.Equal(new ObsMediaAction("move", "Replays/{date}"), victory.Replays);
        Assert.Equal(new ObsMediaAction("keep", "Best"), victory.Highlight);
        Assert.Equal(1, victory.Priority);
        // The outcomes the payloads do not name stay as they were.
        Assert.Equal(before.Outcomes.Where(o => o.Condition != "victory"), saved.Outcomes.Where(o => o.Condition != "victory"));
    }

    [Fact]
    public void Mode_patches_keep_other_modes_and_the_other_media_unchanged()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Host = "obs-pc", Highlight = new(true), DeleteReplaysAfterExport = true,
            ModeOutcomes = [new ObsOutcomeRule("kills", 2, Recording: new("move", "Wins"), Replays: new("delete", "Replay-Archiv")) { Game = "redsec" }],
        } };
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse(
            """{"modeOutcomes":[{"game":"redsec","condition":"kills","replays":{"action":"keep"}},{"game":"multiplayer","condition":"kills","replays":{"action":"delete"}}],"deleteReplaysAfterExportRedsec":false,"victorySecondsRedsec":22}""") });

        var saved = Config.Load(Path.Combine(_data, "config.json")).Obs;
        Assert.Equal(new ObsMediaAction("keep", "Replay-Archiv"), saved.ModeOutcome("redsec", "kills").Replays);
        Assert.Equal(new ObsMediaAction("move", "Wins"), saved.ModeOutcome("redsec", "kills").Recording);
        Assert.Equal("delete", saved.ModeOutcome("multiplayer", "kills").Replays.Action);
        Assert.Null(saved.DeleteReplaysAfterExportMultiplayer);
        Assert.False(saved.DeleteReplaysAfterExportRedsec);
        Assert.Equal(22, saved.VictorySecondsRedsec);
        Assert.Equal(15, saved.VictorySecondsMultiplayer);
    }

    [Fact]
    public void Legacy_partial_payload_switching_on_the_recording_keeps_its_games()
    {
        _config = _config with { Obs = new ObsSettings() with { Host = "obs-pc", Recording = new(false, "redsec"), Highlight = new(true, "multiplayer") } };

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"recordMatches":true}""") });

        Assert.Equal(new ObsMedia(true, "redsec"), _config.Obs.Recording);
        Assert.Equal(new ObsMedia(true, "multiplayer"), _config.Obs.Highlight);
        Assert.Equal("obs-pc", _config.Obs.Host);

        // The other legacy switches change only their own part too.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"highlightReel":false}""") });

        Assert.Equal(new ObsMedia(false, "multiplayer"), _config.Obs.Highlight);
        Assert.Equal(new ObsMedia(true, "redsec"), _config.Obs.Recording);
    }

    [Fact]
    public void Web_switching_the_recording_to_move_keeps_the_replays_deleted_and_both_folders()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("keep", "Aufnahmen"), new("delete", "Replay-Archiv"), new("keep", "Highlights"))),
        } };

        // What the web outcome row sends for its Full Recording select (app.js saveObsMedia): that medium's action only.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"outcomes":[{"condition":"otherwise","recording":{"action":"move"}}]}""") });

        var otherwise = _config.Obs.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), otherwise.Recording);
        Assert.Equal(new ObsMediaAction("delete", "Replay-Archiv"), otherwise.Replays);
        Assert.Equal(new ObsMediaAction("keep", "Highlights"), otherwise.Highlight);
        // The window gets each medium's own action back, not one shared value.
        var shown = _posted.Last(p => p.Type == "plugin").Payload!["config"]!["outcomes"]!.AsArray().Single(o => (string?)o!["condition"] == "otherwise")!;
        Assert.Equal(("move", "Aufnahmen"), ((string?)shown["recording"]!["action"], (string?)shown["recording"]!["folder"]));
        Assert.Equal(("delete", "Replay-Archiv"), ((string?)shown["replays"]!["action"], (string?)shown["replays"]!["folder"]));

        // Then the replays' folder alone: the recording stays a move.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"outcomes":[{"condition":"otherwise","replays":{"folder":"Archiv"}}]}""") });

        otherwise = _config.Obs.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), otherwise.Recording);
        Assert.Equal(new ObsMediaAction("delete", "Archiv"), otherwise.Replays);
    }

    [Theory]
    [InlineData("otherwise")]
    [InlineData("no_end")]
    public void Payload_naming_an_outcome_twice_is_rejected_and_keeps_the_saved_settings(string condition)
    {
        _config = _config with { Obs = new ObsSettings() with { Host = "obs-pc" } };
        var before = _config.Obs;

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse(
            $$"""{"host":"other","outcomes":[{"condition":"{{condition}}","priority":4},{"condition":"{{condition}}","priority":6}]}""") });

        Assert.Same(before, _config.Obs);
        Assert.Contains(_posted, p => p.Type == "log"
            && ((string?)p.Payload![0]!["message"])?.Contains($"Settings not saved: there is more than one OBS outcome '{condition}'") == true);
    }

    [Fact]
    public void Legacy_partial_payload_with_only_the_otherwise_folder_keeps_the_move()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Host = "obs-pc",
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Aufnahmen"), new("delete", "Replay-Archiv"), new("keep", "Highlights"))),
        } };

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"otherwise":{"folder":"Neu"}}""") });

        Assert.DoesNotContain(_posted, p => p.Type == "log" && ((string?)p.Payload![0]!["message"])?.StartsWith("Settings not saved") == true);
        var otherwise = _config.Obs.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "Neu"), otherwise.Recording);
        Assert.Equal(new ObsMediaAction("delete", "Replay-Archiv"), otherwise.Replays);
        Assert.Equal(new ObsMediaAction("keep", "Highlights"), otherwise.Highlight);
        Assert.Equal("obs-pc", _config.Obs.Host);
    }

    [Fact]
    public void Web_media_patches_add_victory_then_kills_with_free_priorities()
    {
        _config = _config with { Obs = new ObsSettings { Outcomes = [new("otherwise", 4), new("no_end", 5)] } };

        // What app.js saveObsMedia sends for an outcome row that has no saved outcome yet: no priority.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"outcomes":[{"condition":"victory","recording":{"action":"move","folder":"Victory"}}]}""") });
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse("""{"outcomes":[{"condition":"kills","replays":{"action":"delete"}}]}""") });

        Assert.DoesNotContain(_posted, p => p.Type == "log" && ((string?)p.Payload![0]!["message"])?.StartsWith("Settings not saved") == true);
        var saved = _config.Obs;
        var victory = saved.OutcomeRule("victory")!;
        var kills = saved.OutcomeRule("kills")!;
        Assert.Equal(new ObsMediaAction("move", "Victory"), victory.Recording);
        Assert.Equal(new ObsMediaAction("delete"), kills.Replays);
        // Free and before otherwise/no_end, so they are checked first.
        Assert.Equal(saved.Outcomes.Count, saved.Outcomes.Select(o => o.Priority).Distinct().Count());
        Assert.All(new[] { victory, kills }, o => Assert.InRange(o.Priority, 1, 3));
        Assert.Equal((4, 5), (saved.OutcomeRule("otherwise")!.Priority, saved.OutcomeRule("no_end")!.Priority));
    }

    [Fact]
    public void Automatic_priority_respects_explicit_priorities_in_the_same_patch()
    {
        _config = _config with { Obs = new ObsSettings { Outcomes = [new("otherwise", 1), new("no_end", int.MaxValue)] } };

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = JsonNode.Parse(
            """{"outcomes":[{"condition":"victory","recording":{"action":"delete"}},{"condition":"kills","priority":0}]}""") });

        Assert.Equal(-1, _config.Obs.OutcomeRule("victory")!.Priority);
        Assert.Equal(0, _config.Obs.OutcomeRule("kills")!.Priority);
    }

    [Theory]
    [InlineData("deleteReplaysAfterExport")]
    [InlineData("deleteReplays")]
    public void Web_export_cleanup_keeps_the_configured_replay_action_for_non_exports(string key)
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Host = "obs-pc", Highlight = new(true), Replays = new(true),
            Outcomes = [.. obs.Outcomes.Select(o => o.Condition == "kills" ? o with { Replays = new("keep", "Replay-Archiv") } : o with { Replays = new("delete") })],
        } };
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { [key] = true } });

        Assert.True(_config.Obs.DeleteReplaysAfterExport);
        Assert.True(Config.Load(path).Obs.DeleteReplaysAfterExport);
        Assert.Equal(new ObsMediaAction("keep", "Replay-Archiv"), _config.Obs.OutcomeRule("kills")!.Replays);
    }

    [Fact]
    public void Web_export_cleanup_is_allowed_when_the_no_end_Outcome_skips_the_highlight()
    {
        _config = _config with { Obs = new ObsSettings
        {
            Highlight = new(true), Replays = new(true),
            Outcomes =
            [
                new("otherwise", 4, Replays: new("keep"), Highlight: new("delete")),
                new("no_end", 5, Replays: new("keep"), Highlight: new("delete")),
            ],
        } };
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { ["deleteReplaysAfterExport"] = true } });

        Assert.True(_config.Obs.DeleteReplaysAfterExport);
        Assert.True(Config.Load(path).Obs.DeleteReplaysAfterExport);
        Assert.Equal("keep", _config.Obs.OutcomeRule("no_end")!.Replays.Action);
        Assert.True((bool?)_posted.Last(p => p.Type == "plugin").Payload!["config"]!["deleteReplaysAfterExport"]);
    }

    [Fact]
    public void The_delete_permanently_switch_is_saved_and_echoed_back()
    {
        _config = _config with { Obs = new ObsSettings { Host = "obs-pc" } };
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);
        Assert.False((bool?)_hub.Snapshot()["plugins"]!.AsArray().Single(p => (string?)p!["id"] == "obs")!["config"]!["deletePermanently"]);

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { ["deletePermanently"] = true } });

        Assert.True(_config.Obs.DeletePermanently);
        Assert.True(Config.Load(path).Obs.DeletePermanently);
        Assert.True((bool?)_posted.Last(p => p.Type == "plugin").Payload!["config"]!["deletePermanently"]);

        // A later save of another OBS setting keeps it: the settings window rebuilds the settings key by key.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { ["clipSeconds"] = 20 } });

        Assert.True(_config.Obs.DeletePermanently);
        Assert.True(Config.Load(path).Obs.DeletePermanently);
        Assert.Equal(20, _config.Obs.ClipSeconds);
    }

    [Fact]
    public void The_delete_permanently_switch_can_be_turned_off_again()
    {
        _config = _config with { Obs = new ObsSettings { DeletePermanently = true } };
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);

        // A patch without the key leaves the saved value alone.
        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { ["host"] = "other-pc" } });
        Assert.True(_config.Obs.DeletePermanently);

        SaveObs(new JsonObject { ["id"] = "obs", ["config"] = new JsonObject { ["deletePermanently"] = false } });
        Assert.False(_config.Obs.DeletePermanently);
        Assert.False(Config.Load(path).Obs.DeletePermanently);
    }

    [Fact]
    public void A_legacy_settings_window_does_not_overwrite_the_delete_permanently_switch()
    {
        _config = _config with { Obs = new ObsSettings { DeletePermanently = true } };
        var path = Path.Combine(_data, "config.json");
        _config.Save(path);

        // The legacy window sends its own copy of every key; its snapshot of before has no such switch.
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = true;
        plugin["config"]!["deletePermanently"] = false;

        SaveObs(plugin);

        Assert.True(_config.Obs.DeletePermanently);
        Assert.True(Config.Load(path).Obs.DeletePermanently);
    }

    [Fact]
    public void Successive_web_edits_from_a_stale_copy_change_only_the_media_each_edit_touches()
    {
        var obs = new ObsSettings();
        _config = _config with { Obs = obs with
        {
            Outcomes = obs.WithOutcome(new("otherwise", 5, new("move", "Aufnahmen"), new("delete"), new("move", "Highlights"))),
        } };
        // The window never takes the echo: each edit starts from its own previous copy.
        var shown = WithoutWebKeys(ObsSnapshotPayload());
        foreach (var edit in new Action<JsonNode>[]
        {
            c => c["otherwise"]!["deleteReplays"] = false,
            c => c["host"] = "obs-pc",
            c => c["otherwise"]!["deleteHighlight"] = true,
            c => c["port"] = 4456,
            c => c["recordMatches"] = true,
        })
        {
            var plugin = WebEdit(shown, edit);
            SaveObs(plugin.DeepClone().AsObject());
            shown = WithoutWebKeys(plugin);
        }

        var saved = _config.Obs;
        Assert.Equal(("obs-pc", 4456, true), (saved.Host, saved.Port, saved.RecordMatches));
        var otherwise = saved.OutcomeRule("otherwise")!;
        Assert.Equal(new ObsMediaAction("move", "Aufnahmen"), otherwise.Recording);
        Assert.Equal(new ObsMediaAction("keep"), otherwise.Replays);
        // Only the action changed: the move folder stays saved for when the highlight is moved again.
        Assert.Equal(new ObsMediaAction("delete", "Highlights"), otherwise.Highlight);
    }

    [Fact]
    public void New_schema_with_an_outcome_moving_replays_deleted_after_the_highlight_video_is_not_saved()
    {
        _hub.Receive("""
            {"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"",
            "highlight":{"enabled":true,"games":"both"},"deleteReplaysAfterExport":true,
            "outcomes":[{"condition":"otherwise","priority":1,"replays":{"action":"move","folder":"Kept"}},{"condition":"no_end","priority":2}]},"rules":[]}}
            """);

        Assert.False(_config.Obs.Enabled);
        Assert.False(_config.Obs.DeleteReplaysAfterExport);
    }

    JsonObject ObsSnapshotPayload()
    {
        var plugin = ObsPlugin().DeepClone().AsObject();
        plugin.Remove("status");
        plugin.Remove("lastError");
        return plugin;
    }

    void SaveObs(JsonObject plugin) => _hub.Receive(new JsonObject { ["type"] = "savePlugin", ["payload"] = plugin }.ToJsonString());

    [Fact]
    public void Snapshot_changed_only_in_the_new_schema_is_saved_although_it_sends_the_legacy_keys_back_unchanged()
    {
        _config = _config with { Obs = new ObsSettings(Enabled: true, Rules: [new("r1", "kill", "start_replay_buffer"), new("r2", "kill", "save_replay")]) };
        var plugin = ObsSnapshotPayload();
        var config = plugin["config"]!;
        config["outcomes"]!.AsArray().First(o => (string?)o!["condition"] == "otherwise")!["recording"] = new JsonObject { ["action"] = "move", ["folder"] = "Other" };
        config["replayTriggers"]!.AsArray().Add(new JsonObject { ["id"] = "t2", ["event"] = "death", ["delaySeconds"] = 1, ["fileName"] = "" });
        plugin["rules"]!.AsArray().Add(new JsonObject { ["id"] = "r3", ["event"] = "death", ["action"] = "stop_replay_buffer" });
        config["recording"]!["enabled"] = true;
        config["deleteReplaysAfterExport"] = true;
        Assert.Equal("keep", (string?)config["otherwise"]!["fileAction"]); // the legacy copy, sent back as it was

        SaveObs(plugin);

        var saved = _config.Obs;
        Assert.Equal(new ObsMediaAction("move", "Other"), saved.OutcomeRule("otherwise")!.Recording);
        Assert.Equal(new ObsOutcome("matchpulse", "move", "Other"), saved.Otherwise);
        Assert.Equal(["r2", "t2"], saved.ReplayTriggers.Select(t => t.Id));
        Assert.Equal((true, true), (saved.RecordMatches, saved.DeleteReplays));
        // The original start/save order survives, and both new rules are appended.
        Assert.Equal(["r1", "r2", "t2", "r3"], saved.Rules.Select(r => r.Id));
    }

    [Fact]
    public void Old_settings_window_switching_off_delete_replays_of_a_migrated_config_ends_that_cleanup()
    {
        Directory.CreateDirectory(_data);
        var path = Path.Combine(_data, "legacy.json");
        File.WriteAllText(path, """
            { "webhooks": [], "obs": { "highlightReel": true, "deleteReplays": true,
              "kills": { "fileAction": "delete", "deleteRecording": false, "deleteReplays": true } } }
            """);
        try { _config = Config.Load(path); }
        finally { File.Delete(path); }
        Assert.All(_config.Obs.Outcomes.Where(o => o.Condition != "kills"), o => Assert.Equal("keep", o.Replays.Action));
        var plugin = ObsSnapshotPayload();
        plugin["config"]!["deleteReplays"] = false; // what app.js changes

        SaveObs(plugin);

        Assert.False(_config.Obs.DeleteReplaysAfterExport);
        Assert.False(_config.Obs.Otherwise.DeletesMedia);
        // A replay delete the Outcome asked for itself goes on.
        Assert.Equal(new ObsOutcome("matchpulse", "delete", DeleteRecording: false, DeleteReplays: true), _config.Obs.Kills);
    }

    [Fact]
    public void Old_settings_window_can_uncheck_the_outcome_replay_delete_without_turning_off_export_cleanup()
    {
        Directory.CreateDirectory(_data);
        var path = Path.Combine(_data, "config.json");
        File.WriteAllText(path, """
            { "webhooks": [], "obs": { "highlightReel": true, "deleteReplays": true,
              "otherwise": { "fileAction": "delete", "deleteRecording": false, "deleteReplays": true } } }
            """);
        _config = Config.Load(path);
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = true;
        var otherwise = plugin["config"]!["otherwise"]!;
        Assert.True((bool?)otherwise["deleteReplays"]);
        // app.js sends the changed checkbox and leaves the legacy file action and new fields as they were.
        otherwise["deleteReplays"] = false;

        SaveObs(plugin);

        var saved = Config.Load(path).Obs;
        Assert.True(saved.Highlight.Enabled);
        Assert.True(saved.DeleteReplaysAfterExport);
        Assert.False(saved.Otherwise.DeletesMedia);
        Assert.Equal(new ObsMediaAction("keep", InheritExportCleanup: true), saved.OutcomeRule("otherwise")!.Replays);
        var snapshot = ObsSnapshotPayload();
        Assert.True((bool?)snapshot["config"]!["deleteReplays"]);
        Assert.False((bool?)snapshot["config"]!["otherwise"]!["deleteReplays"]);
    }

    [Fact]
    public void Explicitly_keeping_replays_preserves_the_migrated_export_cleanup()
    {
        Directory.CreateDirectory(_data);
        var path = Path.Combine(_data, "config.json");
        File.WriteAllText(path, """
            { "webhooks": [], "obs": { "highlightReel": true, "deleteReplays": true,
              "otherwise": { "fileAction": "delete", "deleteRecording": false, "deleteReplays": true } } }
            """);
        Config.Load(path).Save(path);
        _config = Config.Load(path);
        var plugin = ObsSnapshotPayload();
        var otherwise = plugin["config"]!["outcomes"]!.AsArray().First(o => (string?)o!["condition"] == "otherwise")!;
        otherwise["replays"]!["action"] = "keep";

        SaveObs(plugin);

        Assert.True(_config.Obs.DeleteReplaysAfterExport);
        Assert.Equal("keep", _config.Obs.OutcomeRule("otherwise")!.Replays.Action);
        Assert.Equal("keep", Config.Load(path).Obs.OutcomeRule("otherwise")!.Replays.Action);
    }

    [Fact]
    public void Successive_web_edits_preserve_earlier_edits_and_new_schema_settings()
    {
        var defaults = _config.Obs;
        _config = _config with { Obs = defaults with
        {
            Replays = new(true, "redsec"),
            Outcomes = [.. defaults.Outcomes.Select(o => o with { Replays = new("delete") })],
        } };
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = true;
        var config = plugin["config"]!;
        config["recordMatches"] = true;
        SaveObs(plugin.DeepClone().AsObject());

        // app.js keeps the legacy edits locally and sends the original new fields again.
        Assert.False((bool?)config["recording"]!["enabled"]);
        config["highlightReel"] = true;
        config["deleteReplays"] = true;
        SaveObs(plugin);

        Assert.True(_config.Obs.RecordMatches);
        Assert.True(_config.Obs.Highlight.Enabled);
        Assert.True(_config.Obs.DeleteReplaysAfterExport);
        Assert.Equal(new ObsMedia(true, "redsec"), _config.Obs.Replays);
    }

    [Fact]
    public void Web_edit_can_add_an_optional_outcome_when_its_default_priority_is_already_used()
    {
        _config = _config with { Obs = new ObsSettings { Outcomes = [new("otherwise", 1), new("no_end", 2)] } };
        var plugin = ObsSnapshotPayload();
        plugin["editLegacyObs"] = true;
        plugin["config"]!["victory"]!["fileAction"] = "delete";

        SaveObs(plugin);

        Assert.Equal(3, _config.Obs.OutcomeRule("victory")!.Priority);
        Assert.Equal(new ObsOutcome(FileAction: "delete"), _config.Obs.Victory);
    }

    [Fact]
    public void Saving_the_Match_Note_keeps_its_position()
    {
        _config = _config with { MatchNote = new MatchNoteSettings(X: 0.25, Y: 0.75) };

        _hub.Receive("""{"type":"savePlugin","payload":{"id":"matchnote","enabled":true,"config":{"monitor":"DISPLAY2","width":400,"fontSize":20,"opacity":0.5}}}""");

        Assert.Equal(new MatchNoteSettings(true, "DISPLAY2", 0.25, 0.75, 400, 20, 0.5), _config.MatchNote);
    }

    [Fact]
    public void Turning_the_Match_Note_on_or_off_sends_its_status()
    {
        _hub.Receive("""{"type":"savePlugin","payload":{"id":"matchnote","enabled":true,"config":{"monitor":"auto","width":280,"fontSize":14,"opacity":0.9}}}""");
        _hub.Receive("""{"type":"savePlugin","payload":{"id":"matchnote","enabled":false,"config":{"monitor":"auto","width":280,"fontSize":14,"opacity":0.9}}}""");

        Assert.Equal(["ready", "disconnected"], _posted.Where(p => p.Type == "pluginStatus" && (string?)p.Payload!["id"] == "matchnote").Select(p => (string?)p.Payload!["status"]));
    }

    const string ObsWithReel = """{"type":"savePlugin","payload":{"id":"obs","enabled":true,"config":{"host":"localhost","port":4455,"password":"","highlightReel":true,"clipSeconds":10,"reelFolder":""},"rules":[]}}""";

    JsonNode?[] Ffmpeg() => [.. _posted.Where(p => p.Type == "ffmpeg").Select(p => p.Payload)];

    [Fact]
    public void Turning_the_highlight_video_on_sends_whether_ffmpeg_is_there()
    {
        _hub.FindFfmpeg = () => null;
        _hub.FindWinget = () => @"C:\winget.exe";

        _hub.Receive(ObsWithReel);
        _hub.Receive(ObsWithReel); // already on: no second check

        var state = Assert.Single(Ffmpeg())!;
        Assert.Equal((false, true, null), ((bool?)state["found"], (bool?)state["winget"], (string?)state["error"]));
    }

    [Fact]
    public void Check_ffmpeg_sends_its_state()
    {
        _hub.FindFfmpeg = () => @"C:\ffmpeg.exe";
        _hub.FindWinget = () => null;

        _hub.Receive("""{"type":"checkFfmpeg","payload":null}""");

        var state = Assert.Single(Ffmpeg())!;
        Assert.Equal((true, false), ((bool?)state["found"], (bool?)state["winget"]));
    }

    [Fact]
    public void Install_ffmpeg_runs_winget_and_then_checks_again()
    {
        string? ran = null;
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = winget => { ran = winget; _hub.FindFfmpeg = () => @"C:\ffmpeg.exe"; return Task.FromResult(0); };

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        Assert.Equal(@"C:\winget.exe", ran);
        var state = Ffmpeg().Last()!;
        Assert.Equal((true, false, null), ((bool?)state["found"], (bool?)state["installing"], (string?)state["error"]));
    }

    [Fact]
    public void A_failed_install_sends_an_error()
    {
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => Task.FromResult(1);

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        var state = Ffmpeg().Last()!;
        Assert.False((bool?)state["found"]);
        Assert.Contains("code 1", (string?)state["error"]);
        Assert.Contains("Download: offline", (string?)state["error"]);
    }

    [Fact]
    public void When_winget_fails_ffmpeg_is_downloaded()
    {
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => Task.FromResult(-1978335217); // 0x8A15000F: the winget source is broken
        _hub.DownloadFfmpeg = () => { _hub.FindFfmpeg = () => @"C:\ffmpeg.exe"; return Task.CompletedTask; };

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        var state = Ffmpeg().Last()!;
        Assert.Equal((true, false, null), ((bool?)state["found"], (bool?)state["installing"], (string?)state["error"]));
    }

    [Fact]
    public void Without_winget_ffmpeg_is_downloaded_and_winget_is_not_started()
    {
        var ran = false;
        _hub.FindWinget = () => null;
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => { ran = true; return Task.FromResult(0); };
        _hub.DownloadFfmpeg = () => { _hub.FindFfmpeg = () => @"C:\ffmpeg.exe"; return Task.CompletedTask; };

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        Assert.False(ran);
        Assert.Equal((true, null), ((bool?)Ffmpeg().Last()!["found"], (string?)Ffmpeg().Last()!["error"]));
    }

    [Fact]
    public void When_winget_works_nothing_is_downloaded()
    {
        var downloaded = false;
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => { _hub.FindFfmpeg = () => @"C:\ffmpeg.exe"; return Task.FromResult(0); };
        _hub.DownloadFfmpeg = () => { downloaded = true; return Task.CompletedTask; };

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        Assert.False(downloaded);
    }

    [Fact]
    public void An_install_that_throws_still_ends_with_an_error()
    {
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => throw new IOException("winget did not start.");

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");

        var state = Ffmpeg().Last()!;
        Assert.Equal((false, "winget did not start. Download: offline"), ((bool?)state["installing"], (string?)state["error"]));
    }

    [Fact]
    public void While_ffmpeg_installs_a_second_install_is_ignored_and_checks_report_it_as_running()
    {
        var runs = 0;
        var winget = new TaskCompletionSource<int>();
        _hub.FindWinget = () => @"C:\winget.exe";
        _hub.FindFfmpeg = () => null;
        _hub.RunWinget = _ => { runs++; return winget.Task; };

        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");
        _hub.Receive("""{"type":"installFfmpeg","payload":null}""");
        _hub.Receive("""{"type":"checkFfmpeg","payload":null}""");

        Assert.Equal(1, runs);
        Assert.All(Ffmpeg(), state => Assert.True((bool?)state!["installing"]));
        winget.SetResult(0);
        Assert.False((bool?)Ffmpeg().Last()!["installing"]);
    }

    [Fact]
    public void Set_position_opens_the_preview_and_Done_saves_where_it_was_dragged()
    {
        var preview = new List<bool>();
        _hub.MatchNotePreview += preview.Add;

        _hub.Receive("""{"type":"matchNotePreview","payload":null}""");
        _hub.MatchNoteMoved(null, 0.1, 0.6);
        _hub.Receive("""{"type":"matchNoteDone","payload":null}""");

        Assert.Equal([true, false], preview);
        Assert.Equal(("auto", 0.1, 0.6), (_config.MatchNote.Monitor, _config.MatchNote.X, _config.MatchNote.Y));
    }

    [Fact]
    public void Done_after_dragging_to_another_monitor_saves_that_monitor()
    {
        _hub.Receive("""{"type":"matchNotePreview","payload":null}""");
        _hub.MatchNoteMoved("DISPLAY2", 0.1, 0.6);
        _hub.Receive("""{"type":"matchNoteDone","payload":null}""");

        Assert.Equal(("DISPLAY2", 0.1, 0.6), (_config.MatchNote.Monitor, _config.MatchNote.X, _config.MatchNote.Y));
    }

    [Fact]
    public void A_reloaded_window_closes_the_preview()
    {
        var preview = new List<bool>();
        _hub.MatchNotePreview += preview.Add;

        _hub.Receive("""{"type":"matchNotePreview","payload":null}""");
        _hub.Receive("""{"type":"ready","payload":null}""");

        Assert.Equal([true, false], preview);
    }

    [Fact]
    public void Saving_a_WLED_device_keeps_every_field_of_its_steady_light()
    {
        var steady = new SteadyLightSettings { Mode = "health", DeadBrightness = 60 };
        _config = _config with { Wled = new WledSettings(true, [new WledDevice("d1", "Desk", "wled.lan", [new WledRule("r1", "kill", "on")], steady)]) };
        var plugin = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "wled")!;

        _hub.Receive($$"""{"type":"savePlugin","payload":{{plugin.ToJsonString()}}}""");

        var device = Assert.Single(_config.Wled.Devices);
        Assert.Equal(("d1", "Desk", "wled.lan"), (device.Id, device.Name, device.Host));
        Assert.Equal("health", device.Steady.Mode);
        Assert.Equal(steady.Spectrum, device.Steady.Spectrum);
        Assert.Equal(steady.Health, device.Steady.Health);
        Assert.Equal(("#FFFFFF", 60), (device.Steady.DeadColor, device.Steady.DeadBrightness));
        Assert.Equal([new WledRule("r1", "kill", "on")], device.Rules);
    }

    [Fact]
    public void Saving_a_Hue_bridge_keeps_every_field_of_its_steady_light_and_never_sees_the_app_key()
    {
        var steady = new SteadyLightSettings { Mode = "health", DeadBrightness = 60 };
        _config = _config with { Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.lan", "key", [new HueRule("r1", "kill", "on")], steady, "2")]) };
        var plugin = _hub.Snapshot()["plugins"]!.AsArray().First(p => (string?)p!["id"] == "hue")!;
        var device = Assert.Single(plugin["devices"]!.AsArray());

        Assert.DoesNotContain("key", plugin.ToJsonString()); // the app key stays in the host
        Assert.Equal("2", (string?)device!["steadyGroup"]!);
        Assert.Equal(true, (bool?)device["paired"]!);
        Assert.Equal("health", (string?)device["steady"]!["mode"]!);

        _hub.Receive($$"""{"type":"savePlugin","payload":{{plugin.ToJsonString()}}}""");

        var bridge = Assert.Single(_config.Hue.Bridges);
        Assert.Equal("b1", bridge.Id);
        Assert.Equal("Bridge", bridge.Name);
        Assert.Equal("hue.lan", bridge.Host);
        Assert.Equal("key", bridge.AppKey); // kept while the address stays
        Assert.Equal("2", bridge.SteadyGroup);
        Assert.Equal("health", bridge.Steady.Mode);
        Assert.Equal(steady.Spectrum, bridge.Steady.Spectrum);
        Assert.Equal(steady.Health, bridge.Steady.Health);
        Assert.Equal("#FFFFFF", bridge.Steady.DeadColor);
        Assert.Equal(60, bridge.Steady.DeadBrightness);
        Assert.Equal([new HueRule("r1", "kill", "on")], bridge.Rules);
    }

    [Fact]
    public void Saving_a_device_keeps_its_sectors_the_plate_colour_and_the_rule_targets()
    {
        var steady = new SteadyLightSettings
        {
            Mode = "sectors",
            PlateColor = "#123456",
            Sectors = [new SteadySector("health", "health", 1, 10), new SteadySector("plates", "plate1", 11, 30)],
        };
        _config = _config with
        {
            Wled = new WledSettings(true, [new WledDevice("d1", "Desk", "wled.lan", [new WledRule("r1", "kill", "flash", Target: "plates")], steady)]),
            Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.lan", "key",
                [new HueRule("r2", "death", "flash", "1", Target: "health")], steady, "0")]),
        };
        var plugins = _hub.Snapshot()["plugins"]!.AsArray();
        var wled = Assert.Single(plugins, p => (string?)p!["id"] == "wled")!;
        var hue = Assert.Single(plugins, p => (string?)p!["id"] == "hue")!;

        _hub.Receive($$"""{"type":"savePlugin","payload":{{wled.ToJsonString()}}}""");
        _hub.Receive($$"""{"type":"savePlugin","payload":{{hue.ToJsonString()}}}""");

        var device = Assert.Single(_config.Wled.Devices);
        Assert.Equal("sectors", device.Steady.Mode);
        Assert.Equal("#123456", device.Steady.PlateColor);
        Assert.Equal(2, device.Steady.Sectors.Count);
        Assert.Equal(("health", "health", 1, 10), (device.Steady.Sectors[0].Id, device.Steady.Sectors[0].Role, device.Steady.Sectors[0].From, device.Steady.Sectors[0].To));
        Assert.Equal(("plates", "plate1", 11, 30), (device.Steady.Sectors[1].Id, device.Steady.Sectors[1].Role, device.Steady.Sectors[1].From, device.Steady.Sectors[1].To));
        Assert.Equal("plates", Assert.Single(device.Rules).Target);

        var bridge = Assert.Single(_config.Hue.Bridges);
        Assert.Equal("sectors", bridge.Steady.Mode);
        Assert.Equal("#123456", bridge.Steady.PlateColor);
        Assert.Equal("health", bridge.Steady.Sectors[0].Id);
        Assert.Equal("health", Assert.Single(bridge.Rules).Target);
    }

    // One WLED controller and one Hue Bridge with two sectors and a flash on the second one, saved to config.json.
    void WithSectors()
    {
        var steady = new SteadyLightSettings
        {
            Mode = "sectors",
            Spectrum = ["#010101", "#020202", "#030303", "#040404", "#050505", "#060606", "#070707", "#080808", "#090909"],
            Health = ["#111111", "#222222", "#333333"],
            PlateColor = "#123456",
            DeadColor = "#654321",
            DeadBrightness = 99,
            Sectors = [new SteadySector("a", "health", 1, 10, ["1"]), new SteadySector("b", "plate1", 11, 30, ["2", "3"])],
        };
        _config = _config with
        {
            Wled = new WledSettings(true, [new WledDevice("d1", "Desk", "wled.lan", [new WledRule("r1", "kill", "flash", Target: "b"), new WledRule("r2", "death", "preset", Preset: 7)], steady)]),
            Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.lan", "key", [new HueRule("r1", "kill", "flash", "1", Target: "b"), new HueRule("r2", "death", "scene", Scene: "s")], steady, "2")]),
        };
        _config.Save(ConfigPath);
    }

    string ConfigPath => Path.Combine(_data, "config.json");
    JsonNode Plugin(string id) => _hub.Snapshot()["plugins"]!.AsArray().Single(p => (string?)p!["id"] == id)!;
    void SavePlugin(JsonNode plugin) => _hub.Receive($$"""{"type":"savePlugin","payload":{{plugin.ToJsonString()}}}""");

    [Theory]
    [InlineData("wled")]
    [InlineData("hue")]
    public void Refused_sectors_change_nothing_and_send_the_saved_plugin_with_the_error(string id)
    {
        WithSectors();
        var file = File.ReadAllText(ConfigPath);
        var before = _config;
        var saved = Plugin(id);
        var refused = saved.DeepClone();
        var sector = refused["devices"]![0]!["steady"]!["sectors"]![1]!;
        sector["from"] = 5; // overlaps the first sector's LEDs
        sector["lights"] = new JsonArray("1"); // the first sector's lamp

        SavePlugin(refused);

        Assert.Same(before, _config);
        Assert.Equal(file, File.ReadAllText(ConfigPath));
        var sent = Assert.Single(_posted, p => p.Type == "plugin").Payload!.AsObject();
        Assert.Contains(id == "wled" ? "overlap" : "more than one sector", (string?)sent["error"]);
        sent.Remove("error");
        Assert.Equal(saved.ToJsonString(), sent.ToJsonString());

        _posted.Clear();
        SavePlugin(sent); // the window's copy is the saved one again, so its next save goes through
        Assert.DoesNotContain(_posted, p => p.Type == "plugin");
    }

    [Theory]
    [InlineData("wled")]
    [InlineData("hue")]
    public void Changing_the_steady_mode_and_back_keeps_everything_else_also_after_a_restart(string id)
    {
        WithSectors();
        var original = Plugin(id).ToJsonString();

        foreach (var mode in new[] { "off", "spectrum", "health", "sectors" })
        {
            var plugin = Plugin(id);
            plugin["devices"]![0]!["steady"]!["mode"] = mode;
            var expected = plugin.ToJsonString();
            SavePlugin(plugin);
            _config = Config.Load(ConfigPath); // as after a restart
            Assert.Equal(expected, Plugin(id).ToJsonString());
        }

        Assert.Equal(original, Plugin(id).ToJsonString());
    }

    [Theory]
    [InlineData("wled")]
    [InlineData("hue")]
    public void A_sector_can_be_removed_together_with_the_targets_on_it(string id)
    {
        WithSectors();
        var plugin = Plugin(id);
        plugin["devices"]![0]!["steady"]!["sectors"]!.AsArray().RemoveAt(1);

        SavePlugin(plugin); // the rule still targets it
        Assert.Contains("targets the steady light sector 'b'", (string?)Assert.Single(_posted, p => p.Type == "plugin").Payload!["error"]);

        plugin["devices"]![0]!["rules"]![0]!["target"] = "";
        SavePlugin(plugin);

        Assert.Single(_posted, p => p.Type == "plugin"); // only the refused one
        var device = Plugin(id)["devices"]![0]!;
        Assert.Equal("a", (string?)Assert.Single(device["steady"]!["sectors"]!.AsArray())!["id"]);
        Assert.Equal(["", ""], device["rules"]!.AsArray().Select(r => (string?)r!["target"]));
    }

    [Fact]
    public void A_plugin_without_sectors_or_targets_keeps_the_defaults()
    {
        var wled = JsonNode.Parse("""{"devices":[{"id":"d1","host":"wled.lan","rules":[{"id":"r1","event":"kill","action":"on"}],"steady":{"mode":"health"}}]}""")!.AsObject();
        var hue = JsonNode.Parse("""{"devices":[{"id":"b1","host":"hue.lan","rules":[{"id":"r2","event":"kill","action":"on"}]}]}""")!.AsObject();

        var device = Assert.Single(UiHub.WledFrom(wled).Devices);
        Assert.Empty(device.Steady.Sectors);
        Assert.Equal(SteadyLightSettings.Default.PlateColor, device.Steady.PlateColor);
        Assert.Equal("", Assert.Single(device.Rules).Target);

        var bridge = Assert.Single(UiHub.HueFrom(hue, new HueSettings()).Bridges);
        Assert.Empty(bridge.Steady.Sectors);
        Assert.Equal("", Assert.Single(bridge.Rules).Target);
    }

    [Fact]
    public void A_Hue_device_lists_its_lamps_beyond_rooms_and_scenes()
    {
        _config = _config with { Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.lan", "key")]) };

        var device = Assert.Single(_hub.Snapshot()["plugins"]!.AsArray(), p => (string?)p!["id"] == "hue")!["devices"]!.AsArray().Single();

        // The lists arrive with the Test button; until then the keys are there but empty.
        Assert.True(device.AsObject().ContainsKey("lights"));
        Assert.True(device.AsObject().ContainsKey("rooms"));
        Assert.Null(device["lights"]);
    }

    [Fact]
    public void A_WLED_device_without_a_steady_light_stays_off()
    {
        var plugin = JsonNode.Parse("""{"id":"wled","enabled":true,"devices":[{"id":"d1","name":"Desk","host":"wled.lan","rules":[]}],"rules":[]}""")!;

        var device = Assert.Single(UiHub.WledFrom(plugin.AsObject()).Devices);

        Assert.Equal("off", device.Steady.Mode);
        Assert.Equal(SteadyLightSettings.Default.Spectrum, device.Steady.Spectrum);
    }

    [Fact]
    public void Done_without_dragging_keeps_the_position()
    {
        _config = _config with { MatchNote = new MatchNoteSettings(X: 0.25, Y: 0.75) };

        _hub.Receive("""{"type":"matchNotePreview","payload":null}""");
        _hub.Receive("""{"type":"matchNoteDone","payload":null}""");

        Assert.Equal((0.25, 0.75), (_config.MatchNote.X, _config.MatchNote.Y));
    }

    [Fact]
    public void Steady_behavior_and_flash_on_change_round_trip_for_wled_and_hue()
    {
        var wledSteady = new SteadyLightSettings
        {
            Mode = "spectrum", Behavior = "brief", DisplaySeconds = 4.5,
            FlashOnChange = true, FlashEffect = "strobe", FlashSeconds = 0.8,
        };
        var hueSteady = new SteadyLightSettings
        {
            Mode = "health", Behavior = "continuous", DisplaySeconds = 2.0,
            FlashOnChange = true, FlashEffect = "blink", FlashSeconds = 1.2,
        };
        _config = _config with
        {
            Wled = new WledSettings(true, [new WledDevice("d1", "Desk", "wled.lan", [], wledSteady)]),
            Hue = new HueSettings(true, [new HueBridge("b1", "Bridge", "hue.lan", "key", [], hueSteady, "1")]),
        };

        var plugins = _hub.Snapshot()["plugins"]!.AsArray();
        var wled = Assert.Single(plugins, p => (string?)p!["id"] == "wled")!;
        var hue = Assert.Single(plugins, p => (string?)p!["id"] == "hue")!;

        var parsedWled = Assert.Single(UiHub.WledFrom(wled.AsObject()).Devices).Steady;
        Assert.Equal(("brief", 4.5, true, "strobe", 0.8),
            (parsedWled.Behavior, parsedWled.DisplaySeconds, parsedWled.FlashOnChange, parsedWled.FlashEffect, parsedWled.FlashSeconds));

        var parsedHue = Assert.Single(UiHub.HueFrom(hue.AsObject(), _config.Hue).Bridges).Steady;
        Assert.Equal(("continuous", 2.0, true, "blink", 1.2),
            (parsedHue.Behavior, parsedHue.DisplaySeconds, parsedHue.FlashOnChange, parsedHue.FlashEffect, parsedHue.FlashSeconds));
    }
}
