using System.Net;
using System.Text.Json.Nodes;

namespace MatchPulse.Tests;

// The Hue plugin against an in-memory bridge.
public sealed class HueTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 4, 20, 0, 0, TimeSpan.FromHours(1));
    static GameEvent Event(string type) => new(type, "m1", 2, Start, new Dictionary<string, string>());

    static HueBridge Bridge(params HueRule[] rules) => new("b1", "Bridge", "192.168.1.60", "key", rules);

    [Fact]
    public async Task Flash_colours_the_room_and_restores_each_light_afterwards()
    {
        var bridge = new FakeBridge();
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), Bridge(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.2)), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);

        Assert.Null(Assert.Single(later));
        var (path, flash) = bridge.Put[0];
        Assert.Equal("groups/1/action", path);
        Assert.Equal((true, 254, "lselect"), ((bool)flash["on"]!, (int)flash["bri"]!, (string)flash["alert"]!));
        Assert.True((double)flash["xy"]![0]! > 0.6); // red
        Assert.Equal(
            ["lights/1/state " + """{"transitiontime":0,"alert":"none","on":true,"bri":120,"ct":366}""",
             "lights/2/state " + """{"transitiontime":0,"alert":"none","on":false,"bri":254,"xy":[0.3,0.3]}"""],
            bridge.Put.Skip(1).Select(p => $"{p.Path} {p.Body.ToJsonString()}").Order());
    }

    [Fact]
    public async Task A_flash_from_a_new_sink_during_a_flash_still_restores_the_lights_from_before()
    {
        // Sinks are rebuilt on every settings change, and the ▶ button makes its own.
        var bridge = new FakeBridge();
        var later = new List<Exception?>();
        HueSink Sink() => new(new HttpClient(bridge), Bridge(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await Sink().SendAsync(Event("kill"), default);
        await Sink().SendAsync(Event("kill"), default);
        for (var i = 0; i < 100 && later.Count == 0; i++) await Task.Delay(20);
        await Task.Delay(400);

        Assert.Single(later);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
    }

    [Fact]
    public async Task Scene_and_off_and_events_without_a_rule()
    {
        var bridge = new FakeBridge();
        var sink = new HueSink(new HttpClient(bridge), Bridge(new HueRule("r1", "match_ended", "scene", Scene: "abc"), new HueRule("r2", "death", "off", "2")));

        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("match_ended"), default);
        await sink.SendAsync(Event("death"), default);

        Assert.Equal(["groups/0/action {\"scene\":\"abc\"}", "groups/2/action {\"on\":false}"], bridge.Put.Select(p => $"{p.Path} {p.Body.ToJsonString()}"));
    }

    [Fact]
    public async Task Pairing_without_the_link_button_says_to_press_it()
    {
        var e = await Assert.ThrowsAsync<HueException>(() => HueSink.PairAsync(new HttpClient(new FakeBridge()), "192.168.1.60", default));
        Assert.Equal(101, e.Type);

        Assert.Equal("new-key", await HueSink.PairAsync(new HttpClient(new FakeBridge { LinkPressed = true }), "http://192.168.1.60/", default));
    }

    [Fact]
    public async Task Test_lists_rooms_their_scenes_and_the_lights_with_their_names()
    {
        var (name, rooms, scenes, lights) = await HueSink.TestAsync(new HttpClient(new FakeBridge()), Bridge(), default);

        Assert.Equal("Hue 1.70", name);
        Assert.Equal(["0", "1", "2"], rooms.Select(r => (string)r!["id"]!));
        Assert.Equal("Desk · Bright", (string)Assert.Single(scenes)!["name"]!);
        Assert.Equal([("2", "Corner Lamp"), ("1", "Desk Lamp"), ("3", "TV Strip")], // in the order of their names
            lights.Select(l => ((string)l!["id"]!, (string)l["name"]!)));
    }

    [Fact]
    public void The_window_never_sees_the_app_key_and_a_new_address_drops_it()
    {
        var current = new HueSettings(true, [Bridge()]);
        JsonObject From(string host) => JsonNode.Parse($$"""{"id":"hue","enabled":true,"devices":[{"id":"b1","name":" Bridge ","host":" {{host}} ","paired":true,"rules":[{"id":"r1","event":"kill","action":"flash","group":"1","color":"#ff0000","effect":"blink","durationSeconds":1.5,"scene":""}]}]}""")!.AsObject();

        var same = Assert.Single(UiHub.HueFrom(From("192.168.1.60"), current).Bridges);
        Assert.Equal(("Bridge", "key"), (same.Name, same.AppKey));
        Assert.Equal(new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 1.5, ""), Assert.Single(same.Rules));
        Assert.Equal("", Assert.Single(UiHub.HueFrom(From("192.168.1.61"), current).Bridges).AppKey);
    }

    // ---------- The steady light: the Player's own status during a REDSEC Match ----------

    static int _hosts;

    /// <summary>The steady light of a bridge is kept per address, so every test has one of its own; the name keeps the
    /// addresses of the tests apart even while other test classes ask for one at the same time.</summary>
    internal static string NewHost() => $"hue-{System.Threading.Interlocked.Increment(ref _hosts)}.local";

    static HueBridge SteadyBridge(string host, string group = "0", string mode = "spectrum", params HueRule[] rules) =>
        new("b1", "Bridge", host, "key", rules, new SteadyLightSettings { Mode = mode }, group);

    static GameEvent Match(string type, string game) => new(type, "m1", 2, Start, new Dictionary<string, string> { ["game"] = game });

    /// <summary>The Player's state, as the Event Dispatcher sends it to a sink that shows it.</summary>
    internal static Task Show(HueSink sink, int? plates, string health, bool dead = false) =>
        ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", plates, health, dead), default);

    static PlayerState State(int? plates, string health, bool dead = false) => new("m1", plates, health, dead);

    /// <summary>The steady light shows a colour on a room or zone.</summary>
    static string G(string group, string hex, int brightness = 255) => $"groups/{group}/action {HueSink.Colour(hex, "solid", brightness).ToJsonString()}";

    /// <summary>A flash of a room or zone.</summary>
    static string F(string group, string hex = "#FF0000", string effect = "blink") => $"groups/{group}/action {HueSink.Colour(hex, effect).ToJsonString()}";

    /// <summary>A light back the way the test bridge had it before the Match: light 1 warm and on, light 2 off, light 3 dim.</summary>
    static string Back(string id) => $"lights/{id}/state {id switch
    {
        "1" => """{"transitiontime":0,"alert":"none","on":true,"bri":120,"ct":366}""",
        "2" => """{"transitiontime":0,"alert":"none","on":false,"bri":254,"xy":[0.3,0.3]}""",
        _ => """{"transitiontime":0,"alert":"none","on":true,"bri":1,"xy":[0.5,0.5]}""",
    }}";

    static string Sent((string Path, JsonNode Body) put) => $"{put.Path} {put.Body.ToJsonString()}";

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
    }

    [Theory]
    [InlineData("full", 0)]
    [InlineData("full", 1)]
    [InlineData("full", 2)]
    [InlineData("middle", 0)]
    [InlineData("middle", 1)]
    [InlineData("middle", 2)]
    [InlineData("critical", 0)]
    [InlineData("critical", 1)]
    [InlineData("critical", 2)]
    public void Every_health_and_plate_combination_has_its_own_hue_command(string health, int plates)
    {
        var steady = new SteadyLightSettings { Mode = "spectrum" };
        var index = Array.IndexOf(SteadyLightSettings.HealthLevels, health);
        var (color, brightness) = steady.Show(State(plates, health))!.Value;

        Assert.Equal(steady.Spectrum[index * 3 + plates], color);
        // xy carries the hue only, so the brightness of a colour has to reach the light too.
        Assert.Equal((int)Math.Clamp(Math.Round(254.0 * Convert.FromHexString(color[1..]).Max() / 255.0 * brightness / 255.0), 1, 254),
            (int)HueSink.Colour(color, "solid", brightness)["bri"]!);
    }

    [Fact]
    public void The_nine_spectrum_states_make_nine_different_commands_and_fewer_plates_are_dimmer()
    {
        var steady = new SteadyLightSettings { Mode = "spectrum" };
        List<string> commands = [];
        foreach (var health in SteadyLightSettings.HealthLevels)
        {
            var byPlates = new List<int>();
            foreach (var plates in new[] { 0, 1, 2 })
            {
                var (color, brightness) = steady.Show(State(plates, health))!.Value;
                commands.Add(HueSink.Colour(color, "solid", brightness).ToJsonString());
                byPlates.Add((int)HueSink.Colour(color, "solid", brightness)["bri"]!);
            }
            Assert.True(byPlates[0] < byPlates[1] && byPlates[1] < byPlates[2], $"{health}: {string.Join(", ", byPlates)}");
        }

        Assert.Equal(9, commands.Distinct().Count());
    }

    [Fact]
    public void The_dead_colour_is_dimmed_by_its_own_brightness_and_a_flash_keeps_full_brightness()
    {
        var steady = new SteadyLightSettings { Mode = "spectrum", DeadBrightness = 100 };

        Assert.Equal(40, Bri("#FFFFFF", 40));           // the dead colour as it is set
        Assert.Equal(100, Bri("#FFFFFF", steady.DeadBrightness));
        Assert.Equal(254, Bri("#FFFFFF", 255));         // white at full brightness
        Assert.Equal(196, Bri("#22C55E", 255));         // a darker colour stays darker
        Assert.Equal(254, Bri("#22C55E", 0));           // a flash and the color action keep their full brightness
    }

    static int Bri(string hex, int brightness) => (int)HueSink.Colour(hex, "solid", brightness)["bri"]!;

    [Fact]
    public async Task The_health_mode_ignores_the_plates()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "0", "health"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 0, "middle");
        await Show(sink, 2, "middle");

        // The plates make no difference: the same yellow, not the darker one of fewer plates.
        Assert.Equal([G("0", "#EAB308"), G("0", "#EAB308")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task The_steady_light_shows_the_state_and_the_end_of_the_Match_returns_the_lights()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.Empty(bridge.Put); // the lights are only saved, nothing is painted before the first state
        await Show(sink, 2, "full");
        await Show(sink, 0, "critical");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal([G("0", "#22C55E"), G("0", "#7A1010")], bridge.Put.Take(2).Select(Sent));
        Assert.Equal([Back("1"), Back("2"), Back("3")], bridge.Put.Skip(2).Select(Sent).Order());
        // Light 2 was off before the Match and is off again.
        Assert.False((bool)bridge.Light("2")["on"]!);
    }

    [Fact]
    public async Task Only_the_lights_of_the_chosen_room_show_the_steady_light()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal([G("1", "#22C55E")], bridge.Put.Take(1).Select(Sent));
        // Only the two lights of room 1 come back; light 3 of room 2 was never touched.
        Assert.Equal([Back("1"), Back("2")], bridge.Put.Skip(1).Select(Sent));
        Assert.Equal("""{"on":true,"bri":1,"xy":[0.5,0.5],"colormode":"xy"}""", bridge.Light("3").ToJsonString());
    }

    [Fact]
    public async Task A_state_during_a_flash_on_the_steady_room_is_shown_after_the_flash()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "0", "spectrum", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Show(sink, 0, "critical"); // during the flash: remembered, not shown
        await Until(() => later.Count > 0);
        await Task.Delay(100);

        // The flashed lights are in the steady room, so the colour of the group brings them back; no light is sent back.
        Assert.Equal([G("0", "#22C55E"), F("1"), G("0", "#7A1010")], bridge.Put.Select(Sent));
        Assert.Null(Assert.Single(later));
        Assert.DoesNotContain(bridge.Put, p => p.Path.StartsWith("lights/"));
    }

    [Fact]
    public async Task A_flash_in_another_room_comes_back_while_the_steady_room_keeps_its_colour()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);

        Assert.Equal([G("1", "#22C55E"), F("2"), G("1", "#22C55E"), Back("3")], bridge.Put.Select(Sent));
        Assert.Null(Assert.Single(later));
    }

    [Fact]
    public async Task A_flash_before_the_first_colour_returns_the_lights_from_before_the_Match()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "0", "spectrum", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);

        Assert.Equal([F("1"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_Match_that_starts_during_a_flash_uses_the_lights_that_flash_saved()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "1", DurationSeconds: 0.5)));

        await sink.SendAsync(Event("kill"), default); // outside a Match: the lights of room 1 are saved
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full"); // during the flash: remembered
        await Task.Delay(700);
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        // The Match starts from the save of the flash, so light 1 comes back warm and not as the flash left it.
        Assert.Equal([F("1"), G("1", "#22C55E"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_save_that_failed_is_read_again_before_the_first_colour_is_shown()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host) { ReadFails = true };
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        Assert.Empty(bridge.Put);
        bridge.ReadFails = false;
        await Show(sink, 2, "full");

        Assert.Equal([G("0", "#22C55E")], bridge.Put.Select(Sent));
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Contains(Back("1"), bridge.Put.Select(Sent)); // the lights before the Match, not the steady colour
    }

    [Fact]
    public async Task The_end_of_the_Match_during_a_flash_restores_and_no_late_send_comes()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "0", "spectrum", new HueRule("r1", "kill", "flash", "0", DurationSeconds: 0.5)));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(700); // the flash is over by now

        Assert.Equal([G("0", "#22C55E"), F("0")], bridge.Put.Take(2).Select(Sent));
        Assert.Equal([Back("1"), Back("2"), Back("3")], bridge.Put.Skip(2).Select(Sent).Order());
    }

    [Fact]
    public async Task A_Match_saves_the_lights_of_every_flash_group_so_a_lamp_that_was_off_goes_off_again()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", DurationSeconds: 0.5)));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);       // flashes room 2
        await sink.SendAsync(Match("match_ended", "redsec"), default); // the Match ends while the flash still runs
        await Task.Delay(700);

        var sent = bridge.Put.Select(Sent).ToList();
        Assert.Equal([G("1", "#22C55E"), F("2")], sent.Take(2));
        // Every saved light comes back, also the one of the flashed room: light 2 was off before the Match and is off again.
        Assert.Equal([Back("1"), Back("2"), Back("3")], sent.Skip(2).Order());
        Assert.False((bool)bridge.Light("2")["on"]!);
    }

    [Fact]
    public async Task A_group_that_changed_during_a_flash_gets_the_colour_that_is_valid_by_now_when_it_ends()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        HueSink Sink(string group) => new(new HttpClient(bridge),
            SteadyBridge(host, group, "spectrum", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.4)), (_, e) => later.Add(e));

        var first = Sink("1");
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        await first.SendAsync(Event("kill"), default); // flashes room 2, the flash is still running
        var second = Sink("2");                        // the steady light moved to room 2 during the flash
        await Show(second, 0, "critical");            // remembered until the flash ends

        await Until(() => later.Count > 0);

        Assert.Equal(
            [G("1", "#22C55E"), F("2"), Back("1"), Back("2"), G("2", "#7A1010")],
            bridge.Put.Select(Sent));
        Assert.Null(Assert.Single(later));
        // The flashed light belongs to the steady group by now, the colour of the group brings it back.
        Assert.DoesNotContain(bridge.Put, p => p.Path == "lights/3/state");
    }

    [Fact]
    public async Task The_lights_outside_the_steady_group_come_back_even_when_the_bridge_refuses_the_steady_colour()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.2)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        bridge.WriteFailsWhen = path => path == "groups/1/action"; // the group of the steady light refuses the colour at the end of the flash
        await Until(() => later.Count > 0);

        Assert.Contains(Back("3"), bridge.Put.Select(Sent)); // the flashed light of room 2 still comes back
        Assert.NotNull(Assert.Single(later));               // and the refusal is reported
    }

    [Fact]
    public async Task After_a_death_the_lights_stay_dimmed_until_the_health_is_read_again()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await Show(sink, null, null, dead: true);
        await Show(sink, 1, null);   // the plates are known again, the health is not: no new colour
        await Show(sink, 1, "middle");

        Assert.Equal([G("0", "#22C55E"), G("0", "#FFFFFF", 40), G("0", "#B38F00")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task The_end_of_the_Match_uses_the_flash_save_when_the_Match_save_failed()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host) { ReadFails = true };
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "1", DurationSeconds: 0.3)));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        bridge.ReadFails = false;
        await sink.SendAsync(Event("kill"), default); // the flash's read is the only save of the lights from before the Match
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(500); // the flash's own restore must not come after

        Assert.Equal([F("1"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_flash_save_that_the_bridge_refuses_stays_saved_until_the_light_comes_back()
    {
        // The Match's save failed, so the flash's save is the only record of the lights; the bridge refuses light 3 on
        // the way back and keeps it, and the next Match brings it back from that save while the other lights are saved
        // the way they are then.
        var host = NewHost();
        var bridge = new FakeBridge(host) { ReadFails = true };
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", DurationSeconds: 0.2)), (_, e) => later.Add(e));

        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        bridge.ReadFails = false;
        await sink.SendAsync(Event("kill"), default); // the flash's save is the only one
        bridge.WriteFailsWhen = path => path == "lights/3/state";
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(400);

        Assert.NotNull(Assert.Single(later));
        Assert.Equal([F("2")], bridge.Put.Select(Sent)); // light 3 is refused on its way back and stays saved
        bridge.WriteFailsWhen = null;

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        var back = bridge.Put.Where(p => p.Path.StartsWith("lights/")).ToList();
        Assert.Equal(["lights/1/state", "lights/2/state", "lights/3/state"], back.Select(p => p.Path));
        Assert.Equal([Back("1"), Back("2")], [Sent(back[0]), Sent(back[1])]); // saved the way they are before this Match
        Assert.Equal(Back("3"), Sent(back[2]));                               // the refused light from the flash's save
    }

    [Fact]
    public async Task Scene_color_on_and_off_are_skipped_while_the_steady_light_runs()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "0", "spectrum",
            new HueRule("r1", "kill", "scene", Scene: "abc"), new HueRule("r2", "death", "off", "2"), new HueRule("r3", "health_full", "color", "2", "#00FF00")));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("death"), default);
        await sink.SendAsync(Event("health_full"), default);

        Assert.Equal([G("0", "#22C55E")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_scene_rule_without_a_scene_is_skipped_while_the_steady_light_runs_so_the_flash_after_it_runs()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "0", "spectrum", new HueRule("r1", "kill", "scene"), new HueRule("r2", "kill", "flash", "1", "#FF0000", "blink", 0.3)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Until(() => later.Count > 0);
        await Task.Delay(50);

        // The scene rule without a scene is skipped like the scene rule with one, and the flash for the same Event runs.
        Assert.Equal([G("0", "#22C55E"), F("1"), G("0", "#22C55E")], bridge.Put.Select(Sent));
        Assert.Null(Assert.Single(later));
    }

    [Fact]
    public async Task A_scene_rule_without_a_scene_still_errors_outside_a_Match()
    {
        var bridge = new FakeBridge(NewHost());
        var sink = new HueSink(new HttpClient(bridge), Bridge(new HueRule("r1", "kill", "scene")));

        await Assert.ThrowsAsync<HueException>(() => sink.SendAsync(Event("kill"), default));
        Assert.Empty(bridge.Put);
    }

    [Fact]
    public async Task Outside_a_Match_the_same_rules_run_as_before()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "0", "spectrum",
            new HueRule("r1", "match_ended", "scene", Scene: "abc"), new HueRule("r2", "death", "off", "2")));

        await sink.SendAsync(Event("match_ended"), default); // no REDSEC Match was running
        await sink.SendAsync(Event("death"), default);

        Assert.Equal(["groups/0/action {\"scene\":\"abc\"}", "groups/2/action {\"on\":false}"], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_multiplayer_Match_keeps_the_rules_and_sends_no_steady_colour()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "0", "spectrum", new HueRule("r1", "match_started", "color", "1", "#00FF00")));

        await sink.SendAsync(Match("match_started", "multiplayer"), default);

        Assert.Equal(["groups/1/action " + HueSink.Colour("#00FF00", "solid").ToJsonString()], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_new_sink_during_a_Match_shows_the_state_that_is_current_then()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge), SteadyBridge(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host)); // rebuilt by a settings change

        await Show(second, 0, "middle");

        Assert.Equal([G("0", "#22C55E"), G("0", "#7A5C00")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_steady_group_that_changed_during_a_Match_saves_its_new_lights_and_puts_the_old_ones_back()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");

        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host, "2")); // the steady light moved to room 2
        await Show(second, 0, "critical");
        await second.SendAsync(Match("match_ended", "redsec"), default);

        var sent = bridge.Put.Select(Sent).ToList();
        Assert.Equal(G("1", "#22C55E"), Assert.Single(sent.Take(1)));
        // The lights that left come back before the new room is painted, and light 3 is back at the end of the Match.
        Assert.True(sent.IndexOf(Back("1")) < sent.IndexOf(G("2", "#7A1010")), "the lights that left the group come back first");
        Assert.Contains(G("2", "#7A1010"), sent);
        Assert.Equal(Back("3"), sent.Last());
    }

    [Fact]
    public async Task The_end_of_the_Match_restores_a_light_that_only_the_running_flash_saved()
    {
        // Rules change during the Match: room 2 was not part of the Match's save, and the flash in it is still running
        // when the Match ends. The flash's save is the only record of light 3, and it still comes back.
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        var second = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", DurationSeconds: 0.3)));
        await second.SendAsync(Event("kill"), default); // the flash is still running at the end of the Match
        await second.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(500);

        Assert.Equal([G("1", "#22C55E"), F("2"), Back("1"), Back("2"), Back("3")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Switching_the_steady_light_off_during_a_Match_returns_the_lights_and_the_next_Match_shows_right_away()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge), SteadyBridge(host));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");

        await first.ReplacedAsync([]); // the dispatcher hands over once the queue is empty: no sink takes over

        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host)); // a Match later
        await second.SendAsync(Match("match_started", "redsec"), default);
        await Show(second, 0, "critical");

        Assert.Equal([G("0", "#22C55E"), Back("1"), Back("2"), Back("3"), G("0", "#7A1010")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Switching_off_during_a_flash_in_a_new_room_brings_the_flashed_light_back_from_its_save()
    {
        // The steady light is switched off while a flash runs in a room the Match's save never covered; the flash's
        // save is the only record of light 3 and restores it, and no late send comes after.
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        var second = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", DurationSeconds: 0.3)));
        await second.SendAsync(Event("kill"), default); // the flash is still running at the switch-off
        await second.ReplacedAsync([]);

        await Task.Delay(500);

        Assert.Equal([G("1", "#22C55E"), F("2"), Back("1"), Back("2"), Back("3")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_group_change_during_a_flash_keeps_the_flash_time_and_brings_the_left_lights_back_after_it()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        HueSink Sink(string group) => new(new HttpClient(bridge),
            SteadyBridge(host, group, "spectrum", new HueRule("r1", "kill", "flash", "0", "#FF0000", "blink", 0.4)), (_, e) => later.Add(e));

        var first = Sink("1");
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "full");
        await first.SendAsync(Event("kill"), default); // flashes every light, the flash is still running
        var second = Sink("2");                        // the steady light moves to room 2 during the flash
        await Show(second, 0, "critical");            // remembered until the flash ends

        // The lights the group left are still on screen for the rest of the flash: nothing sends them back yet.
        Assert.DoesNotContain(bridge.Put, p => p.Path == "lights/1/state");
        Assert.DoesNotContain(bridge.Put, p => p.Path == "lights/2/state");
        await Until(() => later.Count > 0);

        // After the flash the current colour is on the new group and the lights that left come back.
        Assert.Equal([G("1", "#22C55E"), F("0"), G("2", "#7A1010"), Back("1"), Back("2")], bridge.Put.Select(Sent));
        Assert.Null(Assert.Single(later));
        // Light 3 belongs to the new steady group, so the colour of the group brings it back, not a single light.
        Assert.DoesNotContain(bridge.Put, p => p.Path == "lights/3/state");
    }

    [Fact]
    public async Task A_light_the_bridge_refuses_stays_saved_and_the_others_come_back_anyway()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        bridge.WriteFailsWhen = path => path == "lights/1/state"; // light 1 is refused on its way back
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.NotNull(Assert.Single(later));
        Assert.Equal([Back("2"), Back("3")], bridge.Put.Skip(1).Select(Sent)); // light 1 is missing and stays saved
        bridge.WriteFailsWhen = null;
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Contains(Back("1"), bridge.Put.Select(Sent)); // the refused light is tried again
    }

    [Fact]
    public async Task Only_the_lights_the_bridge_refused_keep_their_save()
    {
        // Light 1 is refused on its way back after the first Match and light 3 is deleted; the user switches light 2 on
        // in between. The next Match brings light 1 back to where the first one found it, but light 2 back the way the
        // user left it and not to the state of the first Match, and it does not save the light that is gone.
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "0", "spectrum", new HueRule("r1", "death", "color", "1", "#FF0000")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        bridge.WriteFailsWhen = path => path == "lights/1/state"; // light 1 is refused on its way back
        bridge.GoneLights.Add("3");                              // and light 3 is deleted during the Match
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.NotNull(Assert.Single(later));
        Assert.Equal([Back("2")], bridge.Put.Skip(1).Select(Sent));
        bridge.WriteFailsWhen = null;
        await sink.SendAsync(Event("death"), default); // the user switches room 1 on again
        Assert.Equal("groups/1/action", bridge.Put[^1].Path);

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        var back = bridge.Put.Where(p => p.Path.StartsWith("lights/")).ToList();
        Assert.Contains(Back("1"), back.Select(Sent)); // the light the bridge refused still comes from the first Match
        Assert.DoesNotContain("lights/3/state", string.Join(" ", back.Select(p => p.Path))); // the deleted light is not saved
        Assert.Equal(["lights/1/state", "lights/2/state"], back.Skip(1).Select(p => p.Path));
        var light2 = back[^1].Body;
        Assert.True((bool)light2["on"]!);   // light 2 comes back on, the way the user left it
        Assert.Equal(254, (int)light2["bri"]!);
    }

    [Fact]
    public async Task A_light_that_is_gone_does_not_hold_up_the_others_and_is_not_saved_for_later()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        bridge.GoneLights.Add("3"); // the light is deleted during the Match
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        Assert.Equal([Back("1"), Back("2")], bridge.Put.Skip(1).Select(Sent)); // the light that is gone is not sent to again
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        // The next Match shows the colour again and brings the two lights that are still there back; light 3 is not sent to.
        Assert.Equal(["groups/0/action", "lights/1/state", "lights/2/state"], bridge.Put.Skip(3).Select(p => p.Path));
        Assert.DoesNotContain("lights/3/state", string.Join(" ", bridge.Put.Select(p => p.Path)));
    }

    [Fact]
    public async Task A_flash_in_a_room_that_is_gone_is_skipped()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.2)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        bridge.GoneGroups.Add("2");
        await sink.SendAsync(Event("kill"), default);
        await Task.Delay(400);

        Assert.Equal([G("1", "#22C55E")], bridge.Put.Select(Sent));
        Assert.Empty(later); // nothing was flashed, so there is nothing to bring back
    }

    [Fact]
    public async Task A_steady_room_that_is_gone_paints_nothing_until_it_can_be_read_again()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        bridge.GoneGroups.Add("1"); // the room of the steady light is deleted during the Match

        await Assert.ThrowsAsync<HueException>(() => sink.SendAsync(Match("match_started", "redsec"), default));
        await Assert.ThrowsAsync<HueException>(() => Show(sink, 2, "full")); // no colour without the save
        Assert.Empty(bridge.Put);
        bridge.GoneGroups.Remove("1");
        await Show(sink, 2, "full");

        Assert.Equal([G("1", "#22C55E")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task A_successor_whose_address_differs_only_in_case_keeps_the_lights()
    {
        var bridge = new FakeBridge("hue-desk.local");
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge("hue-desk.local"));
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");

        var successor = new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", "HUE-Desk.Local", "key", [],
            new SteadyLightSettings { Mode = "health" }));

        await sink.ReplacedAsync([successor]); // the retyped address is the same bridge: no restore

        Assert.Equal([G("0", "#22C55E")], bridge.Put.Select(Sent));
    }

    [Fact]
    public void A_bridge_without_rules_gets_a_sink_only_when_its_steady_light_is_on()
    {
        var hue = new HueSettings(true,
        [
            new HueBridge("b1", "Desk", "10.0.9.1", "key"),
            new HueBridge("b2", "Room", "10.0.9.2", "key", null, new SteadyLightSettings { Mode = "health" }),
            new HueBridge("b3", "Hall", "10.0.9.3", ""),
        ]);
        using var http = new HttpClient();

        Assert.Equal(["Hue Room (10.0.9.2)"], Program.Sinks(new Config([], Hue: hue), http).Select(s => s.ToString()));
        Assert.Empty(Program.Sinks(new Config([], Hue: hue with { Enabled = false }), http));
    }

    [Fact]
    public void A_bridge_without_a_steady_light_stays_off_and_shows_no_room()
    {
        var bridge = new HueBridge("b1", "Bridge", "hue.lan", "key");

        Assert.Equal(("off", "0"), (bridge.Steady.Mode, bridge.SteadyGroup));
        var from = Assert.Single(UiHub.HueFrom(JsonNode.Parse("""{"devices":[{"id":"b1","host":"hue.lan"}]}""")!.AsObject(), new HueSettings()).Bridges);
        Assert.Equal(("off", "0"), (from.Steady.Mode, from.SteadyGroup));
    }

    // ---------- The steady light's sectors mode: health and plates on their own lamps ----------

    /// <summary>A bridge whose steady light shows health on lamp 1, plate one on lamp 2 and plate two on lamp 3;
    /// lamp 3 also stays in room 2 for the room flashes.</summary>
    static HueBridge SectorBridge(string host, string mode = "sectors", params HueRule[] rules) =>
        new("b1", "Bridge", host, "key", rules, new SteadyLightSettings
        {
            Mode = mode,
            Sectors = [new("health", "health", Lights: ["1"]), new("p1", "plate1", Lights: ["2"]), new("p2", "plate2", Lights: ["3"])],
        }, "0");

    /// <summary>The steady colour a lamp shows now, or "off".</summary>
    static string Lit(FakeBridge bridge, string id)
    {
        var light = bridge.Light(id);
        return (bool)light["on"] ? $"{(string?)light["xy"]?[0]}:{(int)light["bri"]!}" : "off";
    }

    [Fact]
    public async Task The_sectors_show_health_and_plates_on_their_own_lamps()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SectorBridge(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        // Nothing is known yet: the sector lamps that were on are dark from the start of the Match, the one that was
        // off (lamp 2) keeps its place without a command.
        Assert.Equal(["lights/1/state " + HueSink.Off().ToJsonString(), "lights/3/state " + HueSink.Off().ToJsonString()],
            bridge.Put.Select(Sent));
        Assert.Equal("off", Lit(bridge, "1"));
        await Show(sink, 1, "middle");

        var yellow = HueSink.Colour("#EAB308", "solid", 255);
        var purple = HueSink.Colour("#A020F0", "solid", 255);
        Assert.Equal(
            [$"lights/1/state {yellow.ToJsonString()}", $"lights/2/state {purple.ToJsonString()}"],
            bridge.Put.Skip(2).Select(Sent)); // lamp 3 is off already and stays off, nothing changes on it

        await Show(sink, 2, "middle");
        Assert.Equal(purple.ToJsonString(), bridge.Put.Last().Body.ToJsonString());
        Assert.Equal("lights/3/state", bridge.Put.Last().Path);

        await Show(sink, 0, "middle"); // plate two goes dark again
        Assert.Equal("off", Lit(bridge, "3"));
    }

    [Fact]
    public async Task An_unchanged_state_sends_no_command()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SectorBridge(host));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.Equal(2, bridge.Put.Count); // lamps 1 and 3 off, lamp 2 was already off
        await Show(sink, 1, "middle");
        Assert.Equal(4, bridge.Put.Count); // lamps 1 and 2 coloured, lamp 3 stays off
        await Show(sink, 1, "middle");    // the same state again: nothing changed
        Assert.Equal(4, bridge.Put.Count);
        await Show(sink, 0, "critical");  // the health changes and plate one goes dark: lamps 1 and 2, lamp 3 is off already

        Assert.Equal(6, bridge.Put.Count);
        Assert.Equal(["lights/1/state", "lights/2/state"], bridge.Put.Skip(4).Select(p => p.Path));
    }

    [Fact]
    public async Task Lamps_without_a_sector_keep_their_state()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge),
            new HueBridge("b1", "Bridge", host, "key", null, new SteadyLightSettings
            {
                Mode = "sectors",
                Sectors = [new("health", "health", Lights: ["1"])],
            }));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.Equal("off", Lit(bridge, "1")); // the sector lamp is dark from the start of the Match
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);

        // Dark at the start, the colour, and its way back; lamps 2 and 3 were never touched.
        Assert.Equal(3, bridge.Put.Count);
        Assert.Equal(HueSink.Off().ToJsonString(), bridge.Put[0].Body.ToJsonString());
        Assert.All(bridge.Put, p => Assert.Equal("lights/1/state", p.Path));
        Assert.Equal("""{"on":true,"bri":1,"xy":[0.5,0.5],"colormode":"xy"}""", bridge.Light("3").ToJsonString());
    }

    [Fact]
    public async Task A_sector_event_sends_only_to_the_lamps_of_its_sector()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3, Target: "p1")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal(5, bridge.Put.Count); // lamps 1 and 3 dark at the start, then the three steady colours
        await sink.SendAsync(Event("kill"), default);

        Assert.Equal(6, bridge.Put.Count);
        Assert.Equal("lights/2/state", bridge.Put.Last().Path); // only lamp 2 flashed
        var flash = bridge.Put.Last();
        Assert.Equal((true, "lselect"), ((bool)flash.Body["on"]!, (string)flash.Body["alert"]!));

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        var purple = HueSink.Colour("#A020F0", "solid", 255); // lamp 2 shows its steady colour again
        Assert.Equal($"lights/2/state {purple.ToJsonString()}", Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task A_room_event_replaces_a_sector_event_only_on_the_lamps_it_shares()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SectorBridge(host, "sectors",
            new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.5, Target: "p1"),      // lamp 2, long
            new HueRule("r2", "death", "flash", "1", "#0000FF", "blink", 0.2)));                 // room 1, short, takes lamp 2 over

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");
        await sink.SendAsync(Event("kill"), default);   // flashes lamp 2 red
        await Task.Delay(50);
        await sink.SendAsync(Event("death"), default); // flashes room 1 blue, taking lamp 2 over
        await Until(() => later.Count > 0);
        await Task.Delay(500);                          // both flashes are over by now

        // Lamp 1 came back to its steady colour, lamp 2 to the one that is valid by now; the short flash's end
        // changed nothing on lamp 2, the long one's end was taken over.
        var yellow = HueSink.Colour("#EAB308", "solid", 255);
        var purple = HueSink.Colour("#A020F0", "solid", 255);
        Assert.Equal($"lights/1/state {yellow.ToJsonString()}", Sent(bridge.Put[^2]));
        Assert.Equal($"lights/2/state {purple.ToJsonString()}", Sent(bridge.Put[^1]));
        Assert.All(later, e => Assert.Null(e));
    }

    [Fact]
    public async Task A_lamp_that_left_its_sector_comes_back_from_the_state_before_the_Match_when_its_flash_ends()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.5, Target: "p1")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");          // lamp 2 shows its steady colour
        await sink.SendAsync(Event("kill"), default); // ... and flashes red, held for half a second

        // During the flash the sectors change and lamp 2 is no longer one of them.
        var second = new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", host, "key", null,
            new SteadyLightSettings { Mode = "sectors", Sectors = [new("health", "health", Lights: ["1"]), new("p2", "plate2", Lights: ["3"])] }));
        await sink.ReplacedAsync([second]);

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        Assert.Equal("off", Lit(bridge, "2")); // back to the state before the Match, not to the steady colour
    }

    [Fact]
    public async Task A_sector_flash_ending_after_a_colour_change_uses_the_colour_that_is_set_by_now()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.5, Target: "p1")), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "middle");               // lamp 2 shows its plate sector in purple
        await sink.SendAsync(Event("kill"), default); // ... and flashes red, held for half a second

        // During the flash the plate colour changes to green; the new sink takes the bridge's state over.
        var second = new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", host, "key", null,
            new SteadyLightSettings
            {
                Mode = "sectors",
                PlateColor = "#00FF00",
                Sectors = [new("health", "health", Lights: ["1"]), new("p1", "plate1", Lights: ["2"]), new("p2", "plate2", Lights: ["3"])],
            }));
        await sink.ReplacedAsync([second]);

        await Until(() => later.Count > 0);
        await Task.Delay(50);

        Assert.Null(Assert.Single(later));
        var green = HueSink.Colour("#00FF00", "solid", 255); // lamp 2 shows the plate colour that is set by now, not the old purple one
        Assert.Equal($"lights/2/state {green.ToJsonString()}", Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task A_change_from_the_sectors_to_health_during_a_sector_flash_shows_the_health_on_the_room()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var first = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3, Target: "p1")));
        await first.SendAsync(Match("match_started", "redsec"), default);
        await Show(first, 2, "middle");
        await first.SendAsync(Event("kill"), default); // lamp 2 flashes

        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1")); // health on room 1: lamps 1 and 2
        await first.ReplacedAsync([second]);
        Assert.Equal(Back("3"), Sent(bridge.Put.Last())); // lamp 3 is not in the room: it no longer shows its plate
        await Show(second, 2, "full");
        await Task.Delay(500); // the flash's time is over: its end must not paint the plate colour

        Assert.Equal(G("1", "#22C55E"), Sent(bridge.Put.Last()));
        await Show(second, 2, "critical"); // later states still reach the room
        Assert.Equal(G("1", "#FF3030"), Sent(bridge.Put.Last()));

        await second.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.TakeLast(2).Select(Sent));
    }

    [Fact]
    public async Task A_sector_flash_from_before_the_Match_gives_way_to_the_health_after_a_mode_change()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var first = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.4, Target: "p1")), (_, e) => later.Add(e));
        await first.SendAsync(Event("kill"), default); // no Match yet: lamp 2 flashes

        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        await first.ReplacedAsync([second]);
        await second.SendAsync(Match("match_started", "redsec"), default);
        await Show(second, 2, "full"); // the flash is still on screen: the colour is only remembered
        Assert.Single(bridge.Put);

        await Until(() => later.Count > 0);
        Assert.Null(Assert.Single(later));
        Assert.Equal(G("1", "#22C55E"), Sent(bridge.Put.Last())); // the flash's end shows it
        await Show(second, 2, "critical");
        Assert.Equal(G("1", "#FF3030"), Sent(bridge.Put.Last()));

        await second.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.TakeLast(2).Select(Sent));
    }

    static HueRule SectorFlash(string on, string sector, double seconds) =>
        new($"r-{on}", on, "flash", "1", "#FF0000", "blink", seconds, Target: sector);

    /// <summary>Whether a lamp shows this colour now.</summary>
    static bool Shows(FakeBridge bridge, string id, string hex) =>
        (bool)bridge.Light(id)["on"]! && bridge.Light(id)["xy"]!.ToJsonString() == HueSink.Colour(hex, "solid", 255)["xy"]!.ToJsonString();

    [Fact]
    public async Task A_short_sector_flash_ends_on_time_while_a_longer_one_runs_on_other_lamps()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", SectorFlash("kill", "p1", 0.3), SectorFlash("death", "health", 1.5)), (_, e) => later.Add(e));
        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 1, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Event("death"), default);
        await Show(sink, 1, "middle"); // only remembered on the flashing lamps

        await Until(() => later.Count == 1);
        Assert.True(Shows(bridge, "2", "#A020F0")); // back on its plate colour
        Assert.True(Shows(bridge, "1", "#FF0000")); // the longer flash goes on
        await Until(() => later.Count == 2);
        Assert.True(Shows(bridge, "1", "#EAB308"));
        Assert.All(later, Assert.Null);
    }

    [Fact]
    public async Task A_short_sector_flash_from_before_a_mode_change_gives_its_lamp_the_room_colour_while_a_longer_one_runs()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var first = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", SectorFlash("kill", "p1", 0.4), SectorFlash("death", "health", 1.5)), (_, e) => later.Add(e));
        await first.SendAsync(Event("kill"), default); // no Match yet
        await first.SendAsync(Event("death"), default);
        var second = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1"));
        await first.ReplacedAsync([second]);
        await second.SendAsync(Match("match_started", "redsec"), default);
        await Show(second, 2, "full");

        await Until(() => later.Count == 1);
        Assert.Equal($"lights/2/state {HueSink.Colour("#22C55E", "solid", 255).ToJsonString()}", Sent(bridge.Put.Last()));
        Assert.True(Shows(bridge, "1", "#FF0000")); // the longer flash goes on
        await Until(() => later.Count == 2);
        Assert.Equal(G("1", "#22C55E"), Sent(bridge.Put.Last()));
        Assert.All(later, Assert.Null);

        await second.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.TakeLast(2).Select(Sent));
    }

    [Fact]
    public async Task A_sector_flash_ends_on_time_while_a_longer_room_flash_of_another_mode_runs_on_other_lamps()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var first = new HueSink(new HttpClient(bridge), SectorBridge(host, "sectors", SectorFlash("kill", "p1", 0.4)), (_, e) => later.Add(e));
        await first.SendAsync(Event("kill"), default); // lamp 2, no Match yet
        var second = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r2", "death", "flash", "2", "#0000FF", "blink", 1.5)), (_, e) => later.Add(e));
        await first.ReplacedAsync([second]);
        await second.SendAsync(Match("match_started", "redsec"), default);
        await Show(second, 2, "full");
        await second.SendAsync(Event("death"), default); // lamp 3

        await Until(() => later.Count == 1);
        Assert.True(Shows(bridge, "2", "#22C55E"));
        Assert.True(Shows(bridge, "3", "#0000FF")); // the room flash goes on
        await Until(() => later.Count == 2);
        Assert.Contains(Back("3"), bridge.Put.TakeLast(2).Select(Sent));
        Assert.Equal(G("1", "#22C55E"), Sent(bridge.Put.Last()));
        Assert.All(later, Assert.Null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_room_flash_that_cannot_read_the_lamps_leaves_them_to_the_sector_flash_still_running(bool match)
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var first = new HueSink(new HttpClient(bridge), SectorBridge(host, "sectors", SectorFlash("kill", "p1", 0.5)), (_, e) => later.Add(e));
        await first.SendAsync(Event("kill"), default); // lamp 2, no Match yet
        var second = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r2", "death", "flash", "1", "#0000FF", "blink", 60)), (_, e) => later.Add(e));
        await first.ReplacedAsync([second]);
        if (match)
        {
            await second.SendAsync(Match("match_started", "redsec"), default);
            await Show(second, 2, "full"); // only remembered while the flash runs
        }

        bridge.ReadFailsWhen = path => path == "lights"; // the room is known, its lamps cannot be read
        await Assert.ThrowsAsync<HttpRequestException>(() => second.SendAsync(Event("death"), default));
        Assert.True(Shows(bridge, "2", "#FF0000")); // the sector flash goes on
        Assert.Single(bridge.Put);                  // and nothing else was sent

        await Until(() => later.Count == 1); // on its own time, not after the 60 seconds of the flash that failed
        Assert.Null(later[0]);
        Assert.Equal(match ? G("1", "#22C55E") : Back("2"), Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task A_room_flash_that_cannot_read_the_lamps_leaves_them_to_the_room_flash_still_running()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "off",
            new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.5), new HueRule("r2", "death", "flash", "1", "#0000FF", "blink", 60)), (_, e) => later.Add(e));
        await sink.SendAsync(Event("kill"), default);

        bridge.ReadFailsWhen = path => path == "lights";
        await Assert.ThrowsAsync<HttpRequestException>(() => sink.SendAsync(Event("death"), default));

        await Until(() => later.Count == 1);
        Assert.Null(later[0]);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.TakeLast(2).Select(Sent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_room_flash_from_before_a_change_to_the_sectors_ends_on_its_own_time(bool match)
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var first = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "death", "flash", "1", "#0000FF", "blink", 0.5)), (_, e) => later.Add(e));
        await first.SendAsync(Event("death"), default); // lamps 1 and 2, no Match yet
        var second = new HueSink(new HttpClient(bridge), SectorBridge(host, "sectors", SectorFlash("kill", "p2", 1.5)), (_, e) => later.Add(e));
        await first.ReplacedAsync([second]);
        if (match)
        {
            await second.SendAsync(Match("match_started", "redsec"), default);
            await Show(second, 2, "full");
        }
        await second.SendAsync(Event("kill"), default); // lamp 3, longer
        Assert.True(Shows(bridge, "1", "#0000FF"));     // neither the Match nor the sector flash cut it short

        await Until(() => later.Count == 1);
        Assert.True(Shows(bridge, "3", "#FF0000"));
        if (match) Assert.True(Shows(bridge, "1", "#22C55E") && Shows(bridge, "2", "#A020F0"));
        else Assert.Equal([Back("1"), Back("2")], bridge.Put.TakeLast(2).Select(Sent).Order());
        await Until(() => later.Count == 2);
        if (match) Assert.True(Shows(bridge, "3", "#A020F0"));
        else Assert.Equal(Back("3"), Sent(bridge.Put.Last()));
        Assert.All(later, Assert.Null);
    }

    [Fact]
    public async Task The_end_of_the_Match_puts_every_touched_lamp_back()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.3)));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        await Task.Delay(500);

        Assert.Equal([Back("1"), Back("2"), Back("3")], bridge.Put.Skip(6).Select(Sent).Order()); // two dark at the start, three steady colours, the room flash
    }

    [Fact]
    public async Task A_sector_flash_outside_a_Match_returns_the_lamps_to_their_state_before_it()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SectorBridge(host, "sectors", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3, Target: "health")), (_, e) => later.Add(e));

        await sink.SendAsync(Event("kill"), default);

        var flash = bridge.Put.Single();
        Assert.Equal("lights/1/state", flash.Path);
        await Until(() => later.Count > 0);

        Assert.Null(Assert.Single(later));
        Assert.Equal([Sent(flash), Back("1")], bridge.Put.Select(Sent));
    }

    /// <summary>A Hue Bridge with room 1 (lights 1 and 2), room 2 (light 3) and group "0" for all of them. Every command
    /// that is answered changes the state the bridge reports, so a test can see what the lights do; reads and writes can
    /// be told to fail and rooms and lights can be gone. The address is free, because the state of a bridge is kept per
    /// address.</summary>
    internal sealed class FakeBridge : HttpMessageHandler
    {
        public string Host { get; }

        public bool LinkPressed { get; init; }

        public bool ReadFails { get; set; }

        /// <summary>Set, the reads it returns true for fail, so a test can fail one read of several.</summary>
        public Func<string, bool>? ReadFailsWhen { get; set; }

        /// <summary>Set, only the commands it returns true for fail, so a test can fail one command.</summary>
        public Func<string, bool>? WriteFailsWhen { get; set; }

        /// <summary>Every command the bridge answered with success.</summary>
        public List<(string Path, JsonNode Body)> Put { get; } = [];

        /// <summary>Rooms the bridge does not know any more; a command for one is refused the way it refuses one.</summary>
        public HashSet<string> GoneGroups { get; } = [];

        /// <summary>Lights the bridge does not know any more.</summary>
        public HashSet<string> GoneLights { get; } = [];

        /// <summary>The rooms and zones the bridge knows, with their lights.</summary>
        readonly Dictionary<string, string[]> _groups = new() { ["0"] = ["1", "2", "3"], ["1"] = ["1", "2"], ["2"] = ["3"] };

        /// <summary>The names the bridge gives its lights.</summary>
        readonly Dictionary<string, string> _names = new() { ["1"] = "Desk Lamp", ["2"] = "Corner Lamp", ["3"] = "TV Strip" };

        readonly Dictionary<string, JsonObject> _lights = new()
        {
            ["1"] = State("""{"on":true,"bri":120,"ct":366,"xy":[0.4,0.4],"colormode":"ct"}"""),
            ["2"] = State("""{"on":false,"bri":254,"xy":[0.3,0.3],"colormode":"xy"}"""),
            ["3"] = State("""{"on":true,"bri":1,"xy":[0.5,0.5],"colormode":"xy"}"""),
        };

        public FakeBridge(string host = "192.168.1.60") => Host = host;

        /// <summary>The state one light shows now.</summary>
        public JsonObject Light(string id) => (JsonObject)_lights[id].DeepClone()!;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Assert.StartsWith($"http://{Host}/api", url);
            if (request.Method == HttpMethod.Post)
                return Json(LinkPressed ? """[{"success":{"username":"new-key"}}]""" : """[{"error":{"type":101,"address":"","description":"link button not pressed"}}]""");
            var path = url[$"http://{Host}/api/key/".Length..];
            if (request.Method == HttpMethod.Put)
            {
                Assert.NotNull(request.Content!.Headers.ContentLength); // like the bridge: no chunked bodies
                var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!;
                if (WriteFailsWhen?.Invoke(path) ?? false) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var refused = Refused(path, body);
                if (refused is not null) return Json(refused);
                lock (Put) Put.Add((path, body));
                return Json("""[{"success":{}}]""");
            }
            if (ReadFails || (ReadFailsWhen?.Invoke(path) ?? false)) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var api = url[url.IndexOf("/api", StringComparison.Ordinal)..];
            if (api.StartsWith("/api/key/groups/"))
            {
                var group = api["/api/key/groups/".Length..].Trim('/');
                return Json(Known(group) ?? Gone("group", group));
            }
            return Json(api switch
            {
                "/api/config" => """{"name":"Hue","apiversion":"1.70"}""",
                "/api/key/groups" => """{"1":{"name":"Desk","type":"Room"},"2":{"name":"Living","type":"Room"},"3":{"name":"Entertainment","type":"Entertainment"}}""",
                "/api/key/scenes" => """{"abc":{"name":"Bright","group":"1"},"x":{"name":"Old","type":"LightScene"}}""",
                "/api/key/lights" => "{" + string.Join(",", _lights.Where(l => !GoneLights.Contains(l.Key))
                    .Select(l => $"\"{l.Key}\":{{\"name\":\"{_names[l.Key]}\",\"state\":{l.Value.ToJsonString()}}}")) + "}",
                var other => throw new InvalidOperationException(other),
            });
        }


        /// <summary>A room or zone the bridge knows, as its JSON, or null when it does not know it any more.</summary>
        string? Known(string group) => _groups.TryGetValue(group, out var lights) && !GoneGroups.Contains(group)
            ? "{\"name\":\"" + group + "\",\"lights\":[" + string.Join(",", lights.Select(id => $"\"{id}\"")) + "],\"type\":\"Room\"}"
            : null;

        /// <summary>The command as the bridge carries it out, or the refusal it answers with.</summary>
        string? Refused(string path, JsonNode body)
        {
            if (path.StartsWith("lights/") && path.EndsWith("/state"))
            {
                var id = path["lights/".Length..^"/state".Length];
                if (GoneLights.Contains(id)) return Gone("light", id);
                Apply(id, body);
                return null;
            }
            if (!path.StartsWith("groups/") || !path.EndsWith("/action")) return null;
            var group = path["groups/".Length..^"/action".Length];
            if (!_groups.TryGetValue(group, out var lights) || GoneGroups.Contains(group)) return Gone("group", group);
            foreach (var id in lights) Apply(id, body);
            return null;
        }

        /// <summary>Power, brightness and colour of a command reach the light; a scene is not one of them.</summary>
        void Apply(string id, JsonNode body)
        {
            if (_lights[id] is not { } light) return;
            foreach (var key in new[] { "on", "bri", "xy", "ct", "hue", "sat" })
                if (body[key] is { } value) light[key] = value.DeepClone();
            if (body["xy"] is not null) light["colormode"] = "xy";
            else if (body["ct"] is not null) light["colormode"] = "ct";
        }

        /// <summary>The refusal a bridge answers with for something it does not know any more.</summary>
        static string Gone(string what, string id) =>
            "[{\"error\":{\"type\":3,\"address\":\"/" + what + "s/" + id + "\",\"description\":\"internal error, resource not available\"}}]";

        static JsonObject State(string json) => (JsonObject)JsonNode.Parse(json)!;

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    [Fact]
    public async Task Steady_preview_shows_colour_on_steady_group_and_restores_lights()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 2, "full", false), 0.15, default);
        var expected = HueSink.Colour("#22C55E", "solid", 255);
        Assert.Equal($"groups/1/action {expected.ToJsonString()}", Sent(bridge.Put[0]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
        Assert.False((bool)bridge.Put.Last(p => p.Path == "lights/2/state").Body["on"]!);
    }

    [Fact]
    public async Task Back_to_back_steady_previews_restore_the_state_from_before_the_first()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 2, "full", false), 0.3, default);
        await sink.PreviewSteadyAsync(new PlayerState("m1", null, null, true), 0.15, default);
        await Until(() => later.Count >= 1);
        await Task.Delay(250);

        Assert.Single(later);
        Assert.Null(later[0]);
        Assert.Equal(HueSink.Colour("#FFFFFF", "solid", 40).ToJsonString(), bridge.Put[1].Body.ToJsonString());
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
    }

    [Fact]
    public async Task Steady_preview_in_sectors_mode_shows_sector_lamps_and_restores_originals()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SectorBridge(host, "sectors"), (_, e) => later.Add(e));

        await sink.PreviewSteadyAsync(new PlayerState("m1", 1, "middle", false), 0.15, default);
        Assert.Equal($"lights/1/state {HueSink.Colour("#EAB308", "solid", 255).ToJsonString()}", Sent(bridge.Put[0]));
        Assert.Equal($"lights/2/state {HueSink.Colour("#A020F0", "solid", 255).ToJsonString()}", Sent(bridge.Put[1]));
        Assert.Equal($"lights/3/state {HueSink.Off().ToJsonString()}", Sent(bridge.Put[2]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
        Assert.False((bool)bridge.Put.Last(p => p.Path == "lights/2/state").Body["on"]!);
        Assert.Equal(1, (int)bridge.Put.Last(p => p.Path == "lights/3/state").Body["bri"]!);
    }

    [Fact]
    public async Task Steady_preview_during_a_match_returns_to_live_match_steady_state()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.PreviewSteadyAsync(new PlayerState("m1", 0, "critical", false), 0.15, default);

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        var green = HueSink.Colour("#22C55E", "solid", 255);
        Assert.Equal($"groups/1/action {green.ToJsonString()}", Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task Brief_steady_mode_shows_status_for_configured_duration_and_restores_without_blocking_scenes()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [new HueRule("r1", "kill", "scene", Scene: "abc")],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 0.2 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal($"groups/1/action {HueSink.Colour("#22C55E", "solid", 255).ToJsonString()}", Sent(bridge.Put[0]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);

        await sink.RunAsync(b.Rules[0], default);
        Assert.Equal("groups/0/action {\"scene\":\"abc\"}", Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task Continuous_steady_mode_with_flash_on_change_flashes_then_settles_solid()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "continuous", FlashOnChange = true, FlashEffect = "blink", FlashSeconds = 0.15 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal($"groups/1/action {HueSink.Colour("#22C55E", "blink", 255).ToJsonString()}", Sent(bridge.Put[0]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal($"groups/1/action {HueSink.Colour("#22C55E", "solid", 255).ToJsonString()}", Sent(bridge.Put.Last()));
    }

    [Fact]
    public async Task Brief_steady_mode_with_flash_on_change_flashes_then_holds_solid_then_restores()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings { Mode = "health", Behavior = "brief", DisplaySeconds = 0.35, FlashOnChange = true, FlashEffect = "blink", FlashSeconds = 0.12 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await Show(sink, 2, "middle");
        Assert.Equal($"groups/1/action {HueSink.Colour("#EAB308", "blink", 255).ToJsonString()}", Sent(bridge.Put[0]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal($"groups/1/action {HueSink.Colour("#EAB308", "solid", 255).ToJsonString()}", Sent(bridge.Put[1]));
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
    }

    [Fact]
    public async Task Brief_sectors_mode_shows_sector_lamps_temporarily_and_restores_originals()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.15,
                Sectors = [new("health", "health", Lights: ["1"]), new("p1", "plate1", Lights: ["2"])],
            });
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        Assert.Empty(bridge.Put);

        await Show(sink, 1, "full");
        Assert.Equal($"lights/1/state {HueSink.Colour("#22C55E", "solid", 255).ToJsonString()}", Sent(bridge.Put[0]));
        Assert.Equal($"lights/2/state {HueSink.Colour("#A020F0", "solid", 255).ToJsonString()}", Sent(bridge.Put[1]));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
        Assert.False((bool)bridge.Put.Last(p => p.Path == "lights/2/state").Body["on"]!);
    }

    [Fact]
    public async Task Switching_from_continuous_to_brief_during_match_restores_pre_match_lights()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var continuous = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"));
        await continuous.SendAsync(Match("match_started", "redsec"), default);
        await Show(continuous, 2, "full");

        var brief = new HueSink(new HttpClient(bridge), new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 1.0 }, "1"));
        await continuous.ReplacedAsync([brief]);
        Assert.Equal(120, (int)bridge.Put.Last(p => p.Path == "lights/1/state").Body["bri"]!);
    }

    static Task Withdraw(HueSink sink) => ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", null, null, false), default);

    [Theory]
    [InlineData("spectrum")]
    [InlineData("health")]
    public async Task Withdrawing_state_in_continuous_mode_restores_pre_match_lights_and_keeps_match_active(string mode)
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", mode));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal([G("1", "#22C55E")], bridge.Put.Select(Sent));

        await Withdraw(sink);
        Assert.Equal([G("1", "#22C55E"), Back("1"), Back("2")], bridge.Put.Select(Sent));

        // The Match is still active and slot.Saved is intact: the next state paints and match_ended restores.
        await Show(sink, 2, "full");
        await sink.SendAsync(Match("match_ended", "redsec"), default);
        Assert.Equal([G("1", "#22C55E"), Back("1"), Back("2"), G("1", "#22C55E"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Withdrawing_state_before_any_colour_is_a_noop()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Withdraw(sink);

        Assert.Empty(bridge.Put);
    }

    [Fact]
    public async Task Partial_plates_only_state_keeps_previous_steady_colour()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var sink = new HueSink(new HttpClient(bridge), SteadyBridge(host, "1", "spectrum"));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await ((IPlayerStateSink)sink).SendStateAsync(new PlayerState("m1", 1, null, false), default);

        Assert.Single(bridge.Put);
        Assert.Equal(G("1", "#22C55E"), Sent(bridge.Put[0]));
    }

    [Fact]
    public async Task Withdrawing_state_during_rule_flash_on_same_room_lets_flash_finish_then_restores_pre_match_lights()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.35)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);

        // The rule flash on room 1 must not be cut short.
        Assert.Equal([G("1", "#22C55E"), F("1")], bridge.Put.Select(Sent));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal([G("1", "#22C55E"), F("1"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Withdrawing_state_during_rule_flash_on_different_room_restores_steady_room_immediately()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var sink = new HueSink(new HttpClient(bridge),
            SteadyBridge(host, "1", "spectrum", new HueRule("r1", "kill", "flash", "2", "#FF0000", "blink", 0.35)), (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);

        // Room 1 restores immediately while room 2 keeps flashing.
        Assert.Equal([G("1", "#22C55E"), F("2"), Back("1"), Back("2")], bridge.Put.Select(Sent));

        await Until(() => later.Count >= 1);
        Assert.Null(later[0]);
        Assert.Equal([G("1", "#22C55E"), F("2"), Back("1"), Back("2"), Back("3")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Withdrawing_state_during_flash_on_change_cancels_it_and_restores_immediately()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "continuous", FlashOnChange = true, FlashEffect = "blink", FlashSeconds = 0.4 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await sink.SendAsync(Match("match_started", "redsec"), default);
        await Show(sink, 2, "full");
        Assert.Equal($"groups/1/action {HueSink.Colour("#22C55E", "blink", 255).ToJsonString()}", Sent(bridge.Put[0]));

        await Withdraw(sink);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.Skip(1).Select(Sent));

        await Task.Delay(550);
        Assert.Equal(3, bridge.Put.Count); // no stale timer send after FlashSeconds
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withdrawing_state_in_brief_mode_cancels_active_display_immediately(bool flashOnChange)
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings { Mode = "health", Behavior = "brief", DisplaySeconds = 0.6, FlashOnChange = flashOnChange, FlashEffect = "blink", FlashSeconds = 0.2 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b);

        await Show(sink, 2, "middle");
        Assert.Single(bridge.Put);

        await Withdraw(sink);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.Skip(1).Select(Sent));

        await Task.Delay(750);
        Assert.Equal(3, bridge.Put.Count);
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_mode_when_idle_or_during_rule_flash_is_safe()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key", [new HueRule("r1", "kill", "flash", "1", "#FF0000", "blink", 0.3)],
            new SteadyLightSettings { Mode = "spectrum", Behavior = "brief", DisplaySeconds = 0.6 }, "1");
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await Withdraw(sink);
        Assert.Empty(bridge.Put);

        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);
        Assert.Equal([F("1")], bridge.Put.Select(Sent)); // rule flash not cut short

        await Until(() => later.Count >= 1);
        Assert.Equal([F("1"), Back("1"), Back("2")], bridge.Put.Select(Sent));
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_sectors_mode_cancels_display_and_ignores_idle()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var b = new HueBridge("b1", "Bridge", host, "key", [],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.6,
                Sectors = [new("health", "health", Lights: ["1"]), new("p1", "plate1", Lights: ["2"])],
            });
        var sink = new HueSink(new HttpClient(bridge), b);

        await Withdraw(sink);
        Assert.Empty(bridge.Put);

        await Show(sink, 1, "full");
        Assert.Equal(2, bridge.Put.Count);

        await Withdraw(sink);
        Assert.Equal([Back("1"), Back("2")], bridge.Put.Skip(2).Select(Sent));

        await Task.Delay(750);
        Assert.Equal(4, bridge.Put.Count);
    }

    [Fact]
    public async Task Withdrawing_state_in_brief_sectors_mode_restores_unclaimed_lamps_only_during_rule_flash()
    {
        var host = NewHost();
        var bridge = new FakeBridge(host);
        var later = new List<Exception?>();
        var b = new HueBridge("b1", "Bridge", host, "key",
            [new HueRule("r1", "kill", "flash", "0", "#FF0000", "blink", 0.35, Target: "p1")],
            new SteadyLightSettings
            {
                Mode = "sectors", Behavior = "brief", DisplaySeconds = 0.8,
                Sectors = [new("health", "health", Lights: ["1"]), new("p1", "plate1", Lights: ["2"])],
            });
        var sink = new HueSink(new HttpClient(bridge), b, (_, e) => later.Add(e));

        await Show(sink, 1, "full");
        await sink.SendAsync(Event("kill"), default);
        await Withdraw(sink);

        // Lamp 1 restores immediately; lamp 2 is held by the rule flash.
        Assert.Equal(Back("1"), Sent(bridge.Put.Last()));
        Assert.DoesNotContain(bridge.Put, p => Sent(p) == Back("2"));

        await Until(() => later.Count >= 1);
        Assert.Equal(Back("2"), Sent(bridge.Put.Last()));
    }
}
